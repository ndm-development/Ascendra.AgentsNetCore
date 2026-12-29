using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ascendra.Agents.Web.Domain;
using Ascendra.Agents.Web.Infrastructure;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Ascendra.Agents.Web.Services;

/// <summary>
/// Conserva las tipificaciones como eventos inmutables por CLIENTE_UNICO.
/// Verifica el par cliente y teléfono en el corte o en las referencias persistidas.
/// </summary>
public sealed class CallDispositionService : IHostedService
{
    private const int SchemaVersion = 2;
    private const string SummaryIndexFileName = "summary-index-v2.jsonl";
    private static readonly IReadOnlyList<string> AvailableChannels =
        ["Predictivo", "WhatsApp", "Manual", "SMS", "Rebote llamada", "Rebote WhatsApp"];
    private static readonly IReadOnlyList<string> AvailableClientStatuses = ["Activo", "Inactivo"];
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyList<CallDispositionDefinition> Definitions =
    [
        new("Contacto efectivo", "CT01", "Promesa cumplida", 230),
        new("Contacto efectivo", "CT02", "Seguimiento de pago", 220),
        new("Contacto efectivo", "CT03", "Promesa de pago", 210),
        new("Contacto efectivo", "CT04", "En negociación", 200),
        new("Contacto efectivo", "CT05", "Promesa incumplida", 190),
        new("Contacto efectivo", "CT06", "Negativa de pago", 180),
        new("Motivos Riesgo", "MR01", "Dificultad económica", 170),
        new("Motivos Riesgo", "MR02", "Desempleo", 160),
        new("Motivos Riesgo", "MR03", "Enfermedad", 150),
        new("Motivos Riesgo", "MR04", "Defunción", 140),
        new("Actualización Datos", "AD01", "Actualización teléfono", 130),
        new("Actualización Datos", "AD02", "Actualización domicilio", 120),
        new("Actualización Datos", "AD03", "Actualización correo", 110),
        new("WhatsApp", "WA01", "Se envía WhatsApp", 105, "WhatsApp"),
        new("Contacto con Tercero", "TR01", "Mensaje con familiar", 100),
        new("Contacto con Tercero", "TR02", "Mensaje con tercero", 90),
        new("Contacto con Tercero", "TR03", "Desconoce titular", 80),
        new("No Contacto", "NC01", "Línea ocupada", 70),
        new("No Contacto", "NC02", "Llamada rechazada", 60),
        new("No Contacto", "NC03", "No contesta", 50),
        new("No Contacto", "NC04", "Buzón de voz", 40),
        new("No Contacto", "NC05", "Apagado", 30),
        new("No Contacto", "NC06", "Fuera de cobertura", 20),
        new("No Contacto", "NC07", "Número inexistente", 10),
    ];

    private static readonly IReadOnlyList<CallDispositionCategory> VisibleCatalog = Definitions
        .GroupBy(definition => definition.Category, StringComparer.OrdinalIgnoreCase)
        .Select(group => new CallDispositionCategory(
            group.Key,
            group.Select(definition => definition.Result).ToArray()))
        .ToArray();

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _clientGates = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _summaryIndexGate = new(1, 1);
    private readonly ExcelSnapshotStore _snapshots;
    private readonly PostgresDatabase _database;
    private readonly AgentDirectoryService _directory;
    private readonly bool _postgresDirectory;
    private readonly ILogger<CallDispositionService> _logger;
    private readonly string _storageDirectory;
    private readonly int _historyDisplayLimit;
    private IReadOnlyList<ClientDispositionSummary>? _summaryCache;

    /// <summary>Notifica a los monitores abiertos que hay nueva gestión.</summary>
    public event Action? Changed;

    public CallDispositionService(
        ExcelSnapshotStore snapshots,
        IOptions<CallDispositionOptions> options,
        IWebHostEnvironment environment,
        PostgresDatabase database,
        AgentDirectoryService directory,
        IOptions<AgentDirectoryOptions> directoryOptions,
        ILogger<CallDispositionService> logger)
    {
        _snapshots = snapshots;
        _database = database;
        _directory = directory;
        _postgresDirectory = directoryOptions.Value.UsePostgres;
        _logger = logger;
        _storageDirectory = ResolveStorageDirectory(options.Value.StoragePath, environment);
        _historyDisplayLimit = Math.Clamp(options.Value.HistoryDisplayLimit, 20, 250);
    }

    /// <summary>Catálogo visible; no expone códigos ni pesos al navegador.</summary>
    public IReadOnlyList<CallDispositionCategory> Categories => VisibleCatalog;
    public IReadOnlyList<string> Channels => AvailableChannels;
    public IReadOnlyList<string> ClientStatuses => AvailableClientStatuses;

    /// <summary>
    /// El estatus de un cliente proviene siempre de la cartera vigente, no del
    /// evento histórico de tipificación que se está consultando.
    /// </summary>
    public bool MatchesClientStatus(string? clientId, string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return true;
        var normalizedStatus = AvailableClientStatuses.FirstOrDefault(candidate =>
            candidate.Equals(status.Trim(), StringComparison.OrdinalIgnoreCase));
        if (normalizedStatus is null || string.IsNullOrWhiteSpace(clientId)) return false;

        // En Codificación, Activo/Inactivo significa que el CLIENTE_UNICO
        // continúa —o no— en la cartera vigente. No depende de la etiqueta
        // libre ESTATUS, que puede llegar como ACTIVA, ACTIVO u otros valores
        // de la fuente operativa.
        var isInCurrentPortfolio = _snapshots.Current.PortfolioByClientId
            .ContainsKey(clientId.Trim());
        return normalizedStatus.Equals("Activo", StringComparison.OrdinalIgnoreCase)
            ? isInCurrentPortfolio
            : !isInCurrentPortfolio;
    }

    public IReadOnlyList<CallDispositionCategory> CategoriesFor(string? channel) => Definitions
        .Where(definition => IsAvailableForChannel(definition, channel))
        .GroupBy(definition => definition.Category, StringComparer.OrdinalIgnoreCase)
        .Select(group => new CallDispositionCategory(
            group.Key,
            group.Select(definition => definition.Result).ToArray()))
        .ToArray();

    public IReadOnlyList<string> ResultsFor(string? category, string? channel = null) => Definitions
        .Where(definition => definition.Category.Equals(category?.Trim(), StringComparison.OrdinalIgnoreCase)
            && IsAvailableForChannel(definition, channel))
        .Select(definition => definition.Result)
        .ToArray();

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        const string importKey = "call-dispositions-jsonl-to-postgres-v1";
        if (!await _database.HasCompletedImportAsync(importKey, cancellationToken))
        {
            var imported = 0;
            if (Directory.Exists(_storageDirectory))
            {
                await using var connection = await _database.OpenConnectionAsync(cancellationToken);
                foreach (var path in Directory.EnumerateFiles(_storageDirectory, "*.jsonl")
                    .Where(path => !IsSummaryIndexFile(path)))
                {
                    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                        bufferSize: 8 * 1024, useAsync: true);
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    while (await reader.ReadLineAsync(cancellationToken) is { } line)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try
                        {
                            var stored = JsonSerializer.Deserialize<StoredCallDisposition>(line, SerializerOptions);
                            if (stored is null || string.IsNullOrWhiteSpace(stored.ClientId)) continue;
                            await InsertDispositionAsync(connection, stored, ignoreExisting: true, cancellationToken: cancellationToken);
                            imported++;
                        }
                        catch (JsonException)
                        {
                            _logger.LogWarning("Se ignoró una línea incompleta durante la migración de tipificaciones a PostgreSQL.");
                        }
                    }
                }
            }

            await _database.MarkImportCompletedAsync(importKey, cancellationToken);
            _logger.LogInformation("Se migraron {DispositionCount} tipificaciones históricas a PostgreSQL.", imported);
        }

        // Evita que el primer acceso de Gerencia a Codificación tenga que
        // construir el consolidado completo mientras espera la pantalla.
        try
        {
            await GetHighestWeightSummariesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is PostgresException or NpgsqlException or TimeoutException)
        {
            _logger.LogWarning(exception, "No se pudo precalentar el consolidado de codificación; se reintentará al abrirlo.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Devuelve una fila por CLIENTE_UNICO que tenga tipificaciones, con la
    /// disposición de mayor peso.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, int>> GetWeeklyCountsForAgentAsync(
        string agentId, DateOnly today, CancellationToken cancellationToken = default)
    {
        var monday = today.AddDays(-((int)today.DayOfWeek + 6) % 7);
        var start = OperationalClock.FromMexicoCityLocal(monday.ToDateTime(TimeOnly.MinValue));
        var end = OperationalClock.FromMexicoCityLocal(monday.AddDays(7).ToDateTime(TimeOnly.MinValue));
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT upper(btrim(client_id)), count(*)::integer
            FROM call_dispositions
            WHERE lower(btrim(agent_id)) = lower(@agentId)
              AND recorded_at >= @start AND recorded_at < @end
            GROUP BY upper(btrim(client_id));
            """, connection);
        command.Parameters.AddWithValue("agentId", agentId.Trim());
        command.Parameters.AddWithValue("start", start.ToUniversalTime());
        command.Parameters.AddWithValue("end", end.ToUniversalTime());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) counts[reader.GetString(0)] = reader.GetInt32(1);
        return counts;
    }

    public async Task<IReadOnlyList<ClientDispositionSummary>> GetHighestWeightSummariesAsync(
        CancellationToken cancellationToken = default)
    {
        await _summaryIndexGate.WaitAsync(cancellationToken);
        try
        {
            if (_summaryCache is not null) return _summaryCache;

            var summaries = new List<ClientDispositionSummary>();
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var command = new NpgsqlCommand("""
                SELECT DISTINCT ON (disposition.client_id)
                       disposition.client_id, disposition.recorded_at, disposition.agent_id,
                       COALESCE(canonical.agente, disposition.agent_name),
                       disposition.category, disposition.result, disposition.channel, disposition.phone,
                       disposition.weight
                FROM call_dispositions disposition
                LEFT JOIN crm_agentes_canonicos canonical
                    ON lower(btrim(canonical.agente_id)) = lower(btrim(disposition.agent_id))
                ORDER BY disposition.client_id, disposition.weight DESC, disposition.recorded_at DESC;
                """, connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                summaries.Add(new ClientDispositionSummary(
                    reader.GetString(0),
                    reader.GetFieldValue<DateTimeOffset>(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetString(7),
                    reader.GetInt32(8)));
            }
            _summaryCache = summaries
                .OrderBy(summary => summary.ClientId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return _summaryCache;
        }
        finally
        {
            _summaryIndexGate.Release();
        }
    }

    public async Task<ClientDispositionHistory> GetHistoryAsync(
        string? clientId,
        CancellationToken cancellationToken = default)
    {
        var normalizedClientId = NormalizeClientId(clientId);
        if (normalizedClientId.Length == 0) return ClientDispositionHistory.Empty;

        var gate = _clientGates.GetOrAdd(normalizedClientId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadHistoryLockedAsync(normalizedClientId, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Consulta el historial íntegro de un cliente. Sólo la vista de monitor
    /// de Gerencia lo utiliza después de una búsqueda exacta; la consulta
    /// operativa de agentes conserva su límite compacto de visualización.
    /// </summary>
    public async Task<IReadOnlyList<CallDispositionEntry>> GetFullHistoryAsync(
        string? clientId,
        CancellationToken cancellationToken = default)
    {
        var normalizedClientId = NormalizeClientId(clientId);
        if (normalizedClientId.Length == 0) return [];

        var gate = _clientGates.GetOrAdd(normalizedClientId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadFullHistoryLockedAsync(normalizedClientId, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ClientDispositionHistory> RecordAsync(
        string? clientId,
        string? phone,
        string? category,
        string? result,
        string? channel,
        string? comment,
        string? agentId,
        string? agentName,
        CancellationToken cancellationToken = default)
    {
        if (_postgresDirectory)
        {
            var actor = await _directory.RequireActiveAsync(agentId, cancellationToken);
            agentId = actor.Id;
            agentName = actor.DisplayName;
        }
        var normalizedClientId = NormalizeClientId(clientId);
        var normalizedPhone = TextNormalization.Phone(phone);
        if (normalizedClientId.Length == 0 || normalizedPhone.Length == 0)
        {
            throw new InvalidOperationException("Selecciona un cliente y un teléfono válido antes de registrar la llamada.");
        }

        var normalizedChannel = AvailableChannels.FirstOrDefault(available =>
            available.Equals(channel?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (normalizedChannel is null)
        {
            throw new InvalidOperationException("Selecciona el canal de la gestión.");
        }

        var outcome = Definitions.FirstOrDefault(definition =>
            definition.Category.Equals(category?.Trim(), StringComparison.OrdinalIgnoreCase)
            && definition.Result.Equals(result?.Trim(), StringComparison.OrdinalIgnoreCase)
            && IsAvailableForChannel(definition, normalizedChannel));
        if (outcome is null)
        {
            var isWhatsAppOnlyOutcome = Definitions.Any(definition =>
                definition.Category.Equals(category?.Trim(), StringComparison.OrdinalIgnoreCase)
                && definition.Result.Equals(result?.Trim(), StringComparison.OrdinalIgnoreCase)
                && definition.RequiredChannel is not null);
            throw new InvalidOperationException(isWhatsAppOnlyOutcome
                ? "La tipificación WhatsApp · Se envía WhatsApp solo está disponible con el canal WhatsApp."
                : "Selecciona una categoría y un resultado válidos.");
        }

        var normalizedComment = NormalizeComment(comment);
        if (CountWords(normalizedComment) > 100)
        {
            throw new InvalidOperationException("El comentario puede tener hasta 100 palabras.");
        }

        var snapshotHasPhone = _snapshots.Current.ContactsByClientId
            .TryGetValue(normalizedClientId, out var clientContacts)
            && clientContacts.Any(contact => contact.Phone.Equals(normalizedPhone, StringComparison.Ordinal));
        var stored = new StoredCallDisposition(
            SchemaVersion,
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            normalizedClientId,
            normalizedPhone,
            NormalizeActorValue(agentId, "Sin ID"),
            NormalizeActorValue(agentName, "Agente Ascendra"),
            outcome.Category,
            outcome.Result,
            normalizedChannel,
            outcome.Code,
            outcome.Weight,
            normalizedComment);

        var gate = _clientGates.GetOrAdd(normalizedClientId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            // Una referencia recién anexada puede estar disponible antes del próximo corte.
            if (!snapshotHasPhone)
            {
                var contacts = await ReferenceContactService.FindPersistedByPhoneAsync(
                    connection, normalizedPhone, cancellationToken);
                if (!contacts.Any(contact => string.Equals(contact.ClientId.Trim(), normalizedClientId,
                        StringComparison.OrdinalIgnoreCase) && contact.Phone == normalizedPhone))
                    throw new InvalidOperationException("El teléfono no está asociado a ese CLIENTE_UNICO.");
            }

            await InsertDispositionAsync(connection, stored, ignoreExisting: false, cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is PostgresException or NpgsqlException or TimeoutException)
        {
            _logger.LogError(exception, "No se pudo guardar una tipificación de llamada en PostgreSQL.");
            throw new InvalidOperationException("No se pudo guardar la tipificación. Intenta nuevamente.");
        }
        finally
        {
            gate.Release();
        }

        await UpdateSummaryCacheAsync(stored, cancellationToken);

        NotifyChanged();
        return await GetHistoryAsync(normalizedClientId, cancellationToken);
    }

    private void NotifyChanged()
    {
        var handlers = Changed;
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try { handler(); }
            catch { /* Un monitor desconectado no bloquea al resto. */ }
        }
    }

    /// <summary>
    /// Mantiene caliente el consolidado cuando llega una gestión nueva. Así la
    /// siguiente apertura de Codificación no repite un DISTINCT ON global de
    /// todos los clientes sólo para incorporar un evento conocido.
    /// </summary>
    private async Task UpdateSummaryCacheAsync(StoredCallDisposition stored, CancellationToken cancellationToken)
    {
        await _summaryIndexGate.WaitAsync(cancellationToken);
        try
        {
            if (_summaryCache is null) return;

            var candidate = ToSummary(ToStoredSummary(stored));
            var current = _summaryCache.FirstOrDefault(summary =>
                summary.ClientId.Equals(candidate.ClientId, StringComparison.OrdinalIgnoreCase));
            if (current is not null && !IsHigher(candidate, current)) return;

            _summaryCache = _summaryCache
                .Where(summary => !summary.ClientId.Equals(candidate.ClientId, StringComparison.OrdinalIgnoreCase))
                .Append(candidate)
                .OrderBy(summary => summary.ClientId, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        finally
        {
            _summaryIndexGate.Release();
        }
    }

    private async Task<ClientDispositionHistory> ReadHistoryLockedAsync(
        string normalizedClientId,
        CancellationToken cancellationToken)
    {
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);

        await using var countCommand = new NpgsqlCommand(
            "SELECT COUNT(*) FROM call_dispositions WHERE client_id = @clientId;", connection);
        countCommand.Parameters.AddWithValue("clientId", normalizedClientId);
        var totalEntries = Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken));
        if (totalEntries == 0) return ClientDispositionHistory.Empty;

        var recent = new List<CallDispositionEntry>();
        await using (var recentCommand = new NpgsqlCommand("""
            SELECT disposition.id, disposition.recorded_at, disposition.client_id, disposition.agent_id,
                   COALESCE(canonical.agente, disposition.agent_name),
                   disposition.category, disposition.result, disposition.channel, disposition.phone, disposition.comment
            FROM call_dispositions disposition
            LEFT JOIN crm_agentes_canonicos canonical
                ON lower(btrim(canonical.agente_id)) = lower(btrim(disposition.agent_id))
            WHERE disposition.client_id = @clientId
            ORDER BY disposition.recorded_at DESC
            LIMIT @limit;
            """, connection))
        {
            recentCommand.Parameters.AddWithValue("clientId", normalizedClientId);
            recentCommand.Parameters.AddWithValue("limit", _historyDisplayLimit);
            await using var reader = await recentCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) recent.Add(ReadEntry(reader));
        }
        CallDispositionEntry? highest = null;
        await using (var highestCommand = new NpgsqlCommand("""
            SELECT disposition.id, disposition.recorded_at, disposition.client_id, disposition.agent_id,
                   COALESCE(canonical.agente, disposition.agent_name),
                   disposition.category, disposition.result, disposition.channel, disposition.phone, disposition.comment
            FROM call_dispositions disposition
            LEFT JOIN crm_agentes_canonicos canonical
                ON lower(btrim(canonical.agente_id)) = lower(btrim(disposition.agent_id))
            WHERE disposition.client_id = @clientId
            ORDER BY disposition.weight DESC, disposition.recorded_at DESC
            LIMIT 1;
            """, connection))
        {
            highestCommand.Parameters.AddWithValue("clientId", normalizedClientId);
            await using var reader = await highestCommand.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken)) highest = ReadEntry(reader);
        }

        return new ClientDispositionHistory(recent, totalEntries, highest);
    }

    private async Task<IReadOnlyList<CallDispositionEntry>> ReadFullHistoryLockedAsync(
        string normalizedClientId,
        CancellationToken cancellationToken)
    {
        var entries = new List<CallDispositionEntry>();
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT disposition.id, disposition.recorded_at, disposition.client_id, disposition.agent_id,
                   COALESCE(canonical.agente, disposition.agent_name),
                   disposition.category, disposition.result, disposition.channel, disposition.phone, disposition.comment
            FROM call_dispositions disposition
            LEFT JOIN crm_agentes_canonicos canonical
                ON lower(btrim(canonical.agente_id)) = lower(btrim(disposition.agent_id))
            WHERE disposition.client_id = @clientId
            ORDER BY disposition.recorded_at DESC;
            """, connection);
        command.Parameters.AddWithValue("clientId", normalizedClientId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(ReadEntry(reader));
        }
        return entries;
    }

    private string ClientPath(string normalizedClientId) => Path.Combine(
        _storageDirectory,
        $"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedClientId))).ToLowerInvariant()}.jsonl");

    private static async Task InsertDispositionAsync(
        NpgsqlConnection connection,
        StoredCallDisposition disposition,
        bool ignoreExisting,
        CancellationToken cancellationToken = default)
    {
        var conflictClause = ignoreExisting ? " ON CONFLICT (id) DO NOTHING" : string.Empty;
        await using var command = new NpgsqlCommand($"""
            INSERT INTO call_dispositions (
                id, recorded_at, client_id, phone, agent_id, agent_name,
                category, result, channel, code, weight, comment)
            VALUES (
                @id, @recordedAt, @clientId, @phone, @agentId,
                COALESCE((SELECT canonical.agente FROM crm_agentes_canonicos canonical
                    WHERE lower(btrim(canonical.agente_id)) = lower(btrim(@agentId)) LIMIT 1), @agentName),
                @category, @result, @channel, @code, @weight, @comment){conflictClause};
            """, connection);
        command.Parameters.AddWithValue("id", disposition.Id);
        command.Parameters.AddWithValue("recordedAt", disposition.RecordedAt);
        command.Parameters.AddWithValue("clientId", disposition.ClientId);
        command.Parameters.AddWithValue("phone", disposition.Phone);
        command.Parameters.AddWithValue("agentId", disposition.AgentId);
        command.Parameters.AddWithValue("agentName", disposition.AgentName);
        command.Parameters.AddWithValue("category", disposition.Category);
        command.Parameters.AddWithValue("result", disposition.Result);
        command.Parameters.AddWithValue("channel", disposition.Channel ?? "Sin canal");
        command.Parameters.AddWithValue("code", disposition.Code);
        command.Parameters.AddWithValue("weight", disposition.Weight);
        command.Parameters.AddWithValue("comment", disposition.Comment ?? string.Empty);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private string SummaryIndexPath => Path.Combine(_storageDirectory, SummaryIndexFileName);

    private async Task EnsureSummaryIndexAsync(CancellationToken cancellationToken)
    {
        await _summaryIndexGate.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(SummaryIndexPath)) return;

            Directory.CreateDirectory(_storageDirectory);
            var temporaryPath = Path.Combine(_storageDirectory, $"summary-index-{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var stream = new FileStream(
                    temporaryPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 8 * 1024,
                    useAsync: true))
                {
                    await using var writer = new StreamWriter(
                        stream,
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                        bufferSize: 8 * 1024,
                        leaveOpen: true);
                    foreach (var path in Directory.EnumerateFiles(_storageDirectory, "*.jsonl")
                        .Where(path => !IsSummaryIndexFile(path)))
                    {
                        var summary = await ReadHighestSummaryFromClientFileAsync(path, cancellationToken);
                        if (summary is not null)
                        {
                            await writer.WriteLineAsync(JsonSerializer.Serialize(summary, SerializerOptions));
                        }
                    }

                    await writer.FlushAsync();
                    stream.Flush(flushToDisk: true);
                }

                File.Move(temporaryPath, SummaryIndexPath, overwrite: false);
                _summaryCache = null;
            }
            catch
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                throw;
            }
        }
        finally
        {
            _summaryIndexGate.Release();
        }
    }

    private async Task<StoredDispositionSummary?> ReadHighestSummaryFromClientFileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        StoredDispositionSummary? highest = null;
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 8 * 1024,
            useAsync: true);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            try
            {
                var stored = JsonSerializer.Deserialize<StoredCallDisposition>(line, SerializerOptions);
                if (stored is null || string.IsNullOrWhiteSpace(stored.ClientId)) continue;
                var candidate = ToStoredSummary(stored);
                if (highest is null || IsHigher(candidate, highest)) highest = candidate;
            }
            catch (JsonException)
            {
                // La consulta individual ya tolera una última línea incompleta;
                // el índice aplica la misma regla al reconstruirse.
            }
        }

        return highest;
    }

    private async Task AppendSummaryEventAsync(StoredCallDisposition stored, CancellationToken cancellationToken)
    {
        await _summaryIndexGate.WaitAsync(cancellationToken);
        try
        {
            await using var stream = new FileStream(
                SummaryIndexPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4 * 1024,
                useAsync: true);
            await using var writer = new StreamWriter(
                stream,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                bufferSize: 4 * 1024,
                leaveOpen: true);
            await writer.WriteLineAsync(JsonSerializer.Serialize(ToStoredSummary(stored), SerializerOptions));
            await writer.FlushAsync();
            stream.Flush(flushToDisk: true);
            _summaryCache = null;
        }
        finally
        {
            _summaryIndexGate.Release();
        }
    }

    private async Task InvalidateSummaryIndexAsync()
    {
        await _summaryIndexGate.WaitAsync();
        try
        {
            _summaryCache = null;
            if (File.Exists(SummaryIndexPath)) File.Delete(SummaryIndexPath);
        }
        finally
        {
            _summaryIndexGate.Release();
        }
    }

    private static bool IsHigher(StoredDispositionSummary candidate, StoredDispositionSummary current) =>
        candidate.Weight > current.Weight
        || candidate.Weight == current.Weight && candidate.RecordedAt > current.RecordedAt;

    private static bool IsHigher(ClientDispositionSummary candidate, ClientDispositionSummary current) =>
        candidate.Weight > current.Weight
        || candidate.Weight == current.Weight && candidate.RecordedAt > current.RecordedAt;

    private static StoredDispositionSummary ToStoredSummary(StoredCallDisposition stored) => new(
        stored.ClientId,
        stored.RecordedAt,
        stored.AgentId,
        stored.AgentName,
        stored.Category,
        stored.Result,
        string.IsNullOrWhiteSpace(stored.Channel) ? "Sin canal" : stored.Channel,
        stored.Phone,
        stored.Weight);

    private static ClientDispositionSummary ToSummary(StoredDispositionSummary stored) => new(
        stored.ClientId,
        stored.RecordedAt,
        stored.AgentId,
        stored.AgentName,
        stored.Category,
        stored.Result,
        stored.Channel,
        stored.Phone,
        stored.Weight);

    private static CallDispositionEntry ReadEntry(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetFieldValue<DateTimeOffset>(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetString(6),
        reader.GetString(7),
        reader.GetString(8),
        reader.GetString(9));

    private static bool IsSummaryIndexFile(string path) => Path.GetFileName(path)
        .StartsWith("summary-index", StringComparison.OrdinalIgnoreCase);

    private static CallDispositionEntry ToEntry(StoredCallDisposition stored) => new(
        stored.Id,
        stored.RecordedAt,
        stored.ClientId,
        stored.AgentId,
        stored.AgentName,
        stored.Category,
        stored.Result,
        string.IsNullOrWhiteSpace(stored.Channel) ? "Sin canal" : stored.Channel,
        stored.Phone,
        stored.Comment ?? string.Empty);

    private static string NormalizeClientId(string? value) => (value ?? string.Empty).Trim();
    private static bool IsAvailableForChannel(CallDispositionDefinition definition, string? channel) =>
        definition.RequiredChannel is null
        || definition.RequiredChannel.Equals(channel?.Trim(), StringComparison.OrdinalIgnoreCase);
    private static string NormalizeActorValue(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    private static string NormalizeComment(string? value) => (value ?? string.Empty).Trim();
    private static int CountWords(string value) => string.IsNullOrWhiteSpace(value)
        ? 0
        : value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    private static string ResolveStorageDirectory(string? configuredPath, IWebHostEnvironment environment)
    {
        var path = string.IsNullOrWhiteSpace(configuredPath)
            ? "/var/data/ascendra-call-dispositions"
            : configuredPath.Trim();
        if (!Path.IsPathRooted(path)) return Path.GetFullPath(path, environment.ContentRootPath);
        if (environment.IsDevelopment()
            && path.StartsWith("/var/data/", StringComparison.Ordinal)
            && !Directory.Exists("/var/data"))
        {
            return Path.Combine(environment.ContentRootPath, "data", "generated", Path.GetFileName(path));
        }
        return path;
    }

    private sealed record CallDispositionDefinition(
        string Category,
        string Code,
        string Result,
        int Weight,
        string? RequiredChannel = null);

    private sealed record StoredCallDisposition(
        int SchemaVersion,
        Guid Id,
        DateTimeOffset RecordedAt,
        string ClientId,
        string Phone,
        string AgentId,
        string AgentName,
        string Category,
        string Result,
        string? Channel,
        string Code,
        int Weight,
        string? Comment);

    private sealed record StoredDispositionSummary(
        string ClientId,
        DateTimeOffset RecordedAt,
        string AgentId,
        string AgentName,
        string Category,
        string Result,
        string Channel,
        string Phone,
        int Weight);
}

public sealed class CallDispositionOptions
{
    public const string SectionName = "CallDispositions";
    public string StoragePath { get; init; } = "/var/data/ascendra-call-dispositions";
    public int HistoryDisplayLimit { get; init; } = 80;
}
