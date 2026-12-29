using Ascendra.Agents.Web.Domain;
using Ascendra.Agents.Web.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Ascendra.Agents.Web.Services;

/// <summary>
/// Lecturas agregadas para Gerencia y Supervisión. Las gráficas consultan los
/// eventos reales de PostgreSQL y nunca exponen gestiones individuales fuera
/// de las pantallas autorizadas.
/// </summary>
public sealed class MonitoringService(
    PostgresDatabase database,
    ExcelSnapshotStore snapshots,
    CallDispositionService dispositions,
    PromiseRegistrationService promiseRegistrations,
    ILogger<MonitoringService> logger) : IHostedService
{
    private static readonly TimeSpan SnapshotCacheLifetime = TimeSpan.FromSeconds(30);
    private const int MaxCachedSnapshots = 24;
    private readonly SemaphoreSlim _snapshotGate = new(1, 1);
    private readonly object _cacheGate = new();
    private readonly Dictionary<MonitoringFilters, CachedSnapshot> _snapshotsByFilter = [];
    private MonitoringCatalog? _catalog;

    public async Task<MonitoringSnapshot> GetSnapshotAsync(
        MonitoringFilters filters,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var normalizedFilters = NormalizeFilters(filters);
        if (!forceRefresh && TryGetCachedSnapshot(normalizedFilters, out var cached)) return cached;

        // Evita que el primer dibujo y los refrescos simultáneos repitan la
        // misma lectura agregada. Las respuestas ya en memoria no toman este
        // candado y continúan siendo inmediatas.
        await _snapshotGate.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && TryGetCachedSnapshot(normalizedFilters, out cached)) return cached;

            var snapshot = await ReadSnapshotAsync(normalizedFilters, cancellationToken);
            CacheSnapshot(normalizedFilters, snapshot);
            return snapshot;
        }
        finally
        {
            _snapshotGate.Release();
        }
    }

    /// <summary>
    /// Conserva los indicadores en memoria sólo mientras siguen vigentes. Las
    /// altas, modificaciones y cortes nuevos invalidan este estado enseguida.
    /// </summary>
    public void Invalidate()
    {
        lock (_cacheGate)
        {
            _catalog = null;
            _snapshotsByFilter.Clear();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        dispositions.Changed += Invalidate;
        promiseRegistrations.Changed += Invalidate;
        snapshots.Changed += Invalidate;

        // La precarga no bloquea que Ascendra esté disponible. En una visita
        // normal el corte semanal ya está preparado antes de abrir Monitoreo.
        _ = WarmDefaultSnapshotAsync();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        dispositions.Changed -= Invalidate;
        promiseRegistrations.Changed -= Invalidate;
        snapshots.Changed -= Invalidate;
        return Task.CompletedTask;
    }

    private async Task WarmDefaultSnapshotAsync()
    {
        try
        {
            var today = OperationalClock.Date(DateTimeOffset.UtcNow);
            await GetSnapshotAsync(new MonitoringFilters(
                today, today, null, null, null, null, null));
        }
        catch (Exception exception)
        {
            // Es una optimización: nunca debe impedir iniciar la aplicación ni
            // impedir que la pantalla haga su lectura normal posteriormente.
            logger.LogDebug(exception, "No se pudo precargar el monitoreo operativo.");
        }
    }

    private async Task<MonitoringSnapshot> ReadSnapshotAsync(
        MonitoringFilters filters,
        CancellationToken cancellationToken)
    {
        MonitoringCatalog catalog;
        await using (var catalogConnection = await database.OpenConnectionAsync(cancellationToken))
        {
            catalog = await ReadCatalogAsync(catalogConnection, cancellationToken);
        }

        var agentCatalog = new MonitoringAgentCatalog(snapshots.Current, catalog.RawAgents);
        // Las tres lecturas son independientes. Cada una usa su propia
        // conexión para ejecutarse en paralelo y reducir el tiempo de espera
        // inicial de la pantalla sin mezclar comandos en la misma conexión.
        var dispositionsTask = ReadWithConnectionAsync(
            (connection, token) => ReadDispositionCountsAsync(connection, filters, token), cancellationToken);
        var promisesTask = ReadWithConnectionAsync(
            (connection, token) => ReadPromiseCountsAsync(connection, filters, token), cancellationToken);
        var assignmentTask = ReadWithConnectionAsync(
            (connection, token) => ReadAssignmentProgressAsync(connection, filters, token), cancellationToken);
        await Task.WhenAll(dispositionsTask, promisesTask, assignmentTask);

        var dispositionsByAgent = agentCatalog.Aggregate(
            await dispositionsTask, filters.AgentKey);
        var promisesByAgent = agentCatalog.Aggregate(
            await promisesTask, filters.AgentKey);
        var assignmentProgress = agentCatalog.AggregateAssignmentProgress(
            await assignmentTask, filters.AgentKey);
        return new MonitoringSnapshot(
            agentCatalog.ListAgents(),
            catalog.PromiseTypes,
            catalog.PromiseStatuses,
            catalog.DispositionCategories,
            catalog.DispositionChannels,
            dispositionsByAgent,
            promisesByAgent,
            assignmentProgress);
    }

    private async Task<IReadOnlyList<T>> ReadWithConnectionAsync<T>(
        Func<NpgsqlConnection, CancellationToken, Task<IReadOnlyList<T>>> reader,
        CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        return await reader(connection, cancellationToken);
    }

    private async Task<MonitoringCatalog> ReadCatalogAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        lock (_cacheGate)
        {
            if (_catalog is not null) return _catalog;
        }

        // Estas listas no dependen del rango de fechas. Sólo se vuelven a
        // consultar después de un cambio real y no en cada entrada a la vista.
        var rawAgents = await ReadAgentIdentitiesAsync(connection, """
            SELECT agent_id, agent_name
            FROM (
                SELECT COALESCE(NULLIF(BTRIM(agent_id), ''), '') AS agent_id,
                       COALESCE(NULLIF(BTRIM(agent_name), ''), 'Sin agente') AS agent_name
                FROM call_dispositions
                UNION
                SELECT COALESCE(NULLIF(BTRIM(usu_alta), ''), '') AS agent_id,
                       COALESCE(NULLIF(BTRIM(agente), ''), 'Sin agente') AS agent_name
                FROM promesas
            ) AS agents;
            """, cancellationToken);
        var promiseTypes = await ReadStringsAsync(connection, """
            SELECT DISTINCT NULLIF(BTRIM(tipo_promesa), '')
            FROM promesas
            WHERE NULLIF(BTRIM(tipo_promesa), '') IS NOT NULL
            ORDER BY 1;
            """, cancellationToken);
        var promiseStatuses = await ReadStringsAsync(connection, """
            SELECT DISTINCT NULLIF(BTRIM(estatus), '')
            FROM promesas
            WHERE NULLIF(BTRIM(estatus), '') IS NOT NULL
            ORDER BY 1;
            """, cancellationToken);
        var categories = await ReadStringsAsync(connection, """
            SELECT DISTINCT NULLIF(BTRIM(category), '')
            FROM call_dispositions
            WHERE NULLIF(BTRIM(category), '') IS NOT NULL
            ORDER BY 1;
            """, cancellationToken);
        var channels = await ReadStringsAsync(connection, """
            SELECT DISTINCT NULLIF(BTRIM(channel), '')
            FROM call_dispositions
            WHERE NULLIF(BTRIM(channel), '') IS NOT NULL
            ORDER BY 1;
            """, cancellationToken);
        var catalog = new MonitoringCatalog(rawAgents, promiseTypes, promiseStatuses, categories, channels);
        lock (_cacheGate)
        {
            return _catalog ??= catalog;
        }
    }

    public ChartModel AgentCountChart(
        IReadOnlyList<MonitoringAgentCount> counts,
        string title,
        string traceName,
        string color)
    {
        // La gráfica es operativa: excluir agentes con menor volumen haría
        // parecer que sus gestiones no se registraron. Mostramos a todas las
        // personas que tienen actividad en el periodo seleccionado.
        var visible = counts.Reverse().ToArray();
        var values = visible.Select(item => item.Count).ToArray();
        return new ChartModel(
            [new
            {
                type = "bar",
                orientation = "h",
                name = traceName,
                x = values,
                y = visible.Select(item => item.Label).ToArray(),
                text = values,
                textposition = "outside",
                cliponaxis = false,
                marker = new
                {
                    // Arreglo intencional: charts.js aplica la paleta de la
                    // apariencia elegida, incluido el acabado Kintsugi.
                    color = values.Select(_ => color).ToArray(),
                    // No borde blanco al entrar en la barra: Plotly realza el
                    // elemento bajo el puntero y ese borde se percibía como
                    // una barra adicional en los temas claros.
                    line = new { color = "rgba(255,255,255,0)", width = 0 },
                    cornerradius = 6,
                },
                hovertemplate = "<b>%{y}</b><br>%{x} registros<extra></extra>",
            }],
            new
            {
                title = new { text = title, x = .01, font = new { size = 17 } },
                height = Math.Max(330, visible.Length * 34 + 130),
                margin = new { l = 175, r = 46, t = 64, b = 48 },
                paper_bgcolor = "rgba(0,0,0,0)",
                plot_bgcolor = "rgba(0,0,0,0)",
                showlegend = false,
                font = new { family = "-apple-system, BlinkMacSystemFont, 'SF Pro Text', sans-serif" },
                xaxis = new { title = "Registros", rangemode = "tozero", fixedrange = true },
                yaxis = new { fixedrange = true, automargin = true },
            },
            new { responsive = true, displayModeBar = false });
    }

    public ChartModel AssignmentManagementChart(IReadOnlyList<MonitoringAssignmentProgress> progress)
    {
        var visible = progress
            .OrderByDescending(item => item.AssignedCount)
            .ThenBy(item => item.AgentName, StringComparer.OrdinalIgnoreCase)
            .Reverse()
            .ToArray();
        var labels = visible.Select(item => item.Label).ToArray();
        return new ChartModel(
            [
                new
                {
                    type = "bar",
                    orientation = "h",
                    name = "Gestionadas",
                    x = visible.Select(item => item.ManagedCount).ToArray(),
                    y = labels,
                    marker = new { color = "#1f9b72", line = new { width = 0 } },
                    hovertemplate = "<b>%{y}</b><br>Gestionadas: %{x}<extra></extra>",
                },
                new
                {
                    type = "bar",
                    orientation = "h",
                    name = "Sin gestión",
                    x = visible.Select(item => item.PendingCount).ToArray(),
                    y = labels,
                    marker = new { color = "#b8c4d1", line = new { width = 0 } },
                    hovertemplate = "<b>%{y}</b><br>Sin gestión: %{x}<extra></extra>",
                },
            ],
            new
            {
                title = new { text = "Cobertura de cuentas asignadas", x = .01, font = new { size = 17 } },
                height = Math.Max(330, visible.Length * 38 + 130),
                margin = new { l = 175, r = 30, t = 64, b = 48 },
                barmode = "stack",
                paper_bgcolor = "rgba(0,0,0,0)",
                plot_bgcolor = "rgba(0,0,0,0)",
                showlegend = true,
                legend = new { orientation = "h", x = 0, y = 1.12 },
                font = new { family = "-apple-system, BlinkMacSystemFont, 'SF Pro Text', sans-serif" },
                xaxis = new { title = "Cuentas", rangemode = "tozero", fixedrange = true },
                yaxis = new { fixedrange = true, automargin = true },
            },
            new { responsive = true, displayModeBar = false });
    }

    private static async Task<IReadOnlyList<string>> ReadStringsAsync(
        NpgsqlConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        var values = new List<string>();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!reader.IsDBNull(0)) values.Add(reader.GetString(0));
        }
        return values;
    }

    private static async Task<IReadOnlyList<RawAgentIdentity>> ReadAgentIdentitiesAsync(
        NpgsqlConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        var identities = new List<RawAgentIdentity>();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            identities.Add(new RawAgentIdentity(
                reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                reader.IsDBNull(1) ? "Sin agente" : reader.GetString(1)));
        }
        return identities;
    }

    private static async Task<IReadOnlyList<RawAgentCount>> ReadDispositionCountsAsync(
        NpgsqlConnection connection,
        MonitoringFilters filters,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT COALESCE(NULLIF(BTRIM(disposition.agent_id), ''), ''),
                   COALESCE(NULLIF(BTRIM(disposition.agent_name), ''), 'Sin agente'),
                   COUNT(*)
            FROM call_dispositions disposition
            INNER JOIN crm_assignment_accounts assignment
                ON assignment.cliente_unico = disposition.client_id
               AND assignment.agente_id = BTRIM(disposition.agent_id)
               AND assignment.activo IS TRUE
            WHERE (@start_instant IS NULL OR disposition.recorded_at >= @start_instant)
              AND (@end_exclusive IS NULL OR disposition.recorded_at < @end_exclusive)
              AND (@category IS NULL OR LOWER(disposition.category) = LOWER(@category))
              AND (@channel IS NULL OR LOWER(disposition.channel) = LOWER(@channel))
            GROUP BY 1, 2
            ORDER BY COUNT(*) DESC, 2;
            """, connection);
        AddDateParameters(command, filters);
        AddOptionalText(command, "category", filters.DispositionCategory);
        AddOptionalText(command, "channel", filters.DispositionChannel);
        return await ReadRawCountsAsync(command, cancellationToken);
    }

    private static async Task<IReadOnlyList<RawAgentCount>> ReadPromiseCountsAsync(
        NpgsqlConnection connection,
        MonitoringFilters filters,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT COALESCE(NULLIF(BTRIM(usu_alta), ''), ''),
                   COALESCE(NULLIF(BTRIM(agente), ''), 'Sin agente'),
                   COUNT(*)
            FROM promesas
            WHERE (@start_instant IS NULL OR fecha_creacion >= @start_instant)
              AND (@end_exclusive IS NULL OR fecha_creacion < @end_exclusive)
              AND (@promise_type IS NULL OR LOWER(tipo_promesa) = LOWER(@promise_type))
              AND (@promise_status IS NULL OR LOWER(estatus) = LOWER(@promise_status))
            GROUP BY 1, 2
            ORDER BY COUNT(*) DESC, 2;
            """, connection);
        AddDateParameters(command, filters);
        AddOptionalText(command, "promise_type", filters.PromiseType);
        AddOptionalText(command, "promise_status", filters.PromiseStatus);
        return await ReadRawCountsAsync(command, cancellationToken);
    }

    private static async Task<IReadOnlyList<RawAssignmentProgress>> ReadAssignmentProgressAsync(
        NpgsqlConnection connection,
        MonitoringFilters filters,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            WITH managed_accounts AS (
                SELECT DISTINCT BTRIM(disposition.agent_id) AS agent_id,
                                disposition.client_id
                FROM call_dispositions disposition
                WHERE (@start_instant IS NULL OR disposition.recorded_at >= @start_instant)
                  AND (@end_exclusive IS NULL OR disposition.recorded_at < @end_exclusive)
                  AND (@category IS NULL OR LOWER(disposition.category) = LOWER(@category))
                  AND (@channel IS NULL OR LOWER(disposition.channel) = LOWER(@channel))
            )
            SELECT directory.id,
                   COUNT(account.cliente_unico),
                   COUNT(account.cliente_unico) FILTER (WHERE managed.client_id IS NOT NULL)
            FROM crm_agent_directory directory
            LEFT JOIN crm_assignment_accounts account
                ON account.agente_id = directory.id AND account.activo IS TRUE
            LEFT JOIN managed_accounts managed
                ON managed.agent_id = account.agente_id
               AND managed.client_id = account.cliente_unico
            WHERE directory.is_active IS TRUE AND directory.role = 'Agente'
            GROUP BY directory.id
            ORDER BY COUNT(account.cliente_unico) DESC, directory.id;
            """, connection);
        AddDateParameters(command, filters);
        AddOptionalText(command, "category", filters.DispositionCategory);
        AddOptionalText(command, "channel", filters.DispositionChannel);

        var progress = new List<RawAssignmentProgress>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            progress.Add(new RawAssignmentProgress(
                reader.GetString(0),
                checked((int)reader.GetInt64(1)),
                checked((int)reader.GetInt64(2))));
        }
        return progress;
    }

    private static async Task<IReadOnlyList<RawAgentCount>> ReadRawCountsAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        var counts = new List<RawAgentCount>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts.Add(new RawAgentCount(
                reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                reader.IsDBNull(1) ? "Sin agente" : reader.GetString(1),
                checked((int)reader.GetInt64(2))));
        }
        return counts;
    }

    private static void AddDateParameters(NpgsqlCommand command, MonitoringFilters filters)
    {
        // Los eventos se almacenan en UTC, pero el rango seleccionado se
        // interpreta como días completos de Ciudad de México. Además de
        // eliminar el salto de fecha nocturno, el rango sobre timestamptz
        // permite usar los índices de las dos tablas.
        command.Parameters.Add(new NpgsqlParameter("start_instant", NpgsqlDbType.TimestampTz)
        {
            Value = filters.StartDate is null
                ? DBNull.Value
                : MexicoCityMidnight(filters.StartDate.Value),
        });
        command.Parameters.Add(new NpgsqlParameter("end_exclusive", NpgsqlDbType.TimestampTz)
        {
            Value = filters.EndDate is null
                ? DBNull.Value
                : MexicoCityMidnight(filters.EndDate.Value.AddDays(1)),
        });
    }

    private static DateTimeOffset MexicoCityMidnight(DateOnly date) =>
        OperationalClock.FromMexicoCityLocal(date.ToDateTime(TimeOnly.MinValue)).ToUniversalTime();

    private static void AddOptionalText(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text)
        {
            Value = string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim(),
        });

    private bool TryGetCachedSnapshot(MonitoringFilters filters, out MonitoringSnapshot snapshot)
    {
        lock (_cacheGate)
        {
            if (_snapshotsByFilter.TryGetValue(filters, out var cached)
                && DateTimeOffset.UtcNow - cached.CachedAt <= SnapshotCacheLifetime)
            {
                snapshot = cached.Snapshot;
                return true;
            }
        }

        snapshot = default!;
        return false;
    }

    private void CacheSnapshot(MonitoringFilters filters, MonitoringSnapshot snapshot)
    {
        lock (_cacheGate)
        {
            if (_snapshotsByFilter.Count >= MaxCachedSnapshots)
            {
                foreach (var key in _snapshotsByFilter
                             .OrderBy(pair => pair.Value.CachedAt)
                             .Take(_snapshotsByFilter.Count - MaxCachedSnapshots + 1)
                             .Select(pair => pair.Key)
                             .ToArray())
                {
                    _snapshotsByFilter.Remove(key);
                }
            }

            _snapshotsByFilter[filters] = new CachedSnapshot(snapshot, DateTimeOffset.UtcNow);
        }
    }

    private static MonitoringFilters NormalizeFilters(MonitoringFilters filters) => new(
        filters.StartDate,
        filters.EndDate,
        NormalizeFilterText(filters.AgentKey),
        NormalizeFilterText(filters.PromiseType),
        NormalizeFilterText(filters.PromiseStatus),
        NormalizeFilterText(filters.DispositionCategory),
        NormalizeFilterText(filters.DispositionChannel));

    private static string? NormalizeFilterText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed record CachedSnapshot(MonitoringSnapshot Snapshot, DateTimeOffset CachedAt);
    private sealed record MonitoringCatalog(
        IReadOnlyList<RawAgentIdentity> RawAgents,
        IReadOnlyList<string> PromiseTypes,
        IReadOnlyList<string> PromiseStatuses,
        IReadOnlyList<string> DispositionCategories,
        IReadOnlyList<string> DispositionChannels);

    private sealed record RawAgentIdentity(string AgentId, string AgentName);
    private sealed record RawAgentCount(string AgentId, string AgentName, int Count);
    private sealed record RawAssignmentProgress(string AgentId, int AssignedCount, int ManagedCount);

    /// <summary>
    /// Convierte los nombres históricos en una identidad estable. El ID es la
    /// llave primaria de la persona; los nombres sólo son la etiqueta humana.
    /// Esto evita que cambios de mayúsculas, acentos o un segundo apellido
    /// creen agentes distintos en los indicadores.
    /// </summary>
    private sealed class MonitoringAgentCatalog
    {
        private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _namesById;
        private readonly IReadOnlyDictionary<string, string> _canonicalNamesById;
        private readonly IReadOnlyList<RawAgentIdentity> _knownAliases;

        public MonitoringAgentCatalog(AgentDataSnapshot snapshot, IReadOnlyList<RawAgentIdentity> rawAgents)
        {
            var known = new List<RawAgentIdentity>(rawAgents);
            known.AddRange(snapshot.Users.Select(user => new RawAgentIdentity(user.Id, user.DisplayName)));
            known.AddRange(snapshot.AgentDirectory.SelectMany(agent => agent.Aliases
                .Select(alias => new RawAgentIdentity(agent.Id, alias))));
            _knownAliases = known
                .Where(alias => HasAgentId(alias.AgentId) && HasAgentName(alias.AgentName))
                .ToArray();
            _canonicalNamesById = snapshot.AgentDirectory
                .Where(agent => HasAgentId(agent.Id) && HasAgentName(agent.DisplayName))
                .GroupBy(agent => NormalizeAgentId(agent.Id), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => group.First().DisplayName.Trim(),
                    StringComparer.OrdinalIgnoreCase);
            _namesById = _knownAliases
                .GroupBy(alias => NormalizeAgentId(alias.AgentId), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlyList<string>)group.Select(alias => alias.AgentName).ToArray(),
                    StringComparer.OrdinalIgnoreCase);
        }

        public IReadOnlyList<MonitoringAgent> ListAgents() => _knownAliases
            .Select(Resolve)
            .GroupBy(identity => identity.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new MonitoringAgent(
                group.Key,
                DisplayAgentId(group.Key),
                DisplayName(group.Key, group.Select(identity => identity.SourceName))))
            .OrderBy(agent => agent.AgentName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        public IReadOnlyList<MonitoringAgentCount> Aggregate(
            IReadOnlyList<RawAgentCount> rawCounts,
            string? selectedAgentKey) => rawCounts
            .Select(row => new { Identity = Resolve(new RawAgentIdentity(row.AgentId, row.AgentName)), row.Count })
            .Where(row => string.IsNullOrWhiteSpace(selectedAgentKey)
                || row.Identity.Key.Equals(selectedAgentKey.Trim(), StringComparison.OrdinalIgnoreCase))
            .GroupBy(row => row.Identity.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new MonitoringAgentCount(
                group.Key,
                DisplayAgentId(group.Key),
                DisplayName(group.Key, group.Select(row => row.Identity.SourceName)),
                group.Sum(row => row.Count)))
            .OrderByDescending(item => item.Count)
            .ThenBy(item => item.AgentName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        public IReadOnlyList<MonitoringAssignmentProgress> AggregateAssignmentProgress(
            IReadOnlyList<RawAssignmentProgress> rows,
            string? selectedAgentKey) => rows
            .Select(row => new { Identity = Resolve(new RawAgentIdentity(row.AgentId, string.Empty)), row.AssignedCount, row.ManagedCount })
            .Where(row => string.IsNullOrWhiteSpace(selectedAgentKey)
                || row.Identity.Key.Equals(selectedAgentKey.Trim(), StringComparison.OrdinalIgnoreCase))
            .GroupBy(row => row.Identity.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new MonitoringAssignmentProgress(
                group.Key,
                DisplayAgentId(group.Key),
                DisplayName(group.Key, []),
                group.Sum(row => row.AssignedCount),
                group.Sum(row => row.ManagedCount)))
            .OrderByDescending(item => item.AssignedCount)
            .ThenBy(item => item.AgentName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        private AgentIdentity Resolve(RawAgentIdentity raw)
        {
            var agentId = NormalizeAgentId(raw.AgentId);
            if (HasAgentId(agentId)) return new AgentIdentity($"id:{agentId}", raw.AgentName);

            var possibleIds = _knownAliases
                .Where(alias => NamesReferToSamePerson(raw.AgentName, alias.AgentName))
                .Select(alias => NormalizeAgentId(alias.AgentId))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (possibleIds.Length == 1) return new AgentIdentity($"id:{possibleIds[0]}", raw.AgentName);

            var normalizedName = TextNormalization.Normalize(raw.AgentName);
            return new AgentIdentity(
                normalizedName.Length == 0 || normalizedName == "sin agente"
                    ? "name:sin-agente"
                    : $"name:{normalizedName}",
                raw.AgentName);
        }

        private string DisplayName(string key, IEnumerable<string> sourceNames)
        {
            if (key.StartsWith("id:", StringComparison.OrdinalIgnoreCase)
                && _canonicalNamesById.TryGetValue(key[3..], out var canonicalName))
            {
                return canonicalName;
            }

            var candidates = sourceNames
                .Concat(key.StartsWith("id:", StringComparison.OrdinalIgnoreCase)
                    && _namesById.TryGetValue(key[3..], out var aliases)
                        ? aliases
                        : [])
                .Where(HasAgentName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(NameTokenCount)
                .ThenByDescending(name => name.Trim().Length)
                .ThenBy(IsAllUppercase)
                .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return candidates.FirstOrDefault()?.Trim() ?? "Sin agente";
        }

        private static bool NamesReferToSamePerson(string left, string right)
        {
            var leftTokens = TextNormalization.Normalize(left)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var rightTokens = TextNormalization.Normalize(right)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (leftTokens.Length < 2 || rightTokens.Length < 2) return false;
            return leftTokens.All(token => rightTokens.Contains(token, StringComparer.Ordinal))
                || rightTokens.All(token => leftTokens.Contains(token, StringComparer.Ordinal));
        }

        private static string NormalizeAgentId(string? value) => TextNormalization.AgentId(value);
        private static bool HasAgentId(string? value)
        {
            var normalized = NormalizeAgentId(value);
            return normalized.Length > 0
                && !TextNormalization.Normalize(normalized).Equals("sin id", StringComparison.Ordinal);
        }
        private static string DisplayAgentId(string key) => key.StartsWith("id:", StringComparison.OrdinalIgnoreCase)
            ? key[3..]
            : "Sin ID";
        private static bool HasAgentName(string? value) => !string.IsNullOrWhiteSpace(value)
            && !TextNormalization.Normalize(value).Equals("sin agente", StringComparison.Ordinal);
        private static int NameTokenCount(string value) => TextNormalization.Normalize(value)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        private static bool IsAllUppercase(string value) => value.Any(char.IsLetter)
            && value.Where(char.IsLetter).All(char.IsUpper);

        private sealed record AgentIdentity(string Key, string SourceName);
    }
}
