using Ascendra.Agents.Application;
using Ascendra.Agents.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Ascendra.Agents.Infrastructure;

/// <summary>
/// Reparte, ancla y audita la cartera manual bajo un mismo candado PostgreSQL.
/// El algoritmo vive en <see cref="AssignmentRules"/>; aquí sólo se coordina
/// su lectura/escritura transaccional.
/// </summary>
public sealed class PostgresAssignmentRepository(PostgresDatabase database) : IAssignmentRepository
{
    public async Task<AssignmentOperationResult> PublishAsync(AssignmentUploadRequest request,
        IReadOnlyCollection<string> activeAgentIds, string actorId, DateOnly today,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, cancellationToken);
        var kind = request.Kind == AssignmentLoadKind.Drip ? "Goteo" : "Cartera de asignación";
        if (await HasLoadAsync(connection, transaction, kind, request.Fingerprint, cancellationToken))
        {
            var prior = await SummaryAsync(connection, transaction, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return prior with { ReusedUpload = true };
        }

        var loadId = await CreateLoadAsync(connection, transaction, kind, request.FileName, request.Fingerprint,
            actorId, request.Rows.Count, cancellationToken);
        await CopyUploadAsync(connection, transaction, request.Rows, cancellationToken);
        var existing = await ActiveAccountsAsync(connection, transaction, cancellationToken);
        var anchors = await CurrentAnchorsAsync(connection, transaction, today, activeAgentIds, cancellationToken);
        var incomingClientIds = request.Rows.Select(row => row.ClientId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retainedInputs = request.Kind == AssignmentLoadKind.Drip
            ? existing.Values.Where(item => !incomingClientIds.Contains(item.Row.ClientId))
                .Select(item => new AssignmentDistributionInput(item.Row, item.AgentId)).ToArray()
            : [];
        var inputs = retainedInputs.Concat(request.Rows.Select(row =>
        {
            existing.TryGetValue(row.ClientId, out var prior);
            anchors.TryGetValue(row.ClientId, out var anchor);
            return new AssignmentDistributionInput(row,
                request.Kind == AssignmentLoadKind.Drip ? prior?.AgentId : null, anchor);
        })).ToArray();
        var decisions = AssignmentRules.Distribute(inputs, activeAgentIds)
            .ToDictionary(item => item.ClientId, StringComparer.OrdinalIgnoreCase);
        var plan = request.Rows.Select(row =>
        {
            existing.TryGetValue(row.ClientId, out var prior);
            if (decisions.TryGetValue(row.ClientId, out var decision))
                return new Planned(row, decision.AgentId, decision.IsPromiseAnchored, decision.AnchorPromiseId,
                    request.Kind == AssignmentLoadKind.Drip,
                    request.Kind == AssignmentLoadKind.Drip ? DateTimeOffset.UtcNow : null);
            return new Planned(row, prior?.AgentId, prior?.IsPromiseAnchored ?? false, prior?.AnchorPromiseId,
                request.Kind == AssignmentLoadKind.Drip,
                request.Kind == AssignmentLoadKind.Drip ? DateTimeOffset.UtcNow : null);
        }).ToArray();
        await CopyPlanAsync(connection, transaction, plan, cancellationToken);
        var removed = request.Kind == AssignmentLoadKind.PortfolioReplacement
            ? await RetireMissingAsync(connection, transaction, loadId, actorId, cancellationToken) : 0;
        await SavePlanAsync(connection, transaction, loadId, actorId,
            request.Kind == AssignmentLoadKind.Drip ? "Goteo distribuido" : "Cartera distribuida", cancellationToken);
        var result = await SummaryAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result with { RemovedAccounts = removed };
    }

    public async Task<AssignmentOperationResult> RecalculateAsync(IReadOnlyCollection<string> activeAgentIds,
        string actorId, DateOnly today, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, cancellationToken);
        var existing = await ActiveAccountsAsync(connection, transaction, cancellationToken);
        if (existing.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return new AssignmentOperationResult(0, 0, 0, 0);
        }
        var loadId = await CreateLoadAsync(connection, transaction, "Recálculo", null, null, actorId, existing.Count, cancellationToken);
        var anchors = await CurrentAnchorsAsync(connection, transaction, today, activeAgentIds, cancellationToken);
        var rows = existing.Values.Select(item => item.Row).ToArray();
        var decisions = AssignmentRules.Recalculate(rows.Select(row =>
        {
            anchors.TryGetValue(row.ClientId, out var anchor);
            var existingAccount = existing[row.ClientId];
            return new AssignmentDistributionInput(row, existingAccount.AgentId, anchor);
        }).ToArray(), activeAgentIds).ToDictionary(item => item.ClientId, StringComparer.OrdinalIgnoreCase);
        await CopyPlanAsync(connection, transaction, rows.Select(row =>
        {
            var decision = decisions[row.ClientId];
            return new Planned(row, decision.AgentId, decision.IsPromiseAnchored, decision.AnchorPromiseId,
                existing[row.ClientId].IsDrip, existing[row.ClientId].DripUploadedAt);
        }).ToArray(), cancellationToken);
        await SavePlanAsync(connection, transaction, loadId, actorId, "Asignación recalculada", cancellationToken);
        var result = await SummaryAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<AssignmentOperationResult> MixAsync(IReadOnlyCollection<string> activeAgentIds,
        string actorId, DateOnly today, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, cancellationToken);
        var existing = await ActiveAccountsAsync(connection, transaction, cancellationToken);
        if (existing.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return new AssignmentOperationResult(0, 0, 0, 0);
        }

        var loadId = await CreateLoadAsync(connection, transaction, "Mezcla de asignación", null, null,
            actorId, existing.Count, cancellationToken);
        var anchors = await CurrentAnchorsAsync(connection, transaction, today, activeAgentIds, cancellationToken);
        var rows = existing.Values.Select(item => item.Row).ToArray();
        var decisions = AssignmentRules.Mix(rows.Select(row =>
        {
            anchors.TryGetValue(row.ClientId, out var anchor);
            return new AssignmentDistributionInput(row, Anchor: anchor);
        }).ToArray(), activeAgentIds).ToDictionary(item => item.ClientId, StringComparer.OrdinalIgnoreCase);

        await CopyPlanAsync(connection, transaction, rows.Select(row =>
        {
            var decision = decisions[row.ClientId];
            var stored = existing[row.ClientId];
            return new Planned(row, decision.AgentId, decision.IsPromiseAnchored, decision.AnchorPromiseId,
                stored.IsDrip, stored.DripUploadedAt);
        }).ToArray(), cancellationToken);
        await SavePlanAsync(connection, transaction, loadId, actorId, "Asignación mezclada", cancellationToken);
        var result = await SummaryAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<AssignmentOperationResult> AnchorPromiseAsync(string clientId, string agentId, int promiseId,
        DateOnly today, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, cancellationToken);
        var loadId = await CreateLoadAsync(connection, transaction, "Anclaje de promesa", null, null, agentId, 1, cancellationToken);
        await using var command = new NpgsqlCommand("""
            WITH prior AS MATERIALIZED (
                SELECT * FROM crm_assignment_accounts
                WHERE cliente_unico=@clientId AND activo IS TRUE FOR UPDATE
            ), updated AS (
                UPDATE crm_assignment_accounts account
                SET agente_id=@agentId, anclada_por_promesa=true, id_promesa_ancla=@promiseId,
                    anclada_en=now(), updated_at=now(), updated_by=@agentId
                FROM prior WHERE account.cliente_unico=prior.cliente_unico
                  AND (account.agente_id IS DISTINCT FROM @agentId
                       OR account.anclada_por_promesa IS DISTINCT FROM true
                       OR account.id_promesa_ancla IS DISTINCT FROM @promiseId)
                RETURNING account.*, to_jsonb(prior) AS previous_data
            )
            INSERT INTO crm_assignment_history (load_id, cliente_unico, action, recorded_by, previous_data, new_data)
            SELECT @loadId, cliente_unico, 'Anclaje por promesa', @agentId, previous_data, to_jsonb(updated)
            FROM updated;
            """, connection, transaction);
        command.Parameters.AddWithValue("clientId", clientId);
        command.Parameters.AddWithValue("agentId", agentId);
        command.Parameters.AddWithValue("promiseId", promiseId);
        command.Parameters.AddWithValue("loadId", loadId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        var result = await SummaryAsync(connection, transaction, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<int> ReconcileWithActivePortfolioAsync(string actorId, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockAsync(connection, transaction, cancellationToken);
        await using (var present = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM crm_clientes_operativos WHERE activo IS TRUE);", connection, transaction))
        {
            if (await present.ExecuteScalarAsync(cancellationToken) is not true)
            {
                await transaction.CommitAsync(cancellationToken);
                return 0;
            }
        }
        var loadId = await CreateLoadAsync(connection, transaction, "Conciliación cartera", null, null, actorId, 0, cancellationToken);
        await using var command = new NpgsqlCommand("""
            WITH prior AS MATERIALIZED (
                SELECT * FROM crm_assignment_accounts account
                WHERE account.activo IS TRUE
                  AND NOT EXISTS (SELECT 1 FROM crm_clientes_operativos client
                      WHERE upper(btrim(client.cliente_unico))=upper(btrim(account.cliente_unico)) AND client.activo IS TRUE)
                FOR UPDATE
            ), updated AS (
                UPDATE crm_assignment_accounts account SET activo=false, updated_at=now(), updated_by=@actor
                FROM prior WHERE account.cliente_unico=prior.cliente_unico
                RETURNING account.*, to_jsonb(prior) AS previous_data
            ), audit AS (
                INSERT INTO crm_assignment_history (load_id, cliente_unico, action, recorded_by, previous_data, new_data)
                SELECT @loadId, cliente_unico, 'Retirada por cartera inactiva', @actor, previous_data, to_jsonb(updated)
                FROM updated RETURNING 1
            ) SELECT count(*) FROM audit;
            """, connection, transaction);
        command.Parameters.AddWithValue("actor", actorId);
        command.Parameters.AddWithValue("loadId", loadId);
        var removed = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return removed;
    }

    public async Task<IReadOnlyList<AgentAssignment>> ReadForAgentAsync(string agentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            WITH transfers AS (
                SELECT DISTINCT ON (upper(btrim(p.cliente_unico)))
                       upper(btrim(p.cliente_unico)) AS client_key, p.cliente_unico, p.id_promesa, h.registrado_en
                FROM promesas_historial h
                JOIN promesas p ON p.id_promesa=h.id_promesa
                LEFT JOIN crm_proceso_promesas_vigentes cut ON cut.id_promesa_base=p.id_promesa
                WHERE h.accion='Reparto de promesas'
                  AND h.datos_nuevos->>'usu_alta'=@agentId AND p.usu_alta=@agentId
                  AND h.datos_nuevos->>'cliente_unico'=p.cliente_unico
                  AND (h.registrado_en > now() - interval '72 hours'
                       OR lower(btrim(coalesce(cut.estatus,p.estatus))) IN ('vigente','esperando pago','pendiente de pago'))
                ORDER BY upper(btrim(p.cliente_unico)), h.registrado_en DESC, h.id DESC
            ), mine AS (
                SELECT * FROM crm_assignment_accounts WHERE activo AND agente_id=@agentId
            ), visible AS (
                SELECT coalesce(m.cliente_unico,t.cliente_unico) AS cliente_unico,
                       coalesce(m.nombre_producto,c.producto_ultimo) AS nombre_producto,
                       coalesce(m.saldo_total,c.saldo_total_ultimo) AS saldo_total, m.dique,
                       coalesce(m.producto_grupo,'') AS producto_grupo, coalesce(m.dique_grupo,'') AS dique_grupo,
                       m.anclada_por_promesa IS TRUE OR t.id_promesa IS NOT NULL AS anclada_por_promesa,
                       coalesce(t.id_promesa,m.id_promesa_ancla) AS id_promesa_ancla,
                       coalesce(m.updated_at,t.registrado_en) AS updated_at,
                       coalesce(m.nombre_cte,c.nombre_cliente_ultimo) AS nombre_cte,
                       m.es_goteo IS TRUE AS es_goteo, m.goteo_at, t.registrado_en
                FROM mine m FULL JOIN transfers t ON upper(btrim(m.cliente_unico))=t.client_key
                LEFT JOIN crm_clientes_operativos c ON c.cliente_unico=t.cliente_unico
            )
            SELECT account.cliente_unico, account.nombre_producto, account.saldo_total, account.dique, account.producto_grupo, account.dique_grupo,
                   @agentId, true, account.anclada_por_promesa, account.id_promesa_ancla, account.updated_at, account.nombre_cte, account.es_goteo,
                   GREATEST(account.goteo_at, drip_history.recorded_at) AS goteo_at,
                   highest.category, highest.result, account.registrado_en
            FROM visible account
            LEFT JOIN LATERAL (
                SELECT history.recorded_at
                FROM crm_assignment_history history
                WHERE history.cliente_unico = account.cliente_unico
                  AND history.action = 'Goteo distribuido'
                ORDER BY history.recorded_at DESC, history.id DESC
                LIMIT 1
            ) drip_history ON true
            LEFT JOIN LATERAL (
                SELECT disposition.category, disposition.result
                FROM call_dispositions disposition
                WHERE disposition.client_id = account.cliente_unico
                ORDER BY disposition.weight DESC, disposition.recorded_at DESC, disposition.id DESC
                LIMIT 1
            ) highest ON true
            ORDER BY account.es_goteo DESC, account.producto_grupo, account.dique_grupo, account.cliente_unico;
            """, connection);
        command.Parameters.AddWithValue("agentId", agentId);
        var rows = new List<AgentAssignment>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var highestDisposition = reader.IsDBNull(14) ? null : $"{reader.GetString(14)} · {reader.GetString(15)}";
            rows.Add(new AgentAssignment(reader.GetString(0), Text(reader, 1), Decimal(reader, 2), Text(reader, 3),
                reader.GetString(4), reader.GetString(5), Text(reader, 6), reader.GetBoolean(7), reader.GetBoolean(8),
                reader.IsDBNull(9) ? null : reader.GetInt32(9), reader.GetFieldValue<DateTimeOffset>(10), Text(reader, 11),
                reader.GetBoolean(12), reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13), highestDisposition,
                reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16)));
        }
        return rows;
    }

    public async Task<IReadOnlyDictionary<string, AssignmentOwner>> ReadOwnersForClientsAsync(
        IReadOnlyCollection<string> clientIds, CancellationToken cancellationToken = default)
    {
        if (clientIds.Count == 0) return new Dictionary<string, AssignmentOwner>(StringComparer.OrdinalIgnoreCase);

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT account.cliente_unico,
                   account.agente_id,
                   COALESCE(NULLIF(btrim(directory.display_alias), ''),
                            NULLIF(concat_ws(' ', directory.first_name, directory.paternal_surname, directory.maternal_surname), ''),
                            account.agente_id)
            FROM crm_assignment_accounts account
            LEFT JOIN crm_agent_directory directory ON directory.id = account.agente_id
            WHERE account.activo IS TRUE
              AND account.cliente_unico = ANY(@clientIds);
            """, connection);
        command.Parameters.AddWithValue("clientIds", NpgsqlDbType.Array | NpgsqlDbType.Text, clientIds.ToArray());

        var owners = new Dictionary<string, AssignmentOwner>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var clientId = reader.GetString(0);
            var agentId = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            var agentName = reader.IsDBNull(2) ? agentId : reader.GetString(2);
            owners[clientId] = new AssignmentOwner(agentId, agentName);
        }

        return owners;
    }

    private static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SET LOCAL lock_timeout = '5s'; SELECT pg_advisory_xact_lock(831731, 7);", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> HasLoadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string kind, string fingerprint, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM crm_assignment_loads WHERE kind=@kind AND source_fingerprint=@fingerprint);", connection, transaction);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("fingerprint", fingerprint);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static async Task<Guid> CreateLoadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string kind,
        string? fileName, string? fingerprint, string actorId, int rows, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        await using var command = new NpgsqlCommand("""
            INSERT INTO crm_assignment_loads (id_load, kind, file_name, source_fingerprint, loaded_by, source_rows)
            VALUES (@id, @kind, @file, @fingerprint, @actor, @rows);
            """, connection, transaction);
        command.Parameters.AddWithValue("id", id); command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("file", (object?)fileName ?? DBNull.Value);
        command.Parameters.AddWithValue("fingerprint", (object?)fingerprint ?? DBNull.Value);
        command.Parameters.AddWithValue("actor", actorId); command.Parameters.AddWithValue("rows", rows);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    private static async Task<Dictionary<string, Stored>> ActiveAccountsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT account.cliente_unico, account.nombre_producto, account.saldo_total, account.dique,
                   account.agente_id, account.anclada_por_promesa, account.id_promesa_ancla, account.nombre_cte,
                   account.es_goteo,
                   COALESCE(GREATEST(account.goteo_at, drip_history.recorded_at), account.goteo_at, drip_history.recorded_at) AS goteo_at
            FROM crm_assignment_accounts account
            LEFT JOIN LATERAL (
                SELECT history.recorded_at
                FROM crm_assignment_history history
                WHERE history.cliente_unico = account.cliente_unico
                  AND history.action = 'Goteo distribuido'
                ORDER BY history.recorded_at DESC, history.id DESC
                LIMIT 1
            ) drip_history ON true
            WHERE account.activo IS TRUE;
            """, connection, transaction);
        var result = new Dictionary<string, Stored>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new AssignmentPortfolioRow(reader.GetString(0), Text(reader, 1), Decimal(reader, 2), Text(reader, 3), ClientName: Text(reader, 7));
            result[row.ClientId] = new Stored(row, Text(reader, 4), reader.GetBoolean(5), reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.GetBoolean(8), reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9));
        }
        return result;
    }

    private static async Task<Dictionary<string, AssignmentPromiseAnchor>> CurrentAnchorsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, DateOnly today, IReadOnlyCollection<string> activeAgents, CancellationToken cancellationToken)
    {
        var agents = activeAgents.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (agents.Length == 0) return new(StringComparer.OrdinalIgnoreCase);
        await using var command = new NpgsqlCommand("""
            SELECT DISTINCT ON (upper(btrim(p.cliente_unico))) upper(btrim(p.cliente_unico)), btrim(p.usu_alta), p.id_promesa
            FROM promesas p JOIN crm_agent_directory d ON lower(btrim(d.id))=lower(btrim(p.usu_alta))
            WHERE nullif(btrim(p.cliente_unico), '') IS NOT NULL
              AND p.fecha_creacion >= @start AND p.usu_alta = ANY(@agents)
              AND d.is_active IS TRUE AND d.role IN ('Agente', 'Gestor Senior')
              AND (lower(btrim(coalesce(p.estatus, ''))) IN ('vigente', 'activa', 'cumplida')
                   OR (lower(btrim(coalesce(p.estatus, ''))) IN ('', 'pendiente de pago', 'esperando pago')
                       AND p.fecha_promesa >= @pendingFrom))
            ORDER BY upper(btrim(p.cliente_unico)), p.fecha_creacion DESC, p.id_promesa DESC;
            """, connection, transaction);
        // Semana actual y tres semanas ISO anteriores; no se usa una ventana
        // móvil para que el criterio no cambie a mitad de una semana.
        var startOfCurrentWeek = today.AddDays(-((int)today.DayOfWeek + 6) % 7);
        var mexico = TimeZoneInfo.FindSystemTimeZoneById("America/Mexico_City");
        var localStart = DateTime.SpecifyKind(startOfCurrentWeek.AddDays(-21).ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        command.Parameters.AddWithValue("start", new DateTimeOffset(localStart, mexico.GetUtcOffset(localStart)).ToUniversalTime());
        command.Parameters.AddWithValue("pendingFrom", today.AddDays(-1));
        command.Parameters.AddWithValue("agents", NpgsqlDbType.Array | NpgsqlDbType.Text, agents);
        var result = new Dictionary<string, AssignmentPromiseAnchor>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result[reader.GetString(0)] = new AssignmentPromiseAnchor(reader.GetString(0), reader.GetString(1), reader.GetInt32(2));
        return result;
    }

    private static async Task CopyUploadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<AssignmentPortfolioRow> rows, CancellationToken cancellationToken)
    {
        await using (var create = new NpgsqlCommand("""
            CREATE TEMP TABLE assignment_upload (cliente_unico text PRIMARY KEY, nombre_cte text NULL, nombre_producto text NULL,
                saldo_total numeric NULL, dique text NULL, producto_grupo text NOT NULL, dique_grupo text NOT NULL) ON COMMIT DROP;
            """, connection, transaction)) await create.ExecuteNonQueryAsync(cancellationToken);
        await using var copy = await connection.BeginBinaryImportAsync("COPY assignment_upload (cliente_unico,nombre_cte,nombre_producto,saldo_total,dique,producto_grupo,dique_grupo) FROM STDIN (FORMAT BINARY)", cancellationToken);
        foreach (var row in rows)
        {
            await copy.StartRowAsync(cancellationToken); await copy.WriteAsync(row.ClientId, NpgsqlDbType.Text, cancellationToken);
            await TextAsync(copy, row.ClientName, cancellationToken); await TextAsync(copy, row.Product, cancellationToken); await DecimalAsync(copy, row.Balance, cancellationToken); await TextAsync(copy, row.Dique, cancellationToken);
            await copy.WriteAsync(row.ProductGroup, NpgsqlDbType.Text, cancellationToken); await copy.WriteAsync(row.DiqueGroup, NpgsqlDbType.Text, cancellationToken);
        }
        await copy.CompleteAsync(cancellationToken);
    }

    private static async Task CopyPlanAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<Planned> rows, CancellationToken cancellationToken)
    {
        await using (var create = new NpgsqlCommand("""
            CREATE TEMP TABLE assignment_plan (cliente_unico text PRIMARY KEY, nombre_cte text NULL, nombre_producto text NULL,
                saldo_total numeric NULL, dique text NULL, producto_grupo text NOT NULL, dique_grupo text NOT NULL,
                agente_id text NULL, anclada_por_promesa boolean NOT NULL, id_promesa_ancla integer NULL, es_goteo boolean NOT NULL, goteo_at timestamptz NULL) ON COMMIT DROP;
            """, connection, transaction)) await create.ExecuteNonQueryAsync(cancellationToken);
        await using var copy = await connection.BeginBinaryImportAsync("COPY assignment_plan (cliente_unico,nombre_cte,nombre_producto,saldo_total,dique,producto_grupo,dique_grupo,agente_id,anclada_por_promesa,id_promesa_ancla,es_goteo,goteo_at) FROM STDIN (FORMAT BINARY)", cancellationToken);
        foreach (var planned in rows)
        {
            var row = planned.Row; await copy.StartRowAsync(cancellationToken); await copy.WriteAsync(row.ClientId, NpgsqlDbType.Text, cancellationToken);
            await TextAsync(copy, row.ClientName, cancellationToken); await TextAsync(copy, row.Product, cancellationToken); await DecimalAsync(copy, row.Balance, cancellationToken); await TextAsync(copy, row.Dique, cancellationToken);
            await copy.WriteAsync(row.ProductGroup, NpgsqlDbType.Text, cancellationToken); await copy.WriteAsync(row.DiqueGroup, NpgsqlDbType.Text, cancellationToken);
            await TextAsync(copy, planned.AgentId, cancellationToken); await copy.WriteAsync(planned.IsAnchored, NpgsqlDbType.Boolean, cancellationToken); await IntegerAsync(copy, planned.PromiseId, cancellationToken); await copy.WriteAsync(planned.IsDrip, NpgsqlDbType.Boolean, cancellationToken); await TimestampAsync(copy, planned.DripUploadedAt, cancellationToken);
        }
        await copy.CompleteAsync(cancellationToken);
    }

    private static async Task<int> RetireMissingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid loadId, string actorId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            WITH prior AS MATERIALIZED (
                SELECT account.* FROM crm_assignment_accounts account
                WHERE account.activo IS TRUE AND NOT EXISTS (
                    SELECT 1 FROM assignment_upload source WHERE source.cliente_unico=account.cliente_unico)
                FOR UPDATE
            ), updated AS (
                UPDATE crm_assignment_accounts account SET activo=false, updated_at=now(), updated_by=@actor
                FROM prior WHERE account.cliente_unico=prior.cliente_unico
                RETURNING account.*, to_jsonb(prior) AS previous_data
            ), audit AS (
                INSERT INTO crm_assignment_history (load_id,cliente_unico,action,recorded_by,previous_data,new_data)
                SELECT @loadId, cliente_unico, 'Retirada por cartera reemplazada', @actor, previous_data, to_jsonb(updated)
                FROM updated RETURNING 1
            ) SELECT count(*) FROM audit;
            """, connection, transaction);
        command.Parameters.AddWithValue("loadId", loadId); command.Parameters.AddWithValue("actor", actorId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task SavePlanAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid loadId, string actorId, string action, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO crm_assignment_history (load_id,cliente_unico,action,recorded_by,previous_data,new_data)
            SELECT @loadId, plan.cliente_unico, @action, @actor, to_jsonb(account),
                   jsonb_build_object('cliente_unico', plan.cliente_unico, 'nombre_cte', plan.nombre_cte, 'nombre_producto', plan.nombre_producto,
                       'saldo_total', plan.saldo_total, 'dique', plan.dique, 'producto_grupo', plan.producto_grupo,
                       'dique_grupo', plan.dique_grupo, 'agente_id', plan.agente_id,
                       'anclada_por_promesa', plan.anclada_por_promesa, 'id_promesa_ancla', plan.id_promesa_ancla, 'es_goteo', plan.es_goteo, 'goteo_at', plan.goteo_at, 'activo', true)
            FROM assignment_plan plan JOIN crm_assignment_accounts account ON account.cliente_unico=plan.cliente_unico
            WHERE account.activo IS DISTINCT FROM true OR account.nombre_cte IS DISTINCT FROM plan.nombre_cte
               OR account.nombre_producto IS DISTINCT FROM plan.nombre_producto
               OR account.saldo_total IS DISTINCT FROM plan.saldo_total OR account.dique IS DISTINCT FROM plan.dique
               OR account.producto_grupo IS DISTINCT FROM plan.producto_grupo OR account.dique_grupo IS DISTINCT FROM plan.dique_grupo
               OR account.agente_id IS DISTINCT FROM plan.agente_id OR account.anclada_por_promesa IS DISTINCT FROM plan.anclada_por_promesa
               OR account.id_promesa_ancla IS DISTINCT FROM plan.id_promesa_ancla OR account.es_goteo IS DISTINCT FROM plan.es_goteo OR account.goteo_at IS DISTINCT FROM plan.goteo_at;

            INSERT INTO crm_assignment_history (load_id,cliente_unico,action,recorded_by,previous_data,new_data)
            SELECT @loadId, plan.cliente_unico, @action, @actor, NULL,
                   jsonb_build_object('cliente_unico', plan.cliente_unico, 'nombre_cte', plan.nombre_cte, 'nombre_producto', plan.nombre_producto,
                       'saldo_total', plan.saldo_total, 'dique', plan.dique, 'producto_grupo', plan.producto_grupo,
                       'dique_grupo', plan.dique_grupo, 'agente_id', plan.agente_id,
                       'anclada_por_promesa', plan.anclada_por_promesa, 'id_promesa_ancla', plan.id_promesa_ancla, 'es_goteo', plan.es_goteo, 'goteo_at', plan.goteo_at, 'activo', true)
            FROM assignment_plan plan LEFT JOIN crm_assignment_accounts account ON account.cliente_unico=plan.cliente_unico
            WHERE account.cliente_unico IS NULL;

            INSERT INTO crm_assignment_accounts (cliente_unico,nombre_cte,nombre_producto,saldo_total,dique,producto_grupo,dique_grupo,
                agente_id,activo,anclada_por_promesa,id_promesa_ancla,es_goteo,goteo_at,anclada_en,updated_by)
            SELECT cliente_unico,nombre_cte,nombre_producto,saldo_total,dique,producto_grupo,dique_grupo,agente_id,true,
                   anclada_por_promesa,id_promesa_ancla,es_goteo,goteo_at,CASE WHEN anclada_por_promesa THEN now() ELSE NULL END,@actor
            FROM assignment_plan
            ON CONFLICT (cliente_unico) DO UPDATE SET
                nombre_cte=EXCLUDED.nombre_cte,nombre_producto=EXCLUDED.nombre_producto,saldo_total=EXCLUDED.saldo_total,dique=EXCLUDED.dique,
                producto_grupo=EXCLUDED.producto_grupo,dique_grupo=EXCLUDED.dique_grupo,agente_id=EXCLUDED.agente_id,
                activo=true,anclada_por_promesa=EXCLUDED.anclada_por_promesa,id_promesa_ancla=EXCLUDED.id_promesa_ancla,es_goteo=EXCLUDED.es_goteo,goteo_at=EXCLUDED.goteo_at,
                anclada_en=CASE WHEN EXCLUDED.anclada_por_promesa THEN now() ELSE NULL END,
                updated_at=now(),updated_by=@actor
            WHERE crm_assignment_accounts.activo IS DISTINCT FROM true
               OR crm_assignment_accounts.nombre_cte IS DISTINCT FROM EXCLUDED.nombre_cte
               OR crm_assignment_accounts.nombre_producto IS DISTINCT FROM EXCLUDED.nombre_producto
               OR crm_assignment_accounts.saldo_total IS DISTINCT FROM EXCLUDED.saldo_total
               OR crm_assignment_accounts.dique IS DISTINCT FROM EXCLUDED.dique
               OR crm_assignment_accounts.producto_grupo IS DISTINCT FROM EXCLUDED.producto_grupo
               OR crm_assignment_accounts.dique_grupo IS DISTINCT FROM EXCLUDED.dique_grupo
               OR crm_assignment_accounts.agente_id IS DISTINCT FROM EXCLUDED.agente_id
               OR crm_assignment_accounts.anclada_por_promesa IS DISTINCT FROM EXCLUDED.anclada_por_promesa
               OR crm_assignment_accounts.id_promesa_ancla IS DISTINCT FROM EXCLUDED.id_promesa_ancla
               OR crm_assignment_accounts.es_goteo IS DISTINCT FROM EXCLUDED.es_goteo
               OR crm_assignment_accounts.goteo_at IS DISTINCT FROM EXCLUDED.goteo_at;
            """, connection, transaction);
        command.Parameters.AddWithValue("loadId", loadId); command.Parameters.AddWithValue("actor", actorId); command.Parameters.AddWithValue("action", action);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<AssignmentOperationResult> SummaryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*), count(*) FILTER (WHERE agente_id IS NOT NULL), count(*) FILTER (WHERE anclada_por_promesa IS TRUE)
            FROM crm_assignment_accounts WHERE activo IS TRUE;
            """, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        // PostgreSQL devuelve COUNT como bigint. Convertimos explícitamente para no
        // fallar al presentar el resultado de una carga recién publicada.
        return new AssignmentOperationResult(
            checked((int)reader.GetInt64(0)),
            checked((int)reader.GetInt64(1)),
            checked((int)reader.GetInt64(2)),
            0);
    }

    private static async Task TextAsync(NpgsqlBinaryImporter copy, string? value, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(value)) await copy.WriteNullAsync(cancellationToken);
        else await copy.WriteAsync(value, NpgsqlDbType.Text, cancellationToken);
    }
    private static async Task DecimalAsync(NpgsqlBinaryImporter copy, decimal? value, CancellationToken cancellationToken)
    {
        if (value is null) await copy.WriteNullAsync(cancellationToken);
        else await copy.WriteAsync(value.Value, NpgsqlDbType.Numeric, cancellationToken);
    }
    private static async Task IntegerAsync(NpgsqlBinaryImporter copy, int? value, CancellationToken cancellationToken)
    {
        if (value is null) await copy.WriteNullAsync(cancellationToken);
        else await copy.WriteAsync(value.Value, NpgsqlDbType.Integer, cancellationToken);
    }
    private static async Task TimestampAsync(NpgsqlBinaryImporter copy, DateTimeOffset? value, CancellationToken cancellationToken)
    {
        if (value is null) await copy.WriteNullAsync(cancellationToken);
        else await copy.WriteAsync(value.Value, NpgsqlDbType.TimestampTz, cancellationToken);
    }
    private static string? Text(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
    private static decimal? Decimal(NpgsqlDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDecimal(ordinal);

    private sealed record Stored(AssignmentPortfolioRow Row, string? AgentId, bool IsPromiseAnchored, int? AnchorPromiseId, bool IsDrip, DateTimeOffset? DripUploadedAt);
    private sealed record Planned(AssignmentPortfolioRow Row, string? AgentId, bool IsAnchored, int? PromiseId, bool IsDrip, DateTimeOffset? DripUploadedAt);
}
