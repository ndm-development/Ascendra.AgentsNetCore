using System.Collections.Concurrent;
using Ascendra.Agents.Domain;

namespace Ascendra.Agents.Application;

public sealed record AssignmentUploadRequest(
    AssignmentLoadKind Kind,
    string FileName,
    string Fingerprint,
    IReadOnlyList<AssignmentPortfolioRow> Rows);

public sealed record AssignmentOperationResult(
    int ActiveAccounts,
    int AssignedAccounts,
    int PromiseAnchoredAccounts,
    int RemovedAccounts,
    bool ReusedUpload = false);

public interface IAssignmentRepository
{
    Task<AssignmentOperationResult> PublishAsync(AssignmentUploadRequest request,
        IReadOnlyCollection<string> activeAgentIds, string actorId, DateOnly today,
        CancellationToken cancellationToken = default);
    Task<AssignmentOperationResult> RecalculateAsync(IReadOnlyCollection<string> activeAgentIds,
        string actorId, DateOnly today, CancellationToken cancellationToken = default);
    Task<AssignmentOperationResult> MixAsync(IReadOnlyCollection<string> activeAgentIds,
        string actorId, DateOnly today, CancellationToken cancellationToken = default);
    Task<AssignmentOperationResult> AnchorPromiseAsync(string clientId, string agentId, int promiseId,
        DateOnly today, CancellationToken cancellationToken = default);
    Task<int> ReconcileWithActivePortfolioAsync(string actorId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AgentAssignment>> ReadForAgentAsync(string agentId,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, AssignmentOwner>> ReadOwnersForClientsAsync(
        IReadOnlyCollection<string> clientIds, CancellationToken cancellationToken = default);
}

/// <summary>
/// Caso de uso de la cartera manual. Autoriza por rol y usa el padrón por ID;
/// la persistencia conserva cada movimiento en su bitácora SQL.
/// </summary>
public sealed class AssignmentService(
    IAssignmentRepository repository,
    AgentDirectoryService directory)
{
    private static readonly TimeSpan AssignmentCacheLifetime = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, CachedAssignment> assignmentCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> assignmentGates = new(StringComparer.OrdinalIgnoreCase);

    public async Task<AssignmentOperationResult> PublishAsync(AssignmentUploadRequest request,
        string editorId, CancellationToken cancellationToken = default)
    {
        assignmentCache.Clear();
        var agents = await ActiveAgentsForManagementAsync(editorId, cancellationToken);
        Validate(request);
        var result = await repository.PublishAsync(request, agents, IdentityNormalization.AgentId(editorId),
            TodayInMexico(), cancellationToken);
        assignmentCache.Clear();
        return result;
    }

    public async Task<AssignmentOperationResult> RecalculateAsync(string editorId,
        CancellationToken cancellationToken = default)
    {
        assignmentCache.Clear();
        var agents = await ActiveAgentsForManagementAsync(editorId, cancellationToken);
        var result = await repository.RecalculateAsync(agents, IdentityNormalization.AgentId(editorId),
            TodayInMexico(), cancellationToken);
        assignmentCache.Clear();
        return result;
    }

    public async Task<AssignmentOperationResult> MixAsync(string editorId,
        CancellationToken cancellationToken = default)
    {
        assignmentCache.Clear();
        var agents = await ActiveAgentsForManagementAsync(editorId, cancellationToken);
        var result = await repository.MixAsync(agents, IdentityNormalization.AgentId(editorId),
            TodayInMexico(), cancellationToken);
        assignmentCache.Clear();
        return result;
    }

    public async Task<AssignmentOperationResult> AnchorPromiseAsync(string clientId, string agentId, int promiseId,
        CancellationToken cancellationToken = default)
    {
        assignmentCache.Clear();
        var user = await directory.RequireActiveAsync(agentId, cancellationToken);
        if (!user.CanViewAssignment) return new AssignmentOperationResult(0, 0, 0, 0);
        var normalizedClient = NormalizeClientId(clientId);
        if (string.IsNullOrWhiteSpace(normalizedClient) || promiseId <= 0)
            return new AssignmentOperationResult(0, 0, 0, 0);
        return await repository.AnchorPromiseAsync(normalizedClient, user.Id, promiseId,
            TodayInMexico(), cancellationToken);
    }

    public async Task<int> ReconcileWithActivePortfolioAsync(string actorId,
        CancellationToken cancellationToken = default)
    {
        assignmentCache.Clear();
        await directory.GetForManagementAsync(actorId, cancellationToken);
        var result = await repository.ReconcileWithActivePortfolioAsync(IdentityNormalization.AgentId(actorId), cancellationToken);
        assignmentCache.Clear();
        return result;
    }

    public async Task<(AssignmentSummary Summary, IReadOnlyList<AgentAssignment> Accounts)> GetForAgentAsync(
        string agentId, CancellationToken cancellationToken = default)
    {
        var normalizedAgentId = IdentityNormalization.AgentId(agentId);
        var gate = assignmentGates.GetOrAdd(normalizedAgentId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var userTask = directory.RequireActiveAsync(normalizedAgentId, cancellationToken);
            if (assignmentCache.TryGetValue(normalizedAgentId, out var cached)
                && cached.ExpiresAt > DateTimeOffset.UtcNow)
            {
                var cachedUser = await userTask;
                if (!cachedUser.CanViewAssignment) throw new InvalidOperationException("Esta cuenta no tiene acceso a la asignación personal.");
                return cached.Value;
            }

            // Ambas lecturas son independientes. Se mantienen en paralelo para
            // que una validación de sesión no retrase la cartera persistida.
            var accountsTask = repository.ReadForAgentAsync(normalizedAgentId, cancellationToken);
            await Task.WhenAll(userTask, accountsTask);

            var user = await userTask;
            if (!user.CanViewAssignment) throw new InvalidOperationException("Esta cuenta no tiene acceso a la asignación personal.");
            var accounts = await accountsTask;
            var value = (new AssignmentSummary(accounts.Count, accounts.Sum(item => item.Balance ?? 0m),
                accounts.Count(item => item.IsPromiseAnchored), accounts.Select(item => (DateTimeOffset?)item.UpdatedAt).Max()), accounts);
            assignmentCache[normalizedAgentId] = new CachedAssignment(value, DateTimeOffset.UtcNow.Add(AssignmentCacheLifetime));
            return value;
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<IReadOnlyDictionary<string, AssignmentOwner>> GetOwnersForClientsAsync(
        IEnumerable<string> clientIds, CancellationToken cancellationToken = default)
    {
        var normalized = clientIds
            .Select(clientId => (clientId ?? string.Empty).Trim().ToUpperInvariant())
            .Where(clientId => !string.IsNullOrWhiteSpace(clientId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return repository.ReadOwnersForClientsAsync(normalized, cancellationToken);
    }

    private async Task<IReadOnlyCollection<string>> ActiveAgentsForManagementAsync(string editorId,
        CancellationToken cancellationToken)
    {
        var snapshot = await directory.GetForManagementAsync(editorId, cancellationToken);
        var agents = snapshot.Users.Where(user => user.CanViewAssignment).Select(user => user.Id).ToArray();
        if (agents.Length == 0) throw new InvalidOperationException("No hay agentes activos para repartir la asignación.");
        return agents;
    }

    private static void Validate(AssignmentUploadRequest request)
    {
        if (request.Kind is not (AssignmentLoadKind.PortfolioReplacement or AssignmentLoadKind.Drip))
            throw new InvalidOperationException("Selecciona una carga de cartera o de goteo.");
        if (request.Rows.Count == 0) throw new InvalidOperationException("El archivo no contiene cuentas para asignar.");
        var duplicates = request.Rows.GroupBy(row => NormalizeClientId(row.ClientId), StringComparer.Ordinal)
            .FirstOrDefault(group => string.IsNullOrWhiteSpace(group.Key) || group.Count() > 1);
        if (duplicates is not null)
            throw new InvalidOperationException("CLIENTE_UNICO debe ser único y no puede venir vacío en la cartera de asignación.");
    }

    private static string NormalizeClientId(string? value) => (value ?? string.Empty).Trim().ToUpperInvariant();

    private static DateOnly TodayInMexico()
    {
        var mexico = TimeZoneInfo.FindSystemTimeZoneById("America/Mexico_City");
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, mexico).DateTime);
    }

    private sealed record CachedAssignment(
        (AssignmentSummary Summary, IReadOnlyList<AgentAssignment> Accounts) Value,
        DateTimeOffset ExpiresAt);
}
