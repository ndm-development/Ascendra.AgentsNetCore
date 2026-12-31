using Npgsql;

namespace Ascendra.Agents.Infrastructure;

public sealed class PostgresAgentAppearanceRepository(PostgresDatabase database) : IAgentAppearanceRepository
{
    public async Task<AgentAppearance?> ReadOwnAsync(string actorId, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        return await ReadOwnAsync(connection, IdentityNormalization.AgentId(actorId), cancellationToken);
    }

    private static async Task<AgentAppearance?> ReadOwnAsync(NpgsqlConnection connection, string id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT p.appearance, p.revision FROM crm_agent_directory d
            LEFT JOIN crm_agent_appearance p ON p.agent_id = d.id
            WHERE lower(d.id) = lower(@id) AND d.is_active;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("La cuenta ya no está activa.");
        return reader.IsDBNull(0) ? null : ReadPreference(reader);
    }

    public async Task<AgentAppearance> SaveOwnAsync(string actorId, AppearanceMode mode, bool onlyIfMissing = false,
        CancellationToken cancellationToken = default)
    {
        var id = IdentityNormalization.AgentId(actorId);
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        // Una preferencia de un navegador antiguo nunca reemplaza una elección ya sincronizada.
        await using var command = new NpgsqlCommand("""
            INSERT INTO crm_agent_appearance AS p (agent_id, appearance, updated_by)
            SELECT id, @mode, id FROM crm_agent_directory WHERE lower(id) = lower(@id) AND is_active
            ON CONFLICT (agent_id) DO UPDATE
            SET appearance = excluded.appearance, updated_by = excluded.updated_by,
                revision = p.revision + 1, updated_at = now()
            WHERE NOT @initial AND p.appearance <> excluded.appearance
            RETURNING appearance, revision;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("mode", ModeKey(mode));
        command.Parameters.AddWithValue("initial", onlyIfMissing);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken)) return ReadPreference(reader);
        }
        return await ReadOwnAsync(connection, id, cancellationToken)
            ?? throw new InvalidOperationException("No se pudo guardar la apariencia.");
    }

    public async Task<IReadOnlyDictionary<string, AgentAppearance>> ReadForManagementAsync(string actorId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT p.appearance, p.revision, p.agent_id
            FROM crm_agent_directory actor
            LEFT JOIN crm_agent_appearance p ON true
            WHERE lower(actor.id) = lower(@actor) AND actor.is_active AND actor.role = ANY(@roles);
            """, connection);
        command.Parameters.AddWithValue("actor", IdentityNormalization.AgentId(actorId));
        command.Parameters.AddWithValue("roles", OperationalPermissions.DirectoryManagementRoles.Split(','));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!reader.HasRows)
            throw new InvalidOperationException("No tienes permiso para consultar las apariencias del equipo.");
        var result = new Dictionary<string, AgentAppearance>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken))
            if (!reader.IsDBNull(2)) result.Add(reader.GetString(2), ReadPreference(reader));
        return result;
    }

    // El padrón ya validó al editor y bloqueó la fila del gestor en esta transacción.
    internal static async Task SaveForManagementAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string agentId, string editorId, AgentAppearance change, CancellationToken ct)
    {
        var sql = change.Revision == 0
            ? """
                INSERT INTO crm_agent_appearance (agent_id, appearance, updated_by)
                VALUES (@id, @mode, @editor) ON CONFLICT (agent_id) DO NOTHING;
                """
            : """
                UPDATE crm_agent_appearance
                SET appearance = @mode, updated_by = @editor, updated_at = now(), revision = revision + 1
                WHERE agent_id = @id AND revision = @revision;
                """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", agentId);
        command.Parameters.AddWithValue("editor", editorId);
        command.Parameters.AddWithValue("mode", ModeKey(change.Mode));
        if (change.Revision != 0) command.Parameters.AddWithValue("revision", change.Revision);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidOperationException("La apariencia cambió mientras editabas. Actualiza la lista y vuelve a editar.");
    }

    private static string ModeKey(AppearanceMode mode) => Enum.IsDefined(mode)
        ? mode.ToString() : throw new InvalidOperationException("La apariencia seleccionada no es válida.");

    private static AgentAppearance ReadPreference(NpgsqlDataReader reader) =>
        new(Enum.Parse<AppearanceMode>(reader.GetString(0)), reader.GetInt64(1));
}
