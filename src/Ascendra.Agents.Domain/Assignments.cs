using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Ascendra.Agents.Domain;

/// <summary>
/// Cartera manual atribuida a una persona. CLIENTE_UNICO es la identidad de
/// la cuenta; ningún reparto usa nombres para identificar personas.
/// </summary>
public sealed record AssignmentPortfolioRow(
    string ClientId,
    string? Product,
    decimal? Balance,
    string? Dique,
    int SourceRow = 0,
    string? ClientName = null)
{
    public string ProductGroup => AssignmentRules.ProductGroup(Product);
    public string DiqueGroup => AssignmentRules.DiqueGroup(Dique);
}

public sealed record AgentAssignment(
    string ClientId,
    string? Product,
    decimal? Balance,
    string? Dique,
    string ProductGroup,
    string DiqueGroup,
    string? AgentId,
    bool IsActive,
    bool IsPromiseAnchored,
    int? AnchorPromiseId,
    DateTimeOffset UpdatedAt,
    string? ClientName = null,
    bool IsDrip = false,
    DateTimeOffset? DripUploadedAt = null,
    string? HighestDisposition = null,
    DateTimeOffset? RedistributedAt = null)
{
    public bool IsRecentlyRedistributed(DateTimeOffset now) =>
        RedistributedAt is { } at && now >= at && now < at.AddHours(72);
}

public sealed record AssignmentPromiseAnchor(string ClientId, string AgentId, int PromiseId);

public sealed record AssignmentDistributionInput(
    AssignmentPortfolioRow Row,
    string? ExistingAgentId = null,
    AssignmentPromiseAnchor? Anchor = null);

public sealed record AssignmentDecision(
    string ClientId,
    string AgentId,
    bool IsPromiseAnchored,
    int? AnchorPromiseId);

public sealed record AssignmentSummary(
    int AccountCount,
    decimal Balance,
    int PromiseAnchoredCount,
    DateTimeOffset? UpdatedAt);

public sealed record AssignmentOwner(string AgentId, string AgentName);

public enum AssignmentLoadKind
{
    PortfolioReplacement,
    Drip,
    Recalculation
}

/// <summary>
/// Política pura y determinista del reparto. Primero equilibra cada estrato
/// Producto × Dique y, ante empate, el total del agente. Las cuentas sin
/// clasificación participan en SIN CATEGORÍA, por lo que nunca quedan fuera.
/// </summary>
public static class AssignmentRules
{
    public const string Uncategorized = "SIN CATEGORÍA";

    private static readonly IReadOnlySet<string> Products = new HashSet<string>(StringComparer.Ordinal)
    {
        "CONSUMO", "CREDIMAX", "ITALIKA", "REESTRUCTURA", "TOR", "TAZ", "OTROS"
    };

    public static string ProductGroup(string? value)
    {
        var normalized = Normalize(value);
        return Products.Contains(normalized) ? normalized : Uncategorized;
    }

    public static string DiqueGroup(string? value)
    {
        var label = Normalize(value).Replace('-', ' ');
        if (label is "0 A 13" or "0 AL 13") return "0 a 13";
        if (label is "14 A 18" or "14 AL 18") return "14 a 18";
        if (label is "19 A 23" or "19 AL 23") return "19 a 23";
        if (label is "24 A 28" or "24 AL 28") return "24 a 28";
        if (!TryDecimal(value, out var dique)) return Uncategorized;
        return dique switch
        {
            >= 0m and <= 13m => "0 a 13",
            >= 14m and <= 18m => "14 a 18",
            >= 19m and <= 23m => "19 a 23",
            >= 24m and <= 28m => "24 a 28",
            _ => Uncategorized
        };
    }

    public static IReadOnlyList<AssignmentDecision> Distribute(
        IReadOnlyList<AssignmentDistributionInput> inputs,
        IReadOnlyCollection<string> activeAgentIds)
    {
        var agents = activeAgentIds
            .Select(IdentityNormalization.AgentId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        if (agents.Length == 0) throw new InvalidOperationException("No hay agentes activos para repartir la asignación.");

        var totals = agents.ToDictionary(id => id, _ => 0, StringComparer.OrdinalIgnoreCase);
        // El lote nuevo se reparte por rondas: antes de repetir agente, una
        // cuenta debe pasar por cada agente disponible. Así una cartera previa
        // desigual no concentra todo el goteo en los mismos agentes.
        var pendingTotals = agents.ToDictionary(id => id, _ => 0, StringComparer.OrdinalIgnoreCase);
        var strata = agents.ToDictionary(id => id, _ => new Dictionary<string, int>(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);
        var decisions = new List<AssignmentDecision>(inputs.Count);

        // Las cuentas existentes no se mueven en un goteo. También se usan
        // como base para entregar las nuevas a quien esté más por debajo.
        foreach (var input in inputs.Where(item => !string.IsNullOrWhiteSpace(item.ExistingAgentId) && item.Anchor is null))
        {
            var agent = CanonicalAgent(input.ExistingAgentId!, agents);
            if (agent is null) continue;
            Add(agent, input.Row, totals, strata);
        }

        foreach (var input in inputs.Where(item => item.Anchor is not null))
        {
            var agent = CanonicalAgent(input.Anchor!.AgentId, agents);
            if (agent is null) continue;
            // Un anclaje siempre ocupa lugar con quien obtuvo la promesa,
            // incluso cuando el goteo actualizó una fila ya existente.
            Add(agent, input.Row, totals, strata);
            decisions.Add(new AssignmentDecision(input.Row.ClientId, agent, true, input.Anchor.PromiseId));
        }

        var pending = inputs
            .Where(item => string.IsNullOrWhiteSpace(item.ExistingAgentId) && item.Anchor is null)
            .OrderBy(item => item.Row.ProductGroup, StringComparer.Ordinal)
            .ThenBy(item => item.Row.DiqueGroup, StringComparer.Ordinal)
            .ThenBy(item => StableOrder(item.Row.ClientId))
            .ThenBy(item => item.Row.ClientId, StringComparer.Ordinal)
            .ToArray();

        foreach (var input in pending)
        {
            var key = Stratum(input.Row);
            var selected = agents
                .OrderBy(agent => pendingTotals[agent])
                .ThenBy(agent => strata[agent].GetValueOrDefault(key))
                .ThenBy(agent => totals[agent])
                .ThenBy(agent => TieBreak(input.Row.ClientId, agent))
                .ThenBy(agent => agent, StringComparer.Ordinal)
                .First();
            Add(selected, input.Row, totals, strata);
            pendingTotals[selected]++;
            decisions.Add(new AssignmentDecision(input.Row.ClientId, selected, false, null));
        }

        return decisions.OrderBy(item => item.ClientId, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Recalcula sin volver a sortear toda la cartera. Conserva las cuentas de
    /// agentes que siguen activos y sólo redistribuye las de agentes inactivos.
    /// Cuando aparece un agente nuevo, toma cuentas no ancladas de agentes con
    /// exceso hasta acercarse al objetivo, manteniendo el resto en su lugar.
    /// </summary>
    public static IReadOnlyList<AssignmentDecision> Recalculate(
        IReadOnlyList<AssignmentDistributionInput> inputs,
        IReadOnlyCollection<string> activeAgentIds)
    {
        var agents = activeAgentIds
            .Select(IdentityNormalization.AgentId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        if (agents.Length == 0) throw new InvalidOperationException("No hay agentes activos para recalcular la asignación.");

        var decisions = new Dictionary<string, AssignmentDecision>(StringComparer.OrdinalIgnoreCase);
        var inputsByClient = inputs.ToDictionary(item => item.Row.ClientId, StringComparer.OrdinalIgnoreCase);
        var totals = agents.ToDictionary(id => id, _ => 0, StringComparer.OrdinalIgnoreCase);
        var strata = agents.ToDictionary(id => id, _ => new Dictionary<string, int>(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);
        var currentAgents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new List<AssignmentDistributionInput>();

        foreach (var input in inputs.OrderBy(item => item.Row.ClientId, StringComparer.Ordinal))
        {
            var current = CanonicalAgent(input.ExistingAgentId, agents);
            var anchor = input.Anchor is null ? null : CanonicalAgent(input.Anchor.AgentId, agents);
            if (anchor is not null)
            {
                AddDecision(input, anchor, true, input.Anchor!.PromiseId, decisions, totals, strata);
                continue;
            }

            if (current is not null)
            {
                currentAgents.Add(current);
                AddDecision(input, current, false, null, decisions, totals, strata);
                continue;
            }

            pending.Add(input);
        }

        // Las cuentas de agentes dados de baja son las únicas que se reparten
        // libremente; las cuentas vigentes ya quedaron contabilizadas arriba.
        foreach (var input in pending.OrderBy(item => item.Row.ProductGroup, StringComparer.Ordinal)
                                     .ThenBy(item => item.Row.DiqueGroup, StringComparer.Ordinal)
                                     .ThenBy(item => StableOrder(item.Row.ClientId))
                                     .ThenBy(item => item.Row.ClientId, StringComparer.Ordinal))
        {
            var selected = LeastLoadedAgent(input.Row, agents, totals, strata);
            AddDecision(input, selected, false, null, decisions, totals, strata);
        }

        // Un agente nuevo debe recibir una porción real de la cartera, pero
        // sólo se mueven cuentas no ancladas de agentes por encima del objetivo.
        var newAgents = agents.Where(agent => !currentAgents.Contains(agent)).ToArray();
        var target = (int)Math.Ceiling(inputs.Count / (double)agents.Length);
        foreach (var newAgent in newAgents)
        {
            while (totals[newAgent] < target)
            {
                var donor = agents.Where(agent => !agent.Equals(newAgent, StringComparison.OrdinalIgnoreCase)
                                                  && totals[agent] > target
                                                  && decisions.Values.Any(item => item.AgentId.Equals(agent, StringComparison.OrdinalIgnoreCase)
                                                                                  && !item.IsPromiseAnchored))
                    .OrderByDescending(agent => totals[agent])
                    .ThenBy(agent => agent, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (donor is null) break;

                var candidate = decisions.Values
                    .Where(item => item.AgentId.Equals(donor, StringComparison.OrdinalIgnoreCase) && !item.IsPromiseAnchored)
                    .Select(item => inputsByClient[item.ClientId])
                    .OrderBy(input => strata[newAgent].GetValueOrDefault(Stratum(input.Row)))
                    .ThenBy(input => StableOrder(input.Row.ClientId))
                    .ThenBy(input => input.Row.ClientId, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (candidate is null) break;

                var prior = decisions[candidate.Row.ClientId];
                decisions[candidate.Row.ClientId] = prior with { AgentId = newAgent };
                totals[donor]--;
                totals[newAgent]++;
                var key = Stratum(candidate.Row);
                strata[donor][key] = strata[donor].GetValueOrDefault(key) - 1;
                strata[newAgent][key] = strata[newAgent].GetValueOrDefault(key) + 1;
            }
        }

        return decisions.Values.OrderBy(item => item.ClientId, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Mezcla toda la cartera vigente: las cuentas no ancladas se vuelven a
    /// distribuir desde cero entre los agentes activos. Las cuentas con una
    /// promesa vigente conservan al agente que la obtuvo.
    /// </summary>
    public static IReadOnlyList<AssignmentDecision> Mix(
        IReadOnlyList<AssignmentDistributionInput> inputs,
        IReadOnlyCollection<string> activeAgentIds)
    {
        var reset = inputs.Select(input => input with { ExistingAgentId = null }).ToArray();
        return Distribute(reset, activeAgentIds);
    }

    private static void Add(string agent, AssignmentPortfolioRow row, IDictionary<string, int> totals,
        IDictionary<string, Dictionary<string, int>> strata)
    {
        totals[agent]++;
        var key = Stratum(row);
        strata[agent][key] = strata[agent].GetValueOrDefault(key) + 1;
    }

    private static void AddDecision(AssignmentDistributionInput input, string agent, bool anchored, int? promiseId,
        IDictionary<string, AssignmentDecision> decisions, IDictionary<string, int> totals,
        IDictionary<string, Dictionary<string, int>> strata)
    {
        Add(agent, input.Row, totals, strata);
        decisions[input.Row.ClientId] = new AssignmentDecision(input.Row.ClientId, agent, anchored, promiseId);
    }

    private static string LeastLoadedAgent(AssignmentPortfolioRow row, IReadOnlyList<string> agents,
        IReadOnlyDictionary<string, int> totals, IReadOnlyDictionary<string, Dictionary<string, int>> strata) =>
        agents.OrderBy(agent => strata[agent].GetValueOrDefault(Stratum(row)))
            .ThenBy(agent => totals[agent])
            .ThenBy(agent => TieBreak(row.ClientId, agent))
            .ThenBy(agent => agent, StringComparer.Ordinal)
            .First();

    private static string Stratum(AssignmentPortfolioRow row) => $"{row.ProductGroup}|{row.DiqueGroup}";

    private static string? CanonicalAgent(string? candidate, IReadOnlyCollection<string> agents) =>
        string.IsNullOrWhiteSpace(candidate)
            ? null
            : agents.FirstOrDefault(agent => agent.Equals(IdentityNormalization.AgentId(candidate), StringComparison.OrdinalIgnoreCase));

    private static string Normalize(string? value) =>
        IdentityNormalization.Normalize(value ?? string.Empty).ToUpperInvariant();

    private static bool TryDecimal(string? value, out decimal parsed) =>
        decimal.TryParse((value ?? string.Empty).Replace("$", string.Empty).Replace(",", string.Empty),
            NumberStyles.Number | NumberStyles.AllowCurrencySymbol, CultureInfo.InvariantCulture, out parsed)
        || decimal.TryParse(value, NumberStyles.Number | NumberStyles.AllowCurrencySymbol,
            CultureInfo.GetCultureInfo("es-MX"), out parsed);

    private static ulong StableOrder(string value) => BitConverter.ToUInt64(SHA256.HashData(Encoding.UTF8.GetBytes(value)), 0);
    private static ulong TieBreak(string clientId, string agentId) => StableOrder($"{clientId}|{agentId}");
}
