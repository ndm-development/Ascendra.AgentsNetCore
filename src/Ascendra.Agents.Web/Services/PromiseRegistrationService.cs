using System.Globalization;
using Ascendra.Agents.Web.Domain;
using Ascendra.Agents.Web.Infrastructure;
using Npgsql;
using NpgsqlTypes;
using Microsoft.Extensions.Options;

namespace Ascendra.Agents.Web.Services;

/// <summary>
/// Registra promesas capturadas por agentes. La cartera y el nombre del
/// cliente se validan contra el mismo corte que utiliza Búsqueda clientes.
/// </summary>
public sealed partial class PromiseRegistrationService(
    ExcelSnapshotStore snapshots,
    PostgresDatabase database,
    AgentDirectoryService agentDirectory,
    IOptions<AgentDirectoryOptions> directoryOptions,
    IOptions<OperationalProcessingOptions> processingOptions,
    PromiseOperationalRecalculationScheduler recalculationScheduler,
    ILogger<PromiseRegistrationService> logger,
    AssignmentService? assignments = null)
{
    private static readonly IReadOnlyList<string> AvailablePromiseTypes =
        ["Liquidación", "Parcial", "Plan de Pago", "Recurrencia", "RMD"];

    private readonly ExcelSnapshotStore _snapshots = snapshots;
    private readonly PostgresDatabase _database = database;
    private readonly ILogger<PromiseRegistrationService> _logger = logger;
    private readonly IOptions<OperationalProcessingOptions> _processingOptions = processingOptions;
    private readonly PromiseOperationalRecalculationScheduler _recalculationScheduler = recalculationScheduler;
    private readonly SemaphoreSlim _reconciliationSyncGate = new(1, 1);
    private string? _lastReconciledSnapshotVersion;

    public event Action? Changed;

    public IReadOnlyList<string> Types => AvailablePromiseTypes;

    public async Task<PromiseClientLookup> LookupClientAsync(
        string? clientId,
        CancellationToken cancellationToken = default,
        string? requestingAgentId = null)
    {
        var normalizedClientId = NormalizeClientId(clientId);
        var client = FindClient(normalizedClientId);
        if (client is null)
        {
            return new PromiseClientLookup(normalizedClientId, string.Empty, false, null, [], [], []);
        }

        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        var activePromise = await FindProtectedPromiseAsync(normalizedClientId, requestingAgentId,
            connection, null, cancellationToken);
        var snapshot = _snapshots.Current;
        var recentPromises = snapshot.PromisesByClientId.TryGetValue(normalizedClientId, out var promises)
            ? promises.OrderByDescending(promise => promise.SourceCreatedAt ?? promise.CreatedOn?.ToDateTime(TimeOnly.MinValue) ?? DateTime.MinValue)
                .ThenByDescending(promise => promise.DatabasePromiseId ?? 0).Take(4).ToArray()
            : [];
        var recentPayments = snapshot.Payments
            .Where(payment => !TextNormalization.IsOrganic(payment.Agent)
                && !TextNormalization.IsOrganic(payment.AssignmentType)
                && payment.ClientId.Equals(normalizedClientId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(payment => payment.ReceivedOn ?? DateOnly.MinValue)
            .Take(4)
            .ToArray();
        return new PromiseClientLookup(normalizedClientId, client.Name, true, activePromise, client.ContactNumbers,
            recentPromises, recentPayments, client.AccountType);
    }

    public async Task<PromiseRegistrationEntry> RegisterAsync(
        string? clientId,
        string? clientNumber,
        DateOnly? promiseDate,
        decimal? initialAmount,
        decimal? weeklyAmount,
        int numberOfWeeks,
        string? promiseType,
        string? agentId,
        CancellationToken cancellationToken = default)
    {
        var normalizedClientId = NormalizeClientId(clientId);
        var clientName = FindClient(normalizedClientId)?.Name
            ?? throw new InvalidOperationException("El CLIENTE_UNICO no existe en la cartera vigente.");
        var normalizedPhone = TextNormalization.Phone(clientNumber);
        if (normalizedPhone.Length != 10)
        {
            throw new InvalidOperationException("Ingresa un número contactado válido de 10 dígitos.");
        }
        if (promiseDate is null)
        {
            throw new InvalidOperationException("Selecciona la fecha de la promesa.");
        }
        if (initialAmount is null || initialAmount < 0 || weeklyAmount is null || weeklyAmount < 0)
        {
            throw new InvalidOperationException("Captura montos válidos iguales o mayores a cero.");
        }
        if (numberOfWeeks is < 0 or > 255)
        {
            throw new InvalidOperationException("El número de semanas debe estar entre 0 y 255.");
        }

        var normalizedType = AvailablePromiseTypes.FirstOrDefault(type =>
            type.Equals(promiseType?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (normalizedType is null)
        {
            throw new InvalidOperationException("Selecciona un tipo de promesa válido.");
        }

        // El nombre nunca llega como dato confiable desde la pantalla. Se
        // resuelve por ID en el headcount vigente para que PostgreSQL conserve
        // siempre el nombre completo canónico elegido para esa persona.
        var agent = await RequireActiveAgentAsync(agentId, cancellationToken);
        var normalizedAgentName = agent.DisplayName;
        var normalizedAgentId = agent.Id;
        var createdAt = DateTimeOffset.UtcNow;
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            // Evita que dos agentes registren simultáneamente promesas vigentes
            // para el mismo cliente aunque ninguna fila previa exista todavía.
            await using (var lockCommand = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtext(upper(@clientId)));", connection, transaction))
            {
                lockCommand.Parameters.AddWithValue("clientId", normalizedClientId);
                await lockCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            var activePromise = await FindProtectedPromiseAsync(
                normalizedClientId, agent.Id, connection, transaction, cancellationToken);
            if (IsAnotherAgentsActivePromise(activePromise, agent))
            {
                throw OtherAgentActivePromiseException(activePromise!);
            }

            await using var insert = new NpgsqlCommand("""
                INSERT INTO promesas (
                    cliente_unico, agente, numero_cliente, fecha_promesa,
                    monto_inicial, monto_semanal, tipo_promesa, numero_semanas,
                    fecha_creacion, usu_alta)
                VALUES (
                    @clientId, @agentName, @clientNumber, @promiseDate,
                    @initialAmount, @weeklyAmount, @promiseType, @numberOfWeeks,
                    @createdAt, @agentId)
                RETURNING id_promesa;
                """, connection, transaction);
            insert.Parameters.AddWithValue("clientId", normalizedClientId);
            insert.Parameters.AddWithValue("agentName", normalizedAgentName);
            insert.Parameters.AddWithValue("clientNumber", normalizedPhone);
            insert.Parameters.AddWithValue("promiseDate", promiseDate.Value);
            insert.Parameters.Add(new NpgsqlParameter("initialAmount", NpgsqlDbType.Numeric) { Value = initialAmount.Value });
            insert.Parameters.Add(new NpgsqlParameter("weeklyAmount", NpgsqlDbType.Numeric) { Value = weeklyAmount.Value });
            insert.Parameters.AddWithValue("promiseType", normalizedType);
            insert.Parameters.AddWithValue("numberOfWeeks", checked((short)numberOfWeeks));
            insert.Parameters.AddWithValue("createdAt", createdAt);
            insert.Parameters.AddWithValue("agentId", normalizedAgentId);
            var idPromise = Convert.ToInt32(await insert.ExecuteScalarAsync(cancellationToken));

            await transaction.CommitAsync(cancellationToken);
            var entry = new PromiseRegistrationEntry(
                idPromise, normalizedClientId, clientName, normalizedAgentName,
                normalizedPhone, promiseDate.Value, initialAmount, weeklyAmount,
                normalizedType, numberOfWeeks, createdAt, normalizedAgentId);
            await TryAnchorAssignmentAsync(normalizedClientId, normalizedAgentId, idPromise, cancellationToken);
            QueueRecalculationAfterPromiseChange("registrada", idPromise);
            NotifyChanged();
            return entry;
        }
        catch (Exception exception) when (exception is PostgresException or NpgsqlException or TimeoutException)
        {
            _logger.LogError(exception, "No se pudo registrar una promesa en PostgreSQL.");
            throw new InvalidOperationException("No se pudo guardar la promesa. Intenta nuevamente.");
        }
    }

    /// <summary>
    /// Registros que todavía no vienen identificados en el corte de promesas.
    /// Al estar presentes en el Excel con IdPromesa_Ascendra, el corte se
    /// vuelve la única versión visible y esta fila deja de duplicarse.
    /// </summary>
    public async Task<IReadOnlyList<PromiseRegistrationEntry>> GetPendingForAgentAsync(
        string? agentId,
        CancellationToken cancellationToken = default) =>
        FilterReconciled(await GetEntriesAsync(
            "WHERE origen = 'Ascendra' AND usu_alta = @agentId", "agentId", NormalizeRequired(agentId, "Sin ID"), cancellationToken));

    public async Task<IReadOnlyList<PromiseRegistrationEntry>> GetPendingForTeamAsync(
        CancellationToken cancellationToken = default) =>
        FilterReconciled(await GetEntriesAsync("WHERE origen = 'Ascendra'", null, null, cancellationToken));

    /// <summary>
    /// Fuente de la pestaña Equipo → Promesas. Antes de leer, replica al
    /// registro operativo el estatus calculado por el último cruce válido.
    /// Así Gerencia, Monitoreo y los agentes comparten el mismo resultado.
    /// </summary>
    public async Task<IReadOnlyList<DatabasePromiseEntry>> GetAllForTeamAsync(
        CancellationToken cancellationToken = default)
    {
        await SynchronizeReconciledStatusesAsync(cancellationToken);
        var reconciledStatuses = ReconciledStatuses(_snapshots.Current).Statuses;
        var entries = new List<DatabasePromiseEntry>();
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id_promesa, cliente_unico, agente, usu_alta, numero_cliente,
                   fecha_promesa, monto_inicial, monto_semanal, tipo_promesa,
                   numero_semanas, fecha_creacion, estatus, origen,
                   modificado_por, fecha_modificacion
            FROM promesas
            ORDER BY fecha_creacion DESC, id_promesa DESC;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var entry = ReadDatabasePromiseEntry(reader);
            // Si PostgreSQL no estuvo disponible durante la sincronización,
            // la consola sigue mostrando el resultado autoritativo del corte.
            if (entry.Origin.Equals("Ascendra", StringComparison.OrdinalIgnoreCase)
                && reconciledStatuses.TryGetValue(entry.IdPromise, out var reconciledStatus))
            {
                entry = entry with { Status = reconciledStatus };
            }
            entries.Add(entry);
        }
        return entries;
    }

    /// <summary>
    /// Copia una vez por corte los estatus calculados por el proceso de
    /// cruces. Sólo toca altas de Ascendra enlazadas mediante
    /// IdPromesa_Ascendra; el histórico y las modificaciones administrativas
    /// permanecen intactos.
    /// </summary>
    public async Task SynchronizeReconciledStatusesAsync(
        CancellationToken cancellationToken = default)
    {
        if (_processingOptions.Value.UsePostgres) return;
        var snapshot = _snapshots.Current;
        if (snapshot == AgentDataSnapshot.Empty
            || string.Equals(Volatile.Read(ref _lastReconciledSnapshotVersion), snapshot.Version, StringComparison.Ordinal))
        {
            return;
        }

        await _reconciliationSyncGate.WaitAsync(cancellationToken);
        try
        {
            snapshot = _snapshots.Current;
            if (snapshot == AgentDataSnapshot.Empty
                || string.Equals(Volatile.Read(ref _lastReconciledSnapshotVersion), snapshot.Version, StringComparison.Ordinal))
            {
                return;
            }

            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            var reconciliation = await ReconciledStatusesAsync(snapshot, connection, cancellationToken);
            var statuses = reconciliation.Statuses;
            if (reconciliation.ConflictingIds > 0)
            {
                _logger.LogWarning(
                    "El corte contiene {ConflictingIds} IdPromesa_Ascendra con estatus contradictorios; se omitieron de la sincronización.",
                    reconciliation.ConflictingIds);
            }
            if (reconciliation.AmbiguousFallbacks > 0)
            {
                _logger.LogWarning(
                    "Se omitieron {AmbiguousFallbacks} promesas sin IdPromesa_Ascendra porque su coincidencia no fue única.",
                    reconciliation.AmbiguousFallbacks);
            }

            if (statuses.Count == 0)
            {
                Volatile.Write(ref _lastReconciledSnapshotVersion, snapshot.Version);
                return;
            }

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var update = new NpgsqlCommand("""
                UPDATE promesas
                SET estatus = @status
                WHERE id_promesa = @idPromise
                  AND origen = 'Ascendra'
                  AND estatus IS DISTINCT FROM @status;
                """, connection, transaction);
            var idParameter = update.Parameters.Add("idPromise", NpgsqlDbType.Integer);
            var statusParameter = update.Parameters.Add("status", NpgsqlDbType.Text);
            var updatedCount = 0;
            foreach (var (idPromise, status) in statuses.OrderBy(pair => pair.Key))
            {
                idParameter.Value = idPromise;
                statusParameter.Value = status;
                updatedCount += await update.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);

            Volatile.Write(ref _lastReconciledSnapshotVersion, snapshot.Version);
            if (updatedCount > 0)
            {
                _logger.LogInformation(
                    "Se sincronizaron {UpdatedCount} estatus de promesas desde el corte reconciliado de Ascendra; {FallbackMatches} se enlazaron mediante la llave segura de compatibilidad.",
                    updatedCount, reconciliation.FallbackMatches);
                NotifyChanged();
            }
        }
        catch (Exception exception) when (exception is PostgresException or NpgsqlException or TimeoutException)
        {
            // No sustituye el corte en memoria ni impide que Supervisión vea
            // el estatus correcto mientras PostgreSQL se recupera.
            _logger.LogError(exception, "No se pudieron sincronizar los estatus reconciliados de promesas en PostgreSQL.");
        }
        finally
        {
            _reconciliationSyncGate.Release();
        }
    }

    /// <summary>
    /// Corrección exclusiva de Gerencia y Dirección. La reasignación actualiza
    /// tanto el nombre mostrado como UsuAlta, para conservar el vínculo del
    /// registro con el agente activo seleccionado.
    /// </summary>
    public async Task<DatabasePromiseEntry> UpdateAsync(
        PromiseEditRequest request,
        AgentUser editor,
        CancellationToken cancellationToken = default)
    {
        var canonicalEditor = await RequireActiveAgentAsync(editor.Id, cancellationToken);
        if (!canonicalEditor.CanManagePromises)
        {
            throw new InvalidOperationException("No tienes permiso para modificar promesas.");
        }
        if (request.IdPromise <= 0)
        {
            throw new InvalidOperationException("Selecciona una promesa válida.");
        }

        var clientId = NormalizeClientId(request.ClientId);
        if (FindClient(clientId) is null)
        {
            throw new InvalidOperationException("El CLIENTE_UNICO no existe en la cartera vigente.");
        }
        var phone = TextNormalization.Phone(request.ClientNumber);
        if (phone.Length != 10)
        {
            throw new InvalidOperationException("Ingresa un número contactado válido de 10 dígitos.");
        }
        if (request.InitialAmount is < 0 || request.WeeklyAmount is < 0)
        {
            throw new InvalidOperationException("Los montos no pueden ser negativos.");
        }
        if (request.NumberOfWeeks is < 0 or > 255)
        {
            throw new InvalidOperationException("El número de semanas debe estar entre 0 y 255.");
        }
        var promiseType = AvailablePromiseTypes.FirstOrDefault(type =>
            type.Equals(request.PromiseType?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (promiseType is null)
        {
            throw new InvalidOperationException("Selecciona un tipo de promesa válido.");
        }
        var assignableUsers = directoryOptions.Value.UsePostgres
            ? (await agentDirectory.GetAsync(cancellationToken)).Users : _snapshots.Current.Users;
        var assignee = assignableUsers.FirstOrDefault(user =>
            user.CanBeAssignedPromise
            && user.Id.Equals(request.AssignedAgentId?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (assignee is null)
        {
            throw new InvalidOperationException("Selecciona un agente activo para reasignar la promesa.");
        }

        var createdAt = OperationalClock.FromMexicoCityLocal(request.CreatedAtLocal).ToUniversalTime();
        var modifiedAt = DateTimeOffset.UtcNow;
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var history = new NpgsqlCommand("""
                INSERT INTO promesas_historial (
                    id_promesa, accion, registrado_en, registrado_por,
                    datos_anteriores, datos_nuevos)
                SELECT p.id_promesa, 'Modificación', @modifiedAt, @modifiedBy,
                       to_jsonb(p),
                       jsonb_build_object(
                           'cliente_unico', @clientId,
                           'agente', @agentName,
                           'usu_alta', @agentId,
                           'numero_cliente', @clientNumber,
                           'fecha_promesa', @promiseDate,
                           'monto_inicial', @initialAmount,
                           'monto_semanal', @weeklyAmount,
                           'tipo_promesa', @promiseType,
                           'numero_semanas', @numberOfWeeks,
                           'fecha_creacion', @createdAt,
                           'modificado_por', @modifiedBy,
                           'fecha_modificacion', @modifiedAt)
                FROM promesas AS p
                WHERE p.id_promesa = @idPromise;
                """, connection, transaction))
            {
                AddEditParameters(history, request.IdPromise, clientId, assignee, phone, request,
                    promiseType, createdAt, canonicalEditor.DisplayName, modifiedAt);
                if (await history.ExecuteNonQueryAsync(cancellationToken) == 0)
                {
                    throw new InvalidOperationException("La promesa ya no existe.");
                }
            }

            DatabasePromiseEntry updated;
            await using (var command = new NpgsqlCommand("""
                UPDATE promesas
                SET cliente_unico = @clientId,
                    agente = @agentName,
                    usu_alta = @agentId,
                    numero_cliente = @clientNumber,
                    fecha_promesa = @promiseDate,
                    monto_inicial = @initialAmount,
                    monto_semanal = @weeklyAmount,
                    tipo_promesa = @promiseType,
                    numero_semanas = @numberOfWeeks,
                    fecha_creacion = @createdAt,
                    modificado_por = @modifiedBy,
                    fecha_modificacion = @modifiedAt
                WHERE id_promesa = @idPromise
                RETURNING id_promesa, cliente_unico, agente, usu_alta, numero_cliente,
                          fecha_promesa, monto_inicial, monto_semanal, tipo_promesa,
                          numero_semanas, fecha_creacion, estatus, origen,
                          modificado_por, fecha_modificacion;
                """, connection, transaction))
            {
                AddEditParameters(command, request.IdPromise, clientId, assignee, phone, request,
                    promiseType, createdAt, canonicalEditor.DisplayName, modifiedAt);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw new InvalidOperationException("La promesa ya no existe.");
                }
                updated = ReadDatabasePromiseEntry(reader);
            }
            await transaction.CommitAsync(cancellationToken);
            await TryAnchorAssignmentAsync(updated.ClientId, updated.AgentId, updated.IdPromise, cancellationToken);
            QueueRecalculationAfterPromiseChange("actualizada", request.IdPromise);
            NotifyChanged();
            return updated;
        }
        catch (Exception exception) when (exception is PostgresException or NpgsqlException or TimeoutException)
        {
            _logger.LogError(exception, "No se pudo modificar la promesa {PromiseId} en PostgreSQL.", request.IdPromise);
            throw new InvalidOperationException("No se pudo modificar la promesa. Intenta nuevamente.");
        }
    }

    /// <summary>Elimina una promesa sin perder su evidencia administrativa.</summary>
    public async Task DeleteAsync(
        int idPromise,
        AgentUser editor,
        CancellationToken cancellationToken = default)
    {
        var canonicalEditor = await RequireActiveAgentAsync(editor.Id, cancellationToken);
        if (!canonicalEditor.CanManagePromises)
        {
            throw new InvalidOperationException("No tienes permiso para eliminar promesas.");
        }
        if (idPromise <= 0)
        {
            throw new InvalidOperationException("Selecciona una promesa válida.");
        }

        var deletedAt = DateTimeOffset.UtcNow;
        try
        {
            await using var connection = await _database.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var history = new NpgsqlCommand("""
                INSERT INTO promesas_historial (
                    id_promesa, accion, registrado_en, registrado_por,
                    datos_anteriores, datos_nuevos)
                SELECT p.id_promesa, 'Eliminación', @deletedAt, @deletedBy,
                       to_jsonb(p), NULL
                FROM promesas AS p
                WHERE p.id_promesa = @idPromise;
                """, connection, transaction))
            {
                history.Parameters.AddWithValue("idPromise", idPromise);
                history.Parameters.AddWithValue("deletedAt", deletedAt);
                history.Parameters.AddWithValue("deletedBy", canonicalEditor.DisplayName);
                if (await history.ExecuteNonQueryAsync(cancellationToken) == 0)
                {
                    throw new InvalidOperationException("La promesa ya no existe.");
                }
            }
            await using (var delete = new NpgsqlCommand(
                "DELETE FROM promesas WHERE id_promesa = @idPromise;", connection, transaction))
            {
                delete.Parameters.AddWithValue("idPromise", idPromise);
                if (await delete.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    throw new InvalidOperationException("La promesa ya no existe.");
                }
            }
            await transaction.CommitAsync(cancellationToken);
            QueueRecalculationAfterPromiseChange("eliminada", idPromise);
            NotifyChanged();
        }
        catch (Exception exception) when (exception is PostgresException or NpgsqlException or TimeoutException)
        {
            _logger.LogError(exception, "No se pudo eliminar la promesa {PromiseId} en PostgreSQL.", idPromise);
            throw new InvalidOperationException("No se pudo eliminar la promesa. Intenta nuevamente.");
        }
    }

    public async Task<IReadOnlyList<PromiseCrossSourceEntry>> GetCrossSourceAsync(
        CancellationToken cancellationToken = default)
    {
        var entries = new List<PromiseCrossSourceEntry>();
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id_promesa, id_promesa_origen, origen, cliente_unico,
                   numero_cliente, agente, usu_alta, fecha_promesa,
                   monto_inicial, monto_semanal, tipo_promesa, numero_semanas,
                   fecha_creacion
            FROM promesas
            ORDER BY fecha_creacion, id_promesa;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var registrationId = reader.GetInt32(0);
            var origin = reader.IsDBNull(2) ? "Ascendra" : reader.GetString(2);
            var historicalId = reader.IsDBNull(1) ? null : reader.GetString(1);
            var isAscendra = origin.Equals("Ascendra", StringComparison.OrdinalIgnoreCase);
            var agentId = reader.IsDBNull(6) ? null : reader.GetString(6);
            var agentName = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);
            entries.Add(new PromiseCrossSourceEntry(
                registrationId,
                !isAscendra && !string.IsNullOrWhiteSpace(historicalId)
                    ? historicalId
                    : $"ASC-{registrationId:D6}",
                isAscendra ? registrationId : null,
                reader.GetString(3),
                reader.GetString(4),
                CanonicalAgentName(agentId, agentName),
                agentId,
                reader.GetFieldValue<DateOnly>(7),
                reader.IsDBNull(8) ? null : reader.GetDecimal(8),
                reader.IsDBNull(9) ? null : reader.GetDecimal(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.GetInt16(11),
                reader.GetFieldValue<DateTimeOffset>(12)));
        }
        return entries;
    }

    /// <summary>
    /// Obtiene las bajas persistentes de promesas. Al eliminar una promesa
    /// histórica, su fila ya no vive en <c>promesas</c>, pero el corte Excel
    /// anterior puede seguir teniéndola; esta marca evita que resurja en la
    /// cuenta del agente o en Gerencia.
    /// </summary>
    public async Task<IReadOnlyList<DeletedPromiseCrossSourceEntry>> GetDeletedCrossSourceEntriesAsync(
        CancellationToken cancellationToken = default)
    {
        var entries = new List<DeletedPromiseCrossSourceEntry>();
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT DISTINCT ON (id_promesa)
                   id_promesa,
                   datos_anteriores ->> 'id_promesa_origen' AS id_promesa_origen,
                   COALESCE(datos_anteriores ->> 'origen', 'Ascendra') AS origen
            FROM promesas_historial
            WHERE accion = 'Eliminación'
            ORDER BY id_promesa, registrado_en DESC, id DESC;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var databasePromiseId = reader.GetInt32(0);
            var origin = reader.IsDBNull(2) ? "Ascendra" : reader.GetString(2);
            var isAscendra = origin.Equals("Ascendra", StringComparison.OrdinalIgnoreCase);
            entries.Add(new DeletedPromiseCrossSourceEntry(
                databasePromiseId,
                !isAscendra && !reader.IsDBNull(1) ? reader.GetString(1) : null,
                isAscendra ? databasePromiseId : null));
        }
        return entries;
    }

    /// <summary>
    /// El cruce conserva el estatus y el nombre provenientes del Excel. Los
    /// campos administrativos y las bajas se resuelven desde PostgreSQL, para
    /// que los cambios de Gerencia se reflejen antes del siguiente cruce.
    /// </summary>
    public static IReadOnlyList<PromiseRecord> ApplyStoredEdits(
        IReadOnlyList<PromiseRecord> snapshotPromises,
        IReadOnlyList<PromiseCrossSourceEntry> storedPromises,
        IReadOnlyList<DeletedPromiseCrossSourceEntry> deletedPromises)
    {
        var storedByKey = storedPromises
            .GroupBy(StoredPromiseKey)
            .ToDictionary(
                group => group.Key,
                group => group.OrderByDescending(entry => entry.CreatedAt).First(),
                StringComparer.Ordinal);
        var deletedKeys = deletedPromises
            .Select(DeletedPromiseKey)
            .Where(key => key is not null)
            .Cast<string>()
            .ToHashSet(StringComparer.Ordinal);

        return snapshotPromises
            .Where(snapshot => !deletedKeys.Contains(SnapshotPromiseKey(snapshot)))
            .Select(snapshot =>
        {
            if (!storedByKey.TryGetValue(SnapshotPromiseKey(snapshot), out var stored)) return snapshot;

            return snapshot with
            {
                DatabasePromiseId = stored.DatabasePromiseId,
                ClientId = stored.ClientId,
                ClientNumber = stored.ClientNumber,
                Agent = string.IsNullOrWhiteSpace(stored.AgentName) ? snapshot.Agent : stored.AgentName,
                AgentId = string.IsNullOrWhiteSpace(stored.AgentId) ? snapshot.AgentId : stored.AgentId,
                PromiseDate = stored.PromiseDate,
                InitialAmount = stored.InitialAmount ?? snapshot.InitialAmount,
                WeeklyAmount = stored.WeeklyAmount ?? snapshot.WeeklyAmount,
                Type = string.IsNullOrWhiteSpace(stored.PromiseType) ? snapshot.Type : stored.PromiseType,
                NumberOfWeeks = stored.NumberOfWeeks,
                CreatedOn = OperationalClock.Date(stored.CreatedAt),
            };
        }).ToArray();
    }

    private static string SnapshotPromiseKey(PromiseRecord promise) =>
        promise.AscendraRegistrationId is int registrationId
            ? $"ascendra:{registrationId}"
            : $"historial:{promise.Id.Trim()}";

    private static string StoredPromiseKey(PromiseCrossSourceEntry promise) =>
        promise.AscendraRegistrationId is int registrationId
            ? $"ascendra:{registrationId}"
            : $"historial:{promise.PromiseId.Trim()}";

    private static string? DeletedPromiseKey(DeletedPromiseCrossSourceEntry promise) =>
        promise.AscendraRegistrationId is int registrationId
            ? $"ascendra:{registrationId}"
            : string.IsNullOrWhiteSpace(promise.PromiseId)
                ? null
                : $"historial:{promise.PromiseId.Trim()}";

    private async Task<IReadOnlyList<PromiseRegistrationEntry>> GetEntriesAsync(
        string whereClause,
        string? parameterName,
        string? parameterValue,
        CancellationToken cancellationToken)
    {
        var entries = new List<PromiseRegistrationEntry>();
        await using var connection = await _database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT id_promesa, cliente_unico, agente, numero_cliente, fecha_promesa,
                   monto_inicial, monto_semanal, tipo_promesa, numero_semanas,
                   fecha_creacion, usu_alta
            FROM promesas
            {whereClause}
            ORDER BY fecha_creacion DESC, id_promesa DESC
            LIMIT 500;
            """, connection);
        if (parameterName is not null && parameterValue is not null)
        {
            command.Parameters.AddWithValue(parameterName, parameterValue);
        }
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var clientId = reader.GetString(1);
            var agentId = reader.GetString(10);
            entries.Add(new PromiseRegistrationEntry(
                reader.GetInt32(0),
                clientId,
                FindClient(clientId)?.Name ?? "Nombre no disponible en cartera vigente",
                CanonicalAgentName(agentId, reader.GetString(2)),
                reader.GetString(3),
                reader.GetFieldValue<DateOnly>(4),
                reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                reader.GetString(7),
                reader.GetInt16(8),
                reader.GetFieldValue<DateTimeOffset>(9),
                agentId));
        }
        return entries;
    }

    // Consulta y guardado usan el mismo criterio. Una promesa propia nunca oculta una ajena.
    private async Task<PromiseActiveLock?> FindProtectedPromiseAsync(
        string clientId, string? requestingAgentId, NpgsqlConnection connection,
        NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var today = OperationalClock.Date(DateTimeOffset.UtcNow);
        var candidates = new List<PromiseActiveLock>();
        var postgresCut = _processingOptions.Value.UsePostgres;
        if (!postgresCut && _snapshots.Current.PromisesByClientId.TryGetValue(clientId, out var entries))
        {
            foreach (var row in entries)
                if (row.PromiseDate is { } date && ProtectsPromise(row.Status, date, today))
                    candidates.Add(new(row.Id, date, "corte", row.AgentId));
        }

        // Tomar el titular actual del registro, incluso después de un reparto sin nuevo corte.
        await using var command = new NpgsqlCommand("""
            SELECT p.id_promesa, p.fecha_promesa,
                   CASE WHEN lower(btrim(p.estatus))='no validada' THEN p.estatus
                        ELSE coalesce(c.estatus, p.estatus, '') END, p.usu_alta
            FROM promesas p
            LEFT JOIN crm_proceso_promesas_vigentes c ON @postgres AND c.id_promesa_base=p.id_promesa
            WHERE upper(btrim(coalesce(p.cliente_unico,'')))=upper(@clientId)
              AND p.fecha_promesa IS NOT NULL
              AND (p.origen='Ascendra' OR c.id_promesa_base IS NOT NULL)
            ORDER BY p.fecha_promesa, p.id_promesa
            """, connection, transaction);
        command.Parameters.AddWithValue("clientId", clientId);
        command.Parameters.AddWithValue("postgres", postgresCut);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt32(0);
            if (!postgresCut && IsIncludedInCurrentCut(id)) continue;
            var date = reader.GetFieldValue<DateOnly>(1);
            if (!ProtectsPromise(reader.GetString(2), date, today)) continue;
            candidates.Add(new(id.ToString("D2"), date, "Ascendra",
                reader.IsDBNull(3) ? string.Empty : reader.GetString(3)));
        }
        return candidates.OrderBy(p => !string.IsNullOrWhiteSpace(requestingAgentId) &&
                TextNormalization.AgentId(p.AgentId).Equals(requestingAgentId, StringComparison.OrdinalIgnoreCase))
            .ThenBy(p => p.PromiseDate).FirstOrDefault();
    }

    // Un pago anticipado cuenta para recuperación sin liberar al cliente antes de la fecha pactada.
    public static bool ProtectsPromise(string? status, DateOnly promised, DateOnly today) =>
        TextNormalization.Normalize(status) switch
        {
            "" or "vigente" or "esperando pago" or "pendiente de pago" => true,
            "activa" or "pagada" or "cumplida" or "cumplido" => today <= promised,
            _ => false
        };

    private static bool IsAnotherAgentsActivePromise(PromiseActiveLock? activePromise, AgentUser agent) =>
        activePromise is not null
        && agent.IsAgent
        && !TextNormalization.AgentId(activePromise.AgentId).Equals(agent.Id, StringComparison.OrdinalIgnoreCase);

    private async Task TryAnchorAssignmentAsync(string clientId, string agentId, int promiseId,
        CancellationToken cancellationToken)
    {
        if (assignments is null) return;
        try
        {
            await assignments.AnchorPromiseAsync(clientId, agentId, promiseId, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidOperationException or NpgsqlException or TimeoutException)
        {
            // La promesa ya está confirmada y no se debe presentar como fallo
            // de captura. El próximo recálculo de asignación vuelve a evaluar
            // el anclaje, y el incidente queda trazado en el servidor.
            _logger.LogWarning(exception, "No se pudo anclar la cuenta {ClientId} a la promesa {PromiseId}.", clientId, promiseId);
        }
    }

    private async Task<ReconciledStatusResult> ReconciledStatusesAsync(
        AgentDataSnapshot snapshot,
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        var direct = ReconciledStatuses(snapshot);
        var candidates = snapshot.Promises
            .Where(promise => promise.AscendraRegistrationId is null && !string.IsNullOrWhiteSpace(promise.Status))
            .Select(promise => new ReconciliationCandidate(promise, ReconciliationKey(promise)))
            .Where(candidate => candidate.Key is not null)
            .ToArray();
        if (candidates.Length == 0) return direct;

        var groupedCandidates = candidates.GroupBy(candidate => candidate.Key!, StringComparer.Ordinal).ToArray();
        var uniqueCandidates = groupedCandidates
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .ToArray();
        var ambiguousFallbacks = groupedCandidates.Count(group => group.Count() > 1);
        if (uniqueCandidates.Length == 0)
        {
            return direct with { AmbiguousFallbacks = ambiguousFallbacks };
        }

        var clientIds = uniqueCandidates
            .Select(candidate => candidate.Promise.ClientId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var databaseByKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        await using var command = new NpgsqlCommand("""
            SELECT id_promesa, cliente_unico, agente, usu_alta, fecha_promesa,
                   monto_inicial, monto_semanal, tipo_promesa, numero_semanas
            FROM promesas
            WHERE origen = 'Ascendra'
              AND cliente_unico = ANY(@clientIds);
            """, connection);
        command.Parameters.AddWithValue("clientIds", NpgsqlDbType.Array | NpgsqlDbType.Text, clientIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = ReconciliationKey(
                reader.GetString(1),
                reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                reader.GetFieldValue<DateOnly>(4),
                reader.IsDBNull(5) ? null : reader.GetDecimal(5),
                reader.IsDBNull(6) ? null : reader.GetDecimal(6),
                reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetInt16(8));
            if (key is null) continue;
            if (!databaseByKey.TryGetValue(key, out var ids))
            {
                ids = [];
                databaseByKey[key] = ids;
            }
            ids.Add(reader.GetInt32(0));
        }

        var statuses = direct.Statuses.ToDictionary(pair => pair.Key, pair => pair.Value);
        var fallbackMatches = 0;
        foreach (var candidate in uniqueCandidates)
        {
            if (!databaseByKey.TryGetValue(candidate.Key!, out var ids)) continue;
            if (ids.Count != 1)
            {
                ambiguousFallbacks++;
                continue;
            }

            statuses[ids[0]] = candidate.Promise.Status.Trim();
            fallbackMatches++;
        }
        return new ReconciledStatusResult(statuses, direct.ConflictingIds, ambiguousFallbacks, fallbackMatches);
    }

    private static ReconciledStatusResult ReconciledStatuses(
        AgentDataSnapshot snapshot)
    {
        var statuses = new Dictionary<int, string>();
        var conflictingIds = 0;
        foreach (var group in snapshot.Promises
                     .Where(promise => promise.AscendraRegistrationId is not null)
                     .GroupBy(promise => promise.AscendraRegistrationId!.Value))
        {
            var candidates = group
                .Select(promise => promise.Status?.Trim())
                .Where(status => !string.IsNullOrWhiteSpace(status))
                .GroupBy(TextNormalization.Normalize, StringComparer.Ordinal)
                .ToArray();

            if (candidates.Length == 0) continue;
            if (candidates.Length > 1)
            {
                conflictingIds++;
                continue;
            }

            statuses[group.Key] = candidates[0].First()!;
        }
        return new ReconciledStatusResult(statuses, conflictingIds, 0, 0);
    }

    /// <summary>
    /// Llave de compatibilidad usada exclusivamente cuando un corte heredado
    /// omite IdPromesa_Ascendra. La fecha-hora de creación no participa: al
    /// exportar, el cruce puede convertir UTC a CDMX o truncar milisegundos,
    /// aunque se trate de la misma promesa. Los campos operativos se exigen
    /// completos y la sincronización sólo actualiza coincidencias uno-a-uno;
    /// si hay duda, la fila se deja intacta hasta recibir el identificador
    /// correcto.
    /// </summary>
    private static string? ReconciliationKey(PromiseRecord promise) => ReconciliationKey(
        promise.ClientId,
        promise.AgentId,
        promise.PromiseDate,
        promise.InitialAmount,
        promise.WeeklyAmount,
        promise.Type,
        promise.NumberOfWeeks);

    private static string? ReconciliationKey(
        string clientId,
        string agentId,
        DateOnly? promiseDate,
        decimal? initialAmount,
        decimal? weeklyAmount,
        string promiseType,
        int? numberOfWeeks)
    {
        var normalizedClient = clientId?.Trim();
        var normalizedAgent = TextNormalization.AgentId(agentId);
        var normalizedType = TextNormalization.Normalize(promiseType);
        if (string.IsNullOrWhiteSpace(normalizedClient)
            || string.IsNullOrWhiteSpace(normalizedAgent)
            || promiseDate is null
            || initialAmount is null
            || weeklyAmount is null
            || string.IsNullOrWhiteSpace(normalizedType)
            || numberOfWeeks is null)
        {
            return null;
        }

        return string.Join('\u001f',
            normalizedClient.ToUpperInvariant(),
            normalizedAgent,
            promiseDate.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            initialAmount.Value.ToString("0.################", CultureInfo.InvariantCulture),
            weeklyAmount.Value.ToString("0.################", CultureInfo.InvariantCulture),
            normalizedType,
            numberOfWeeks.Value.ToString(CultureInfo.InvariantCulture));
    }

    private sealed record ReconciliationCandidate(PromiseRecord Promise, string? Key);

    private sealed record ReconciledStatusResult(
        IReadOnlyDictionary<int, string> Statuses,
        int ConflictingIds,
        int AmbiguousFallbacks,
        int FallbackMatches);

    private IReadOnlyList<PromiseRegistrationEntry> FilterReconciled(
        IReadOnlyList<PromiseRegistrationEntry> entries) =>
        entries.Where(entry => !IsIncludedInCurrentCut(entry.IdPromise)).ToArray();

    private bool IsIncludedInCurrentCut(int registrationId) =>
        _snapshots.Current.AscendraRegistrationIds.Contains(registrationId);

    private DatabasePromiseEntry ReadDatabasePromiseEntry(NpgsqlDataReader reader)
    {
        var clientId = reader.GetString(1);
        var agentId = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
        var agentName = reader.IsDBNull(2) ? "Sin agente" : reader.GetString(2);
        return new DatabasePromiseEntry(
            reader.GetInt32(0),
            clientId,
            FindClient(clientId)?.Name ?? "Nombre no disponible en cartera vigente",
            CanonicalAgentName(agentId, agentName),
            agentId,
            reader.GetString(4),
            reader.GetFieldValue<DateOnly>(5),
            reader.IsDBNull(6) ? null : reader.GetDecimal(6),
            reader.IsDBNull(7) ? null : reader.GetDecimal(7),
            reader.IsDBNull(8) ? "Sin tipo" : reader.GetString(8),
            reader.GetInt16(9),
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.IsDBNull(11) ? "Pendiente de pago" : reader.GetString(11),
            reader.IsDBNull(12) ? "Ascendra" : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14));
    }

    private async Task<AgentUser> RequireActiveAgentAsync(string? agentId, CancellationToken cancellationToken)
    {
        if (directoryOptions.Value.UsePostgres)
            return await agentDirectory.RequireActiveAsync(agentId, cancellationToken);
        var normalizedId = TextNormalization.AgentId(agentId);
        var agent = _snapshots.Current.Users.FirstOrDefault(user =>
            user.IsActive && user.Id.Equals(normalizedId, StringComparison.OrdinalIgnoreCase));
        if (agent is null)
        {
            throw new InvalidOperationException("El agente ya no está activo en el headcount.");
        }
        return agent;
    }

    private string CanonicalAgentName(string? agentId, string? fallback)
    {
        var normalizedId = TextNormalization.AgentId(agentId);
        var agent = _snapshots.Current.AgentDirectory.FirstOrDefault(candidate =>
            candidate.Id.Equals(normalizedId, StringComparison.OrdinalIgnoreCase));
        return agent?.DisplayName
            ?? (string.IsNullOrWhiteSpace(fallback) ? "Sin agente" : fallback.Trim());
    }

    private ClientMatch? FindClient(string clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return null;

        var snapshot = _snapshots.Current;
        var contacts = snapshot.ContactsByClientId.TryGetValue(clientId, out var matchedContacts)
            ? matchedContacts
            : [];
        var portfolio = snapshot.PortfolioByClientId.TryGetValue(clientId, out var portfolioRecord)
            ? portfolioRecord
            : null;
        if (contacts.Count == 0 && portfolio is null) return null;

        var name = contacts
            .Select(contact => contact.ClientName)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?.Trim() ?? portfolio?.ClientName?.Trim();
        var accountType = !string.IsNullOrWhiteSpace(portfolio?.Product)
            ? portfolio.Product.Trim()
            : contacts
                .Select(contact => contact.Product)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
                ?.Trim();

        var sourcesByPhone = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void AddPhone(string? phone, string source)
        {
            var normalized = TextNormalization.Phone(phone);
            if (normalized.Length != 10) return;
            if (!sourcesByPhone.TryGetValue(normalized, out var sources))
            {
                sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                sourcesByPhone[normalized] = sources;
            }
            sources.Add(source);
        }

        foreach (var phone in portfolio?.Phones ?? []) AddPhone(phone, "Cartera");
        foreach (var contact in contacts)
        {
            var source = string.IsNullOrWhiteSpace(contact.ReferenceName)
                ? "Cartera"
                : "Referencia";
            AddPhone(contact.Phone, source);
        }

        var contactNumbers = sourcesByPhone
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new PromiseContactNumber(
                pair.Key,
                string.Join(" · ", pair.Value.OrderBy(source => source, StringComparer.OrdinalIgnoreCase))))
            .ToArray();

        return new ClientMatch(
            string.IsNullOrWhiteSpace(name) ? "Nombre no disponible en cartera vigente" : name,
            contactNumbers,
            accountType);
    }

    private static string NormalizeClientId(string? value) => (value ?? string.Empty).Trim();

    private static void AddEditParameters(
        NpgsqlCommand command,
        int idPromise,
        string clientId,
        AgentUser assignee,
        string phone,
        PromiseEditRequest request,
        string promiseType,
        DateTimeOffset createdAt,
        string modifiedBy,
        DateTimeOffset modifiedAt)
    {
        command.Parameters.AddWithValue("idPromise", idPromise);
        command.Parameters.AddWithValue("clientId", clientId);
        command.Parameters.AddWithValue("agentName", assignee.DisplayName);
        command.Parameters.AddWithValue("agentId", assignee.Id);
        command.Parameters.AddWithValue("clientNumber", phone);
        command.Parameters.AddWithValue("promiseDate", request.PromiseDate);
        command.Parameters.Add(new NpgsqlParameter("initialAmount", NpgsqlDbType.Numeric) { Value = request.InitialAmount ?? (object)DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("weeklyAmount", NpgsqlDbType.Numeric) { Value = request.WeeklyAmount ?? (object)DBNull.Value });
        command.Parameters.AddWithValue("promiseType", promiseType);
        command.Parameters.AddWithValue("numberOfWeeks", checked((short)request.NumberOfWeeks));
        command.Parameters.AddWithValue("createdAt", createdAt);
        command.Parameters.AddWithValue("modifiedBy", modifiedBy);
        command.Parameters.AddWithValue("modifiedAt", modifiedAt);
    }

    private static string NormalizeRequired(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    private static InvalidOperationException OtherAgentActivePromiseException(PromiseActiveLock activePromise) =>
        new($"Otro agente tiene la promesa {activePromise.PromiseId} para el {activePromise.PromiseDate:dd/MM/yyyy}. No puedes registrar otra para este cliente.");

    /// <summary>
    /// Una alta, modificación o baja cambia las candidatas del cruce aunque
    /// los pagos no hayan cambiado. La petición no ejecuta el corte completo:
    /// una carga operativa o la conciliación nocturna lo actualizarán.
    /// </summary>
    private void QueueRecalculationAfterPromiseChange(string action, int idPromise)
    {
        _recalculationScheduler.Request(action, idPromise);
    }

    private void NotifyChanged()
    {
        var handlers = Changed;
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try { handler(); }
            catch { /* Una vista cerrada no debe impedir el registro. */ }
        }
    }

    private sealed record ClientMatch(
        string Name,
        IReadOnlyList<PromiseContactNumber> ContactNumbers,
        string? AccountType);
}
