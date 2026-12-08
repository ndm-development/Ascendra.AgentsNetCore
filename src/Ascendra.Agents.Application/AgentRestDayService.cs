using Ascendra.Agents.Domain;

namespace Ascendra.Agents.Application;

public interface IAgentRestDayRepository
{
    Task<IReadOnlyList<AgentRestDayAssignment>> ReadAsync(CancellationToken cancellationToken = default);
    Task<AgentRestDayAssignment?> ReadForAgentAsync(string agentId, CancellationToken cancellationToken = default);
    Task<AgentRestDayAssignment> SaveAsync(AgentRestDayAssignment assignment, string editorId,
        long expectedRevision, CancellationToken cancellationToken = default);
    Task RemoveAsync(string agentId, string editorId, long expectedRevision,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Caso de uso para administrar descansos recurrentes. La lectura individual
/// queda lista para el perfil de agente y la agregada para la gráfica futura.
/// </summary>
public sealed class AgentRestDayService(
    IAgentRestDayRepository repository,
    AgentDirectoryService directory)
{
    public async Task<IReadOnlyList<AgentRestDayAssignment>> GetForManagementAsync(
        string editorId, CancellationToken cancellationToken = default)
    {
        await directory.GetForManagementAsync(editorId, cancellationToken);
        return await repository.ReadAsync(cancellationToken);
    }

    public async Task<AgentRestDayAssignment?> GetForAgentAsync(
        string agentId, CancellationToken cancellationToken = default)
    {
        var user = await directory.RequireActiveAsync(agentId, cancellationToken);
        return await repository.ReadForAgentAsync(user.Id, cancellationToken);
    }

    public async Task<AgentRestDayAssignment> SaveForManagementAsync(
        AgentRestDayAssignment assignment, string editorId, CancellationToken cancellationToken = default)
    {
        var directorySnapshot = await directory.GetForManagementAsync(editorId, cancellationToken);
        var normalized = AgentRestDayRules.Validate(assignment);
        var target = directorySnapshot.Directory.FirstOrDefault(person =>
            person.Id.Equals(normalized.AgentId, StringComparison.OrdinalIgnoreCase));
        if (target is not { IsActive: true })
            throw new InvalidOperationException("Sólo se puede asignar descanso a una persona activa.");
        return await repository.SaveAsync(normalized with { AgentId = target.Id }, IdentityNormalization.AgentId(editorId),
            normalized.Revision, cancellationToken);
    }

    public async Task RemoveForManagementAsync(
        string agentId, long expectedRevision, string editorId, CancellationToken cancellationToken = default)
    {
        var directorySnapshot = await directory.GetForManagementAsync(editorId, cancellationToken);
        var normalizedAgentId = IdentityNormalization.AgentId(agentId);
        if (string.IsNullOrWhiteSpace(normalizedAgentId) || expectedRevision <= 0)
            throw new InvalidOperationException("Recarga los descansos antes de retirar la asignación.");
        var target = directorySnapshot.Directory.FirstOrDefault(person =>
            person.Id.Equals(normalizedAgentId, StringComparison.OrdinalIgnoreCase));
        if (target is null) throw new InvalidOperationException("La persona ya no existe en el padrón.");
        await repository.RemoveAsync(target.Id, IdentityNormalization.AgentId(editorId), expectedRevision, cancellationToken);
    }
}
