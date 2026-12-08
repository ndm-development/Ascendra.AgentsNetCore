using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Ascendra.Agents.Infrastructure;

/// <summary>
/// Guarda una única asignación semanal vigente por persona y deja la historia
/// separada para que un cambio de día no borre evidencia operativa.
/// </summary>
public sealed class PostgresAgentRestDayRepository(PostgresDatabase database) : IAgentRestDayRepository
{
    public async Task<IReadOnlyList<AgentRestDayAssignment>> ReadAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        var rows = new List<AgentRestDayAssignment>();
        await using var command = new NpgsqlCommand("""
            SELECT agent_id, rest_day, revision
            FROM crm_agent_rest_days
            ORDER BY rest_day, agent_id;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new AgentRestDayAssignment(reader.GetString(0), (AgentRestDay)reader.GetInt16(1), reader.GetInt64(2)));
        return rows.AsReadOnly();
    }

    public async Task<AgentRestDayAssignment?> ReadForAgentAsync(string agentId,
        CancellationToken cancellationToken = default)
    {
        var normalizedAgentId = IdentityNormalization.AgentId(agentId);
        if (string.IsNullOrWhiteSpace(normalizedAgentId)) return null;

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT agent_id, rest_day, revision
            FROM crm_agent_rest_days
            WHERE lower(agent_id) = lower(@agent);
            """, connection);
        command.Parameters.AddWithValue("agent", normalizedAgentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new AgentRestDayAssignment(reader.GetString(0), (AgentRestDay)reader.GetInt16(1), reader.GetInt64(2))
            : null;
    }

    public async Task<AgentRestDayAssignment> SaveAsync(AgentRestDayAssignment assignment, string editorId,
        long expectedRevision, CancellationToken cancellationToken = default)
    {
        var validated = AgentRestDayRules.Validate(assignment);
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockDirectoryAsync(connection, transaction, cancellationToken);
        var recordedBy = await EnsureCanManageAsync(connection, transaction, editorId, cancellationToken);
        await EnsureActiveTargetAsync(connection, transaction, validated.AgentId, cancellationToken);

        var previous = await ReadOneAsync(connection, transaction, validated.AgentId, lockForUpdate: true, cancellationToken);
        AgentRestDayAssignment saved;
        if (previous is null)
        {
            if (expectedRevision != 0)
                throw new InvalidOperationException("El descanso cambió mientras lo editabas. Recarga la sección.");
            saved = validated with { Revision = 1 };
            await InsertAsync(connection, transaction, saved, recordedBy, cancellationToken);
            await WriteHistoryAsync(connection, transaction, saved.AgentId, "Asignación", recordedBy, null, saved, cancellationToken);
        }
        else
        {
            if (previous.Revision != expectedRevision)
                throw new InvalidOperationException("El descanso cambió mientras lo editabas. Recarga la sección.");
            saved = validated with { AgentId = previous.AgentId, Revision = previous.Revision + 1 };
            await UpdateAsync(connection, transaction, saved, recordedBy, previous.Revision, cancellationToken);
            await WriteHistoryAsync(connection, transaction, saved.AgentId, "Cambio de descanso", recordedBy, previous, saved, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    public async Task RemoveAsync(string agentId, string editorId, long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        var normalizedAgentId = IdentityNormalization.AgentId(agentId);
        if (string.IsNullOrWhiteSpace(normalizedAgentId) || expectedRevision <= 0)
            throw new InvalidOperationException("Recarga los descansos antes de retirar la asignación.");

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockDirectoryAsync(connection, transaction, cancellationToken);
        var recordedBy = await EnsureCanManageAsync(connection, transaction, editorId, cancellationToken);
        var previous = await ReadOneAsync(connection, transaction, normalizedAgentId, lockForUpdate: true, cancellationToken);
        if (previous is null || previous.Revision != expectedRevision)
            throw new InvalidOperationException("El descanso cambió mientras lo editabas. Recarga la sección.");

        await using (var delete = new NpgsqlCommand("""
            DELETE FROM crm_agent_rest_days
            WHERE agent_id = @agent AND revision = @revision;
            """, connection, transaction))
        {
            delete.Parameters.AddWithValue("agent", previous.AgentId);
            delete.Parameters.AddWithValue("revision", previous.Revision);
            if (await delete.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("El descanso cambió mientras lo editabas. Recarga la sección.");
        }
        await WriteHistoryAsync(connection, transaction, previous.AgentId, "Retiro", recordedBy, previous, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AgentRestDayAssignment assignment, string editorId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO crm_agent_rest_days
                (agent_id, rest_day, revision, assigned_by, updated_by)
            VALUES (@agent, @day, @revision, @editor, @editor);
            """, connection, transaction);
        AddAssignmentParameters(command, assignment, editorId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        AgentRestDayAssignment assignment, string editorId, long previousRevision, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE crm_agent_rest_days
            SET rest_day = @day,
                revision = @revision,
                updated_by = @editor,
                updated_at = now()
            WHERE agent_id = @agent AND revision = @previousRevision;
            """, connection, transaction);
        AddAssignmentParameters(command, assignment, editorId);
        command.Parameters.AddWithValue("previousRevision", previousRevision);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("El descanso cambió mientras lo editabas. Recarga la sección.");
    }

    private static void AddAssignmentParameters(NpgsqlCommand command, AgentRestDayAssignment assignment, string editorId)
    {
        command.Parameters.AddWithValue("agent", assignment.AgentId);
        command.Parameters.AddWithValue("day", (short)assignment.Day);
        command.Parameters.AddWithValue("revision", assignment.Revision);
        command.Parameters.AddWithValue("editor", editorId);
    }

    private static async Task<AgentRestDayAssignment?> ReadOneAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string agentId, bool lockForUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT agent_id, rest_day, revision
            FROM crm_agent_rest_days
            WHERE agent_id = @agent{(lockForUpdate ? " FOR UPDATE" : string.Empty)};
            """, connection, transaction);
        command.Parameters.AddWithValue("agent", agentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new AgentRestDayAssignment(reader.GetString(0), (AgentRestDay)reader.GetInt16(1), reader.GetInt64(2))
            : null;
    }

    private static async Task<string> EnsureCanManageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string editorId, CancellationToken cancellationToken)
    {
        var actor = await ReadDirectoryAccessAsync(connection, transaction, editorId, cancellationToken);
        if (actor is not { IsActive: true } || !OperationalPermissions.CanManageDirectory(actor.Role))
            throw new InvalidOperationException("No tienes permiso para modificar descansos.");
        return actor.Id;
    }

    private static async Task EnsureActiveTargetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string agentId, CancellationToken cancellationToken)
    {
        var target = await ReadDirectoryAccessAsync(connection, transaction, agentId, cancellationToken);
        if (target is not { IsActive: true })
            throw new InvalidOperationException("Sólo se puede asignar descanso a una persona activa.");
    }

    private static async Task<DirectoryAccess?> ReadDirectoryAccessAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string agentId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id, role, is_active
            FROM crm_agent_directory
            WHERE lower(id) = lower(@agent)
            FOR SHARE;
            """, connection, transaction);
        command.Parameters.AddWithValue("agent", agentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new DirectoryAccess(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2))
            : null;
    }

    private static async Task LockDirectoryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(831731, 1);", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task WriteHistoryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string agentId, string action, string editorId, AgentRestDayAssignment? previous,
        AgentRestDayAssignment? current, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO crm_agent_rest_days_history
                (agent_id, action, recorded_by, previous_data, new_data)
            VALUES (@agent, @action, @editor, @previous, @current);
            """, connection, transaction);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("action", action);
        command.Parameters.AddWithValue("editor", editorId);
        var previousParameter = command.Parameters.Add("previous", NpgsqlDbType.Jsonb);
        previousParameter.Value = previous is null ? DBNull.Value : JsonSerializer.Serialize(previous);
        var currentParameter = command.Parameters.Add("current", NpgsqlDbType.Jsonb);
        object currentPayload = current is null ? new { } : current;
        currentParameter.Value = JsonSerializer.Serialize(currentPayload);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record DirectoryAccess(string Id, string Role, bool IsActive);
}
