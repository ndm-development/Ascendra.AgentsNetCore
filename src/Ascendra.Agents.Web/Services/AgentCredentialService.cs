using Ascendra.Agents.Domain;
using Ascendra.Agents.Infrastructure;
using Ascendra.Agents.Web.Auth;
using Npgsql;

namespace Ascendra.Agents.Web.Services;

/// <summary>
/// Administra credenciales gestionadas por Ascendra sin guardar contraseñas en
/// texto plano. Las credenciales del entorno siguen siendo un respaldo para
/// las cuentas que todavía no tienen una contraseña administrada aquí.
/// </summary>
public sealed class AgentCredentialService(PostgresDatabase database)
{
    public async Task<bool?> VerifyManagedAsync(string agentId, string password,
        CancellationToken cancellationToken = default)
    {
        var normalizedAgentId = IdentityNormalization.AgentId(agentId);
        if (string.IsNullOrWhiteSpace(normalizedAgentId)) return null;

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT password_hash
            FROM crm_agent_credentials
            WHERE lower(agent_id) = lower(@agentId);
            """, connection);
        command.Parameters.AddWithValue("agentId", normalizedAgentId);
        var stored = await command.ExecuteScalarAsync(cancellationToken) as string;
        return stored is null ? null : CredentialVerifier.VerifyHash(stored, password);
    }

    public async Task SetPasswordAsync(string agentId, string password, string editorId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
            throw new InvalidOperationException("La contraseña debe tener al menos 8 caracteres.");

        var normalizedAgentId = IdentityNormalization.AgentId(agentId);
        var normalizedEditorId = IdentityNormalization.AgentId(editorId);
        if (string.IsNullOrWhiteSpace(normalizedAgentId) || string.IsNullOrWhiteSpace(normalizedEditorId))
            throw new InvalidOperationException("No se pudo identificar a la persona o al administrador.");

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(831731, 1);", connection, transaction))
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);

        var actor = await ReadDirectoryAccessAsync(connection, transaction, normalizedEditorId, cancellationToken);
        if (actor is not { IsActive: true } || !OperationalPermissions.CanManageDirectory(actor.Role))
            throw new InvalidOperationException("No tienes permiso para administrar contraseñas.");

        var target = await ReadDirectoryAccessAsync(connection, transaction, normalizedAgentId, cancellationToken);
        if (target is null)
            throw new InvalidOperationException("La persona ya no existe en el padrón.");

        var previousHash = await ReadHashAsync(connection, transaction, target.Id, lockForUpdate: true, cancellationToken);
        var nextHash = ManagedCredentialHasher.Create(password);
        if (previousHash is null)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO crm_agent_credentials (agent_id, password_hash, updated_by)
                VALUES (@agentId, @hash, @editorId);
                """, connection, transaction);
            insert.Parameters.AddWithValue("agentId", target.Id);
            insert.Parameters.AddWithValue("hash", nextHash);
            insert.Parameters.AddWithValue("editorId", actor.Id);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            await using var update = new NpgsqlCommand("""
                UPDATE crm_agent_credentials
                SET password_hash = @hash, updated_at = now(), updated_by = @editorId
                WHERE agent_id = @agentId;
                """, connection, transaction);
            update.Parameters.AddWithValue("agentId", target.Id);
            update.Parameters.AddWithValue("hash", nextHash);
            update.Parameters.AddWithValue("editorId", actor.Id);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var sessions = new NpgsqlCommand("DELETE FROM crm_agent_sessions WHERE agent_id = @agentId;", connection, transaction))
        {
            sessions.Parameters.AddWithValue("agentId", target.Id);
            await sessions.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var history = new NpgsqlCommand("""
            INSERT INTO crm_agent_credentials_history
                (agent_id, action, recorded_by, previous_hash, new_hash)
            VALUES (@agentId, @action, @editorId, @previousHash, @newHash);
            """, connection, transaction);
        history.Parameters.AddWithValue("agentId", target.Id);
        history.Parameters.AddWithValue("action", previousHash is null ? "Alta" : "Cambio");
        history.Parameters.AddWithValue("editorId", actor.Id);
        history.Parameters.AddWithValue("previousHash", (object?)previousHash ?? DBNull.Value);
        history.Parameters.AddWithValue("newHash", nextHash);
        await history.ExecuteNonQueryAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<string?> ReadHashAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string agentId, bool lockForUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT password_hash
            FROM crm_agent_credentials
            WHERE lower(agent_id) = lower(@agentId){(lockForUpdate ? " FOR UPDATE" : string.Empty)};
            """, connection, transaction);
        command.Parameters.AddWithValue("agentId", agentId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<DirectoryAccess?> ReadDirectoryAccessAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string agentId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id, role, is_active
            FROM crm_agent_directory
            WHERE lower(id) = lower(@agentId)
            FOR SHARE;
            """, connection, transaction);
        command.Parameters.AddWithValue("agentId", agentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new DirectoryAccess(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2))
            : null;
    }

    private sealed record DirectoryAccess(string Id, string Role, bool IsActive);
}
