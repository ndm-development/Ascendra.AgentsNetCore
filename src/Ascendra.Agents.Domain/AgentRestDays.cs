namespace Ascendra.Agents.Domain;

/// <summary>
/// Día de descanso recurrente. Los valores siguen la semana ISO para que
/// lunes sea 1 y domingo 7, igual que los futuros reportes semanales.
/// </summary>
public enum AgentRestDay : short
{
    Monday = 1,
    Tuesday = 2,
    Wednesday = 3,
    Thursday = 4,
    Friday = 5,
    Saturday = 6,
    Sunday = 7,
}

/// <summary>
/// Asignación vigente de un descanso semanal. El ID de agente es la llave;
/// nunca se usa el nombre para asociar una asignación.
/// </summary>
public sealed record AgentRestDayAssignment(
    string AgentId,
    AgentRestDay Day,
    long Revision = 0);

public static class AgentRestDayRules
{
    public static readonly IReadOnlyList<AgentRestDay> Days =
    [
        AgentRestDay.Monday, AgentRestDay.Tuesday, AgentRestDay.Wednesday,
        AgentRestDay.Thursday, AgentRestDay.Friday, AgentRestDay.Saturday,
        AgentRestDay.Sunday,
    ];

    public static AgentRestDayAssignment Validate(AgentRestDayAssignment assignment)
    {
        var agentId = IdentityNormalization.AgentId(assignment.AgentId);
        if (string.IsNullOrWhiteSpace(agentId) || agentId.Length > 20)
            throw new InvalidOperationException("Selecciona una persona válida para asignarle descanso.");
        if (!Days.Contains(assignment.Day))
            throw new InvalidOperationException("El día de descanso no es válido.");
        if (assignment.Revision < 0)
            throw new InvalidOperationException("Recarga los descansos antes de guardar.");
        return assignment with { AgentId = agentId };
    }

    public static string Label(AgentRestDay day) => day switch
    {
        AgentRestDay.Monday => "Lunes",
        AgentRestDay.Tuesday => "Martes",
        AgentRestDay.Wednesday => "Miércoles",
        AgentRestDay.Thursday => "Jueves",
        AgentRestDay.Friday => "Viernes",
        AgentRestDay.Saturday => "Sábado",
        AgentRestDay.Sunday => "Domingo",
        _ => throw new InvalidOperationException("El día de descanso no es válido."),
    };
}
