using Ascendra.Agents.Web.Infrastructure;
using Npgsql;

namespace Ascendra.Agents.Web.Services;

public sealed record TransferPromise(int Id, string Client, DateOnly Date, bool Failed, string Version);
public sealed record TransferSource(AgentUser Agent, TransferPromise[] Items);
public sealed record PromiseDistribution(DateOnly Monday, TransferSource[] Sources, AgentUser[] Targets);
public sealed record PromiseShare(TransferPromise Promise, AgentUser Recipient);

public sealed record RecipientTotal(string Id, string Name, int Count);

public sealed partial class PromiseRegistrationService
{
    public async Task<PromiseDistribution> GetDistributionAsync(AgentUser actor, CancellationToken ct = default)
    {
        if (!actor.IsManager || !actor.IsActive) throw new InvalidOperationException("Acceso exclusivo de Gerencia.");
        var directory = (await agentDirectory.GetAsync(ct)).Directory;
        RequireManager(directory, actor);
        await using var db = await _database.OpenConnectionAsync(ct);
        return await ReadDistributionAsync(db, null, directory, null, ct);
    }

    private static AgentUser RequireManager(IReadOnlyList<AgentDirectoryRecord> directory, AgentUser actor)
    {
        var current = directory.SingleOrDefault(a => a.Id == actor.Id)?.ToUser();
        if (!actor.IsManager || !actor.IsActive || current is not { IsManager: true, IsActive: true })
            throw new InvalidOperationException("Acceso exclusivo de Gerencia.");
        return current;
    }

    private static async Task<PromiseDistribution> ReadDistributionAsync(NpgsqlConnection db, NpgsqlTransaction? tx,
        IReadOnlyList<AgentDirectoryRecord> directory, string? source, CancellationToken ct)
    {
        var today = OperationalClock.Date(DateTimeOffset.UtcNow);
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var agents = directory.Select(a => a.ToUser()).Where(a => a.IsAgent)
            .OrderBy(a => a.DisplayName).ThenBy(a => a.Id, StringComparer.Ordinal).ToArray();
        var groups = agents.Where(a => !a.IsActive && (source == null || a.Id == source))
            .ToDictionary(a => a.Id, _ => new List<TransferPromise>(), StringComparer.OrdinalIgnoreCase);

        // El último cruce puede haber conciliado pagos antes de sincronizar el estado de promesas.
        const string sql = """
            SELECT p.id_promesa, btrim(p.usu_alta), p.cliente_unico, p.fecha_promesa,
                   coalesce(c.estatus, p.estatus), p.xmin::text
            FROM promesas p
            LEFT JOIN crm_proceso_promesas_vigentes c ON c.id_promesa_base=p.id_promesa
            WHERE upper(btrim(p.usu_alta)) = ANY(@ids)
              AND lower(btrim(p.estatus)) IN ('vigente','esperando pago','pendiente de pago','incumplida')
              AND lower(btrim(coalesce(c.estatus,p.estatus))) IN ('vigente','esperando pago','pendiente de pago','incumplida')
            ORDER BY p.fecha_promesa,p.id_promesa
            """;
        await using var cmd = new NpgsqlCommand(sql + (tx == null ? "" : " FOR UPDATE OF p"), db, tx);
        cmd.Parameters.AddWithValue("ids", groups.Keys.Select(id => id.ToUpperInvariant()).ToArray());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var date = reader.GetFieldValue<DateOnly>(3);
            var failed = TextNormalization.Normalize(reader.GetString(4)) == "incumplida";
            if (failed && (date < monday || date >= monday.AddDays(7))) continue;
            groups[reader.GetString(1)].Add(new(reader.GetInt32(0), reader.GetString(2), date, failed, reader.GetString(5)));
        }
        return new(monday, agents.Where(a => groups.TryGetValue(a.Id, out var items) && items.Count > 0)
            .Select(a => new TransferSource(a, groups[a.Id].ToArray())).ToArray(),
            agents.Where(a => a.IsActive).ToArray());
    }

    public static PromiseShare[] PlanDistribution(TransferSource source, IEnumerable<AgentUser> recipients)
    {
        var targets = recipients.OrderBy(a => a.Id, StringComparer.Ordinal).ToArray();
        if (source.Agent.IsActive || !source.Agent.IsAgent || source.Items.Length == 0 ||
            targets.Length == 0 || targets.Any(a => !a.IsAgent || !a.IsActive || a.Id == source.Agent.Id)
            || targets.Select(a => a.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != targets.Length)
            throw new InvalidOperationException("Selecciona un agente inactivo con promesas y destinatarios activos distintos.");
        return source.Items.OrderBy(p => p.Failed).ThenBy(p => p.Date).ThenBy(p => p.Id)
            .Select((p, i) => new PromiseShare(p, targets[i % targets.Length])).ToArray();
    }

    public async Task<RecipientTotal[]> RedistributeAsync(AgentUser actor, DateOnly monday, TransferSource source,
        AgentUser[] recipients, CancellationToken ct = default)
    {
        if (!actor.IsManager || !actor.IsActive) throw new InvalidOperationException("Acceso exclusivo de Gerencia.");
        await using var db = await _database.OpenConnectionAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using (var gate = new NpgsqlCommand(
            "SET LOCAL lock_timeout='5s'; SELECT pg_advisory_xact_lock(831731,3)", db, tx))
            await gate.ExecuteNonQueryAsync(ct);
        var directory = AgentDirectoryRules.Validate(
            await PostgresAgentDirectoryRepository.ReadForUpdateAsync(db, tx, ct));
        var manager = RequireManager(directory, actor);
        var current = await ReadDistributionAsync(db, tx, directory, source.Agent.Id, ct);
        var fresh = current.Sources.SingleOrDefault();
        const string stale = "Cambió el reparto. Actualiza la lista y revisa la nueva vista previa.";
        if (current.Monday != monday || fresh == null || fresh.Agent != source.Agent ||
            !fresh.Items.SequenceEqual(source.Items) || recipients.Any(a => !current.Targets.Contains(a)))
            throw new InvalidOperationException(stale);
        var plan = PlanDistribution(fresh, recipients);
        await using var cmd = new NpgsqlCommand("""
            WITH targets AS (
                SELECT * FROM unnest(@ids, @agents, @names) AS t(id, agent, name)
            ), prior AS MATERIALIZED (
                SELECT p.id_promesa, to_jsonb(p) AS original, t.agent, t.name
                FROM promesas p JOIN targets t ON p.id_promesa=t.id
                WHERE upper(btrim(p.usu_alta))=upper(@source)
            ), changed AS (
                UPDATE promesas p SET agente=b.name, usu_alta=b.agent,
                    modificado_por=@manager, fecha_modificacion=now()
                FROM prior b WHERE p.id_promesa=b.id_promesa
                RETURNING p.id_promesa, b.original, to_jsonb(p) AS updated
            )
            INSERT INTO promesas_historial(id_promesa,accion,registrado_en,registrado_por,datos_anteriores,datos_nuevos)
            SELECT id_promesa,'Reparto de promesas',now(),@manager,original,
                   updated || jsonb_build_object('gerente_id', @actor, 'lote_reparto', @batch)
            FROM changed
            """, db, tx);
        cmd.Parameters.AddWithValue("ids", plan.Select(x => x.Promise.Id).ToArray());
        cmd.Parameters.AddWithValue("agents", plan.Select(x => x.Recipient.Id).ToArray());
        cmd.Parameters.AddWithValue("names", plan.Select(x => x.Recipient.DisplayName).ToArray());
        cmd.Parameters.AddWithValue("source", fresh.Agent.Id);
        cmd.Parameters.AddWithValue("manager", manager.DisplayName);
        cmd.Parameters.AddWithValue("actor", manager.Id);
        cmd.Parameters.AddWithValue("batch", Guid.NewGuid());
        if (await cmd.ExecuteNonQueryAsync(ct) != plan.Length) throw new InvalidOperationException(stale);
        await tx.CommitAsync(ct);
        QueueRecalculationAfterPromiseChange("reasignada en lote", plan[0].Promise.Id);
        NotifyChanged();
        var counts = plan.CountBy(item => item.Recipient.Id).ToDictionary();
        return recipients.Select(a => new RecipientTotal(a.Id, a.DisplayName, counts.GetValueOrDefault(a.Id))).ToArray();
    }
}
