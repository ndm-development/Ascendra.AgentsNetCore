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
    bool IsDrip = false);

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
                .OrderBy(agent => strata[agent].GetValueOrDefault(key))
                .ThenBy(agent => totals[agent])
                .ThenBy(agent => TieBreak(input.Row.ClientId, agent))
                .ThenBy(agent => agent, StringComparer.Ordinal)
                .First();
            Add(selected, input.Row, totals, strata);
            decisions.Add(new AssignmentDecision(input.Row.ClientId, selected, false, null));
        }

        return decisions.OrderBy(item => item.ClientId, StringComparer.Ordinal).ToArray();
    }

    private static void Add(string agent, AssignmentPortfolioRow row, IDictionary<string, int> totals,
        IDictionary<string, Dictionary<string, int>> strata)
    {
        totals[agent]++;
        var key = Stratum(row);
        strata[agent][key] = strata[agent].GetValueOrDefault(key) + 1;
    }

    private static string Stratum(AssignmentPortfolioRow row) => $"{row.ProductGroup}|{row.DiqueGroup}";

    private static string? CanonicalAgent(string candidate, IReadOnlyCollection<string> agents) =>
        agents.FirstOrDefault(agent => agent.Equals(IdentityNormalization.AgentId(candidate), StringComparison.OrdinalIgnoreCase));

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
