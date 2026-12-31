using Ascendra.Agents.Domain;

namespace Ascendra.Agents.Application;

public interface IAgentAppearanceRepository
{
    Task<AgentAppearance?> ReadOwnAsync(string actorId, CancellationToken cancellationToken = default);
    Task<AgentAppearance> SaveOwnAsync(string actorId, AppearanceMode mode, bool onlyIfMissing = false,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, AgentAppearance>> ReadForManagementAsync(string actorId,
        CancellationToken cancellationToken = default);
}
