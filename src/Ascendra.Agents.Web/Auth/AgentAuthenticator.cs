using System.Security.Cryptography;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Ascendra.Agents.Web.Domain;
using Ascendra.Agents.Web.Infrastructure;
using Ascendra.Agents.Web.Services;
using Norgerman.Cryptography.Scrypt;
using Microsoft.Extensions.Options;

namespace Ascendra.Agents.Web.Auth;

/// <summary>
/// Valida acceso y sesión contra la fuente de padrón seleccionada.
/// En modo PostgreSQL siempre lee la base para el padrón. Las credenciales
/// administradas en Ascendra tienen prioridad y el secreto del entorno queda
/// como respaldo para cuentas aún no migradas.
/// </summary>
public sealed class AgentAuthenticator(
    ExcelSnapshotStore snapshots,
    AgentDirectoryService directory,
    IOptions<AgentDirectoryOptions> directoryOptions,
    IOptionsMonitor<SecurityOptions> options,
    IHostEnvironment environment,
    ILogger<AgentAuthenticator> logger,
    AgentCredentialService? managedCredentials = null,
    PostgresDatabase? database = null)
{
    public string RegistryVersion => snapshots.Current.Version;

    public async Task<string> StartSessionAsync(AgentUser user, CancellationToken cancellationToken = default)
    {
        var sessionId = Guid.NewGuid();
        if (!directoryOptions.Value.UsePostgres || string.IsNullOrWhiteSpace(user.Id))
            return sessionId.ToString("N");

        if (database is null) return sessionId.ToString("N");

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new Npgsql.NpgsqlCommand("""
            INSERT INTO crm_agent_sessions (agent_id, session_id, started_at, last_checked_at)
            VALUES (@agentId, @sessionId, now(), now())
            ON CONFLICT (agent_id) DO UPDATE SET
                session_id = EXCLUDED.session_id,
                started_at = now(),
                last_checked_at = now();
            """, connection);
        command.Parameters.AddWithValue("agentId", user.Id);
        command.Parameters.AddWithValue("sessionId", sessionId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return sessionId.ToString("N");
    }

    public async Task<bool> IsSessionCurrentAsync(ClaimsPrincipal? principal, CancellationToken cancellationToken = default)
    {
        if (principal is null) return false;

        var username = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(username))
        {
            return false;
        }

        if (CanUseLocalPreview() && username == "preview") return true;

        // Durante el arranque posterior a un despliegue aún no existe el corte
        // en memoria. Conservar la cookie ya validada evita expulsar a todo el
        // equipo por esa ventana transitoria; en cuanto termina la carga se
        // vuelve a comprobar su estado y su rol actuales.
        if (!directoryOptions.Value.UsePostgres && !snapshots.Health.IsReady) return true;

        var users = directoryOptions.Value.UsePostgres
            ? (await directory.GetAsync(cancellationToken)).Users : snapshots.Current.Users;
        var currentUser = users.FirstOrDefault(user =>
            user.IsActive && string.Equals(user.Username, username, StringComparison.Ordinal));
        if (currentUser is null) return false;

        var claimedAgentId = principal.FindFirstValue(AgentClaimTypes.AgentId);
        var claimedRole = principal.FindFirstValue(ClaimTypes.Role);
        if (!string.Equals(currentUser.Id, claimedAgentId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(currentUser.Role, claimedRole, StringComparison.OrdinalIgnoreCase)) return false;

        if (!directoryOptions.Value.UsePostgres) return true;
        var claimedSession = principal.FindFirstValue(AgentClaimTypes.SessionId);
        if (!Guid.TryParse(claimedSession, out var sessionId)) return false;
        if (database is null) return false;

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new Npgsql.NpgsqlCommand("""
            SELECT session_id
            FROM crm_agent_sessions
            WHERE agent_id = @agentId AND session_id = @sessionId;
            """, connection);
        command.Parameters.AddWithValue("agentId", currentUser.Id);
        command.Parameters.AddWithValue("sessionId", sessionId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid currentSession
            && currentSession == sessionId;
    }

    public async Task<AgentUser?> AuthenticateAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        var normalized = TextNormalization.Normalize(username);
        var users = directoryOptions.Value.UsePostgres
            ? (await directory.GetAsync(cancellationToken)).Users : snapshots.Current.Users;
        var user = users.FirstOrDefault(x =>
            x.IsActive && string.Equals(x.Username, normalized, StringComparison.Ordinal));

        if (user is null && CanUseLocalPreview() && normalized == "preview" && password == "preview")
        {
            // La cuenta de vista previa debe reflejar el circuito real de Agentes:
            // Referencias, WhatsApp, Mi recuperación y Mis promesas.
            return new AgentUser("preview", "preview", "Vista local", "Agente", true);
        }

        if (user is null || string.IsNullOrWhiteSpace(password))
        {
            return null;
        }

        if (directoryOptions.Value.UsePostgres && managedCredentials is not null)
        {
            var managedResult = await managedCredentials.VerifyManagedAsync(user.Id, password, cancellationToken);
            if (managedResult is not null) return managedResult.Value ? user : null;
        }

        var raw = Environment.GetEnvironmentVariable(options.CurrentValue.CredentialsEnvironmentVariable) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            logger.LogWarning("No hay credenciales configuradas para el padrón activo.");
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
            if (!document.RootElement.TryGetProperty(user.Username, out var entry))
            {
                // El secreto puede conservar mayúsculas o acentos en sus claves históricas.
                entry = document.RootElement.EnumerateObject()
                    .FirstOrDefault(x => TextNormalization.Normalize(x.Name) == user.Username).Value;
            }
            return entry.ValueKind != JsonValueKind.Undefined && CredentialVerifier.Verify(entry, password)
                ? user
                : null;
        }
        catch (JsonException)
        {
            logger.LogError("El secreto de credenciales no contiene JSON válido.");
            return null;
        }
    }

    private bool CanUseLocalPreview() => environment.IsDevelopment() && options.CurrentValue.AllowLocalPreview;
}

internal static class CredentialVerifier
{
    public static bool VerifyHash(string stored, string candidate) => VerifyWerkzeugHash(stored, candidate);

    public static bool Verify(JsonElement entry, string candidate)
    {
        if (entry.ValueKind == JsonValueKind.String)
        {
            return FixedTimeEquals(entry.GetString(), candidate);
        }
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (entry.TryGetProperty("password", out var password))
        {
            return FixedTimeEquals(password.GetString(), candidate);
        }
        if (!entry.TryGetProperty("password_hash", out var hash))
        {
            return false;
        }
        return VerifyWerkzeugHash(hash.GetString(), candidate);
    }

    private static bool VerifyWerkzeugHash(string? stored, string candidate)
    {
        if (string.IsNullOrWhiteSpace(stored)) return false;
        var pieces = stored.Split('$');
        if (pieces.Length != 3) return false;
        var method = pieces[0].Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (method.Length == 0) return false;
        if (!TryHex(pieces[2], out var expected)) return false;
        var salt = Encoding.UTF8.GetBytes(pieces[1]);

        byte[] actual;
        if (method[0].Equals("scrypt", StringComparison.OrdinalIgnoreCase) && method.Length == 4
            && int.TryParse(method[1], out var n) && int.TryParse(method[2], out var r)
            && int.TryParse(method[3], out var p))
        {
            actual = ScryptUtil.Scrypt(candidate, salt, n, r, p, expected.Length);
        }
        else if (method[0].Equals("pbkdf2", StringComparison.OrdinalIgnoreCase) && method.Length >= 3
            && int.TryParse(method[^1], out var iterations))
        {
            var algorithm = method[1].Equals("sha512", StringComparison.OrdinalIgnoreCase)
                ? HashAlgorithmName.SHA512
                : HashAlgorithmName.SHA256;
            actual = Rfc2898DeriveBytes.Pbkdf2(candidate, salt, iterations, algorithm, expected.Length);
        }
        else
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private static bool FixedTimeEquals(string? left, string right)
    {
        if (left is null) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
    }

    private static bool TryHex(string value, out byte[] bytes)
    {
        try { bytes = Convert.FromHexString(value); return true; }
        catch (FormatException) { bytes = Array.Empty<byte>(); return false; }
    }
}

internal static class ManagedCredentialHasher
{
    private const int Iterations = 310_000;
    private const int DerivedKeyLength = 32;

    public static string Create(string password)
    {
        var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var derived = Rfc2898DeriveBytes.Pbkdf2(password, Encoding.UTF8.GetBytes(salt), Iterations,
            HashAlgorithmName.SHA256, DerivedKeyLength);
        return $"pbkdf2:sha256:{Iterations}${salt}${Convert.ToHexString(derived).ToLowerInvariant()}";
    }
}
