using System.Globalization;
using Ascendra.Agents.Web.Domain;
using Ascendra.Agents.Web.Infrastructure;

namespace Ascendra.Agents.Web.Services;

/// <summary>
/// Consultas y figuras que replican el contrato operativo de Dash. La fuente
/// continúa siendo el mismo corte Excel; ninguna agregación se persiste en UI.
/// </summary>
public sealed class DashboardQueries(ExcelSnapshotStore snapshots, DashboardSession session)
{
    public static readonly string[] Days = ["Lunes", "Martes", "Miércoles", "Jueves", "Viernes", "Sábado", "Domingo"];

    private static readonly (string Label, decimal Threshold, decimal Bonus)[] BonusTiers =
    [
        ("Junior", 20_000m, 500m), ("Élite", 48_000m, 1_200m),
        ("Superior", 60_000m, 1_800m), ("Superior", 70_000m, 2_800m),
        ("Exclusivo", 80_000m, 3_800m), ("Exclusivo", 90_000m, 4_800m),
        ("Luxe", 100_000m, 5_800m), ("Luxe", 110_000m, 6_800m),
        ("Luxe", 120_000m, 7_800m), ("Luxe", 130_000m, 8_800m),
        ("Épico", 140_000m, 9_800m), ("Épico", 150_000m, 10_800m),
        ("Épico", 160_000m, 11_800m), ("Épico", 170_000m, 12_800m),
        ("Legendario", 180_000m, 13_800m), ("Legendario", 190_000m, 14_800m),
        ("Legendario", 200_000m, 15_800m),
    ];

    // El servicio vive durante la sesión del usuario. Conservamos los alcances
    // ya calculados mientras el corte no cambie para no volver a recorrer todos
    // los pagos y promesas al actualizar un filtro o una gráfica.
    private string? _cachedSnapshotVersion;
    private string? _scopeCacheKey;
    private ScopedOperations? _scopeCache;
    private string? _teamScopeCacheKey;
    private ScopedOperations? _teamScopeCache;
    private ScopedOperations? _projectionIndexScope;
    private ProjectionIndex? _projectionIndexCache;
    private readonly Dictionary<(int Week, int TopCount), IReadOnlyList<WeeklyAgentRecoveryRank>> _rankingCache = [];

    private sealed class ProjectionIndex
    {
        public required IReadOnlyDictionary<int, IReadOnlyList<PaymentRecord>> PaymentsByWeek { get; init; }
        public required IReadOnlyDictionary<int, IReadOnlyDictionary<string, decimal>> PaymentTotalsByWeekDay { get; init; }
        public required IReadOnlyDictionary<DateOnly, decimal> DailyPaymentTotals { get; init; }
        public required IReadOnlyDictionary<int, IReadOnlyList<PromiseRecord>> PromisesByWeek { get; init; }
        public required IReadOnlyDictionary<DateOnly, IReadOnlyList<PromiseRecord>> PromisesByDate { get; init; }
        public required IReadOnlyDictionary<int, DateOnly> WeekEnds { get; init; }
        public DateOnly DataAsOf { get; init; }
        public DateOnly HistoryStart { get; init; }
        public DateOnly HistoryEnd { get; init; }
    }

    public static readonly IReadOnlyList<DailyProjectionMetric> DailyProjectionMetrics =
    [
        new("initial", "Monto inicial"),
        new("weekly", "Monto semanal"),
    ];

    public static readonly IReadOnlyList<int> DailyProjectionValidationWindows = [3, 4, 5, 6];
    public const int DailyProjectionDefaultValidationWindow = 4;

    public AgentDataSnapshot Snapshot => snapshots.Current;

    public ScopedOperations Scope()
    {
        var snapshot = Snapshot;
        EnsureSnapshotCaches(snapshot.Version);
        var user = session.User;
        if (user is null) return new ScopedOperations([], [], [], []);

        var cacheKey = $"{user.Id}\u001f{user.Username}\u001f{user.DisplayName}";
        if (_scopeCache is not null && string.Equals(_scopeCacheKey, cacheKey, StringComparison.Ordinal))
        {
            return _scopeCache;
        }

        _scopeCacheKey = cacheKey;
        return _scopeCache = BuildPersonalScope(snapshot, user, snapshot.Promises);
    }

    /// <summary>
    /// Construye el alcance personal sobre una versión enriquecida de las
    /// promesas. La pantalla del agente usa esta sobrecarga cuando Gerencia o
    /// Dirección modificaron un registro en PostgreSQL y el Excel del cruce
    /// todavía conserva la versión anterior.
    /// </summary>
    public ScopedOperations Scope(IReadOnlyList<PromiseRecord> promises)
    {
        var snapshot = Snapshot;
        EnsureSnapshotCaches(snapshot.Version);
        var user = session.User;
        return user is null
            ? new ScopedOperations([], [], [], [])
            : BuildPersonalScope(snapshot, user, promises);
    }

    private static ScopedOperations BuildPersonalScope(
        AgentDataSnapshot snapshot,
        AgentUser user,
        IReadOnlyList<PromiseRecord> promises)
    {

        var aliases = snapshot.AgentDirectory
            .Where(directory => TextNormalization.AgentId(directory.Id)
                .Equals(user.Id, StringComparison.OrdinalIgnoreCase))
            .SelectMany(directory => directory.Aliases)
            .Where(alias => !string.IsNullOrWhiteSpace(alias))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        bool Owns(string sourceAgent, string sourceId) =>
            (!string.IsNullOrWhiteSpace(sourceId) && sourceId == user.Id)
            || (string.IsNullOrWhiteSpace(sourceId)
                && (TextNormalization.AgentNameMatches(sourceAgent, user.DisplayName)
                    || aliases.Any(alias => TextNormalization.AgentNameMatches(sourceAgent, alias))));

        var payments = snapshot.Payments.Where(x => Owns(x.Agent, x.AgentId)).ToArray();
        var ownPromises = promises.Where(x => Owns(x.Agent, x.AgentId)).ToArray();
        var allowedClients = payments.Select(x => x.ClientId).Concat(ownPromises.Select(x => x.ClientId))
            .Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var portfolio = allowedClients
            .Select(clientId => snapshot.PortfolioByClientId.TryGetValue(clientId, out var record) ? record : null)
            .OfType<PortfolioRecord>()
            .ToArray();
        return BuildScope(payments, ownPromises, portfolio);
    }

    /// <summary>
    /// Alcance completo del equipo para la consola de Gerencia y Supervisión.
    /// La página que lo consume exige uno de esos roles; un agente nunca recibe
    /// este alcance aunque intente abrir la ruta de forma directa.
    /// </summary>
    public ScopedOperations TeamScope()
    {
        if (!session.HasFullAccess) return new ScopedOperations([], [], [], []);

        var snapshot = Snapshot;
        EnsureSnapshotCaches(snapshot.Version);
        var cacheKey = session.IsSupervisorView ? "supervisor" : "manager";
        if (_teamScopeCache is not null && string.Equals(_teamScopeCacheKey, cacheKey, StringComparison.Ordinal))
        {
            return _teamScopeCache;
        }

        // El orgánico no pertenece a la cartera de un agente. Supervisión
        // trabaja sólo con la cobranza asignada; Gerencia conserva la vista
        // íntegra para sus revisiones operativas y exportaciones.
        var payments = session.IsSupervisorView
            ? snapshot.Payments
            : snapshot.Payments.Concat(snapshot.OrganicPayments).ToArray();

        _teamScopeCacheKey = cacheKey;
        return _teamScopeCache = BuildScope(payments, snapshot.Promises, snapshot.Portfolio);
    }

    /// <summary>Aplica el buscador de cliente que comparten Mi recuperación y Mis promesas.</summary>
    public ScopedOperations FilterByClient(ScopedOperations scope, string? clientQuery)
    {
        if (string.IsNullOrWhiteSpace(clientQuery)) return scope;
        var query = clientQuery.Trim();
        var payments = scope.Payments.Where(x => x.ClientId.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        var promises = scope.Promises.Where(x => x.ClientId.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        var allowed = payments.Select(x => x.ClientId).Concat(promises.Select(x => x.ClientId))
            .Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return BuildScope(payments, promises, scope.Portfolio.Where(x => allowed.Contains(x.ClientId)).ToArray());
    }

    public int CurrentWeek(ScopedOperations scope)
    {
        if (scope.Weeks.Count == 0) return 0;
        var currentDate = OperationalClock.Date(DateTimeOffset.UtcNow);
        var currentIsoWeek = ISOWeek.GetWeekOfYear(currentDate.ToDateTime(TimeOnly.MinValue));
        return scope.Weeks.Where(week => week <= currentIsoWeek).DefaultIfEmpty(scope.Weeks[^1]).Last();
    }

    public IReadOnlyList<string> AgentNames(ScopedOperations scope) => scope.Payments.Select(x => x.Agent)
        .Concat(scope.Promises.Select(x => x.Agent))
        .Where(x => !string.IsNullOrWhiteSpace(x))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public IReadOnlyList<string> PaymentConcepts(ScopedOperations scope) => scope.Payments
        .Select(PaymentConceptLabel)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public ScopedOperations FilterPaymentConcepts(ScopedOperations scope, IEnumerable<string>? concepts)
    {
        var selected = concepts?
            .Where(concept => !string.IsNullOrWhiteSpace(concept))
            .Select(concept => concept.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected is null || selected.Count == 0) return scope;

        return scope with
        {
            Payments = scope.Payments
                .Where(payment => selected.Contains(PaymentConceptLabel(payment)))
                .ToArray(),
        };
    }

    public static string PaymentConceptLabel(PaymentRecord payment) =>
        string.IsNullOrWhiteSpace(payment.Concept) ? "Sin concepto" : payment.Concept.Trim();

    public IReadOnlyList<string> PromiseTypes(ScopedOperations scope) => scope.Promises.Select(x => x.Type)
        .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase).ToArray();

    public IReadOnlyList<string> PromiseStatuses(ScopedOperations scope) => scope.Promises.Select(x => x.Status)
        .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Etiqueta operativa para interfaz; el valor original de Excel se conserva para filtros y exportaciones.</summary>
    public static string PromiseStatusLabel(string? status) => TextNormalization.Normalize(status) switch
    {
        "duplicada" => "Duplicada",
        "robada" => "Robada",
        "activa" or "cumplida" or "cumplido" => "Pagada",
        "incumplida" => "No pagó",
        "no validada" => "No validada",
        "vigente" or "pendiente de pago" or "esperando pago" => "Esperando pago",
        _ => string.IsNullOrWhiteSpace(status) ? "Sin estatus" : status.Trim(),
    };

    public ScopedOperations FilterAgentStatus(ScopedOperations scope, string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return scope;
        var activeByAgent = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool IsActive(string agentId, string agentName)
        {
            var cacheKey = $"{TextNormalization.AgentId(agentId)}\u001f{TextNormalization.Normalize(agentName)}";
            if (activeByAgent.TryGetValue(cacheKey, out var isActive)) return isActive;

            var normalizedId = TextNormalization.AgentId(agentId);
            var direct = Snapshot.AgentDirectory.FirstOrDefault(directory =>
                !string.IsNullOrWhiteSpace(normalizedId)
                && directory.Id.Equals(normalizedId, StringComparison.OrdinalIgnoreCase));
            if (direct is not null)
            {
                activeByAgent[cacheKey] = direct.IsActive;
                return direct.IsActive;
            }

            var candidates = Snapshot.AgentDirectory
                .Where(directory => directory.Aliases.Any(alias => TextNormalization.AgentNameMatches(agentName, alias)))
                .Select(directory => directory.Id)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            isActive = candidates.Length == 1
                && Snapshot.AgentDirectory.First(directory => directory.Id.Equals(candidates[0], StringComparison.OrdinalIgnoreCase)).IsActive;
            activeByAgent[cacheKey] = isActive;
            return isActive;
        }
        var wantActive = status.Equals("Activo", StringComparison.OrdinalIgnoreCase);
        var payments = scope.Payments.Where(x => IsActive(x.AgentId, x.Agent) == wantActive).ToArray();
        var promises = scope.Promises.Where(x => IsActive(x.AgentId, x.Agent) == wantActive).ToArray();
        return BuildScope(payments, promises, scope.Portfolio);
    }

    /// <summary>
    /// Consulta referencias y agrega un resumen estrictamente limitado de la
    /// última promesa del cliente. El detalle de promesas continúa restringido
    /// al agente propietario en las pantallas operativas.
    /// </summary>
    public IReadOnlyList<ReferenceLookupResult> FindContacts(string query, bool byPhone)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        var snapshot = Snapshot;
        IReadOnlyList<ContactRecord> contacts;
        if (byPhone)
        {
            var phone = OperationalProcessingRules.Phone(query);
            if (!snapshot.ContactsByPhone.TryGetValue(phone, out var phoneContacts)) return [];
            contacts = phoneContacts
                .Select(contact => contact.ClientId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .SelectMany(clientId => snapshot.ContactsByClientId.TryGetValue(clientId, out var clientContacts)
                    ? clientContacts
                    : [])
                .OrderBy(contact => contact.ClientId)
                .ToArray();
        }
        else
        {
            var id = query.Trim();
            if (snapshot.ContactsByClientId.TryGetValue(id, out var clientContacts))
                contacts = clientContacts;
            else if (snapshot.PortfolioByClientId.TryGetValue(id, out var client))
                // Ficha de consulta únicamente. No agrega un teléfono ni una relación al cliente.
                contacts = [new ContactRecord(client.ClientId, "", "", "", client.ClientName,
                    client.Product, client.TotalBalance, client.Status, "Cartera")];
            else return [];
        }

        return contacts.Select(contact =>
        {
            snapshot.LatestPromiseByClientId.TryGetValue(contact.ClientId, out var promise);
            return new ReferenceLookupResult(
                contact,
                promise?.Agent ?? string.Empty,
                promise?.Status ?? string.Empty);
        }).ToArray();
    }

    public IReadOnlyList<ContactRecord> FindWhatsAppCandidates(string phone)
    {
        var normalizedPhone = TextNormalization.Phone(phone);
        if (!Snapshot.ContactsByPhone.TryGetValue(normalizedPhone, out var contacts)) return [];
        return contacts
        .GroupBy(x => x.ClientId, StringComparer.OrdinalIgnoreCase)
        .Select(group => group.OrderByDescending(x => x.Status.Equals("Activo", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(x => !string.IsNullOrWhiteSpace(x.ClientName)).First())
        .OrderBy(x => x.ClientName).ToArray();
    }

    public string GreetingForWeek(int week)
    {
        var scope = Scope();
        var current = scope.Payments.Where(x => x.Week == week && x.Recovery > 0m).Sum(x => x.Recovery);
        var today = OperationalClock.Date(DateTimeOffset.UtcNow);
        var elapsed = week == ISOWeek.GetWeekOfYear(today.ToDateTime(TimeOnly.MinValue)) ? (int)today.DayOfWeek : 7;
        if (elapsed == 0) elapsed = 7;
        var name = session.ShortName;
        if (current >= 6_000m * elapsed) return $"Buen ritmo, {name}. Sigue asi!.";
        if (current >= 5_000m * elapsed) return $"{name}, vas avanzando, pero aún puedes dar un paso más.";
        return $"{name}, todavía puedes corregir el rumbo: acelera tu cobranza.";
    }

    public WeeklyPulse WeeklyPulse(ScopedOperations scope, int week)
    {
        var payments = scope.Payments.Where(x => x.Week == week && x.Recovery > 0m).ToArray();
        var recovery = payments.Sum(x => x.Recovery);
        var currentIndex = Array.FindLastIndex(BonusTiers, tier => recovery >= tier.Threshold);
        var nextIndex = Array.FindIndex(BonusTiers, tier => recovery < tier.Threshold);
        var current = currentIndex >= 0 ? BonusTiers[currentIndex] : ((string Label, decimal Threshold, decimal Bonus)?)null;
        var next = nextIndex >= 0 ? BonusTiers[nextIndex] : ((string Label, decimal Threshold, decimal Bonus)?)null;
        var start = current?.Threshold ?? 0m;
        var progress = next is null ? 1d : next.Value.Threshold == start ? 0d : Math.Clamp((double)((recovery - start) / (next.Value.Threshold - start)), 0d, 1d);
        return new WeeklyPulse(
            recovery,
            payments.Length,
            payments.Select(x => x.ClientId).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            current?.Label ?? "En camino a Junior",
            current?.Bonus ?? 0m,
            next is null ? null : Math.Max(next.Value.Threshold - recovery, 0m),
            next?.Label ?? "Nivel máximo",
            next?.Bonus,
            progress);
    }

    /// <summary>
    /// Ranking compacto de cobranza del equipo activo. Se lee del corte completo
    /// para comparar al equipo, pero entrega exclusivamente el total semanal
    /// agregado por agente; nunca se reutiliza para abrir pagos ajenos.
    /// </summary>
    public IReadOnlyList<WeeklyAgentRecoveryRank> WeeklyAgentRecoveryRanking(int week, int topCount = 4)
    {
        if (week <= 0) return [];

        var snapshot = Snapshot;
        EnsureSnapshotCaches(snapshot.Version);
        var cacheKey = (week, Math.Max(1, topCount));
        if (_rankingCache.TryGetValue(cacheKey, out var cached)) return cached;

        var roster = ActiveRankingRoster();
        if (roster.Count == 0) return [];

        var payments = snapshot.Payments
            .Where(payment => payment.Week == week && payment.Recovery > 0m)
            .ToArray();

        var ranked = roster
            .Select(agent => new
            {
                agent.DisplayName,
                agent.IsCurrentUser,
                Recovery = payments
                    .Where(payment => PaymentBelongsTo(payment, agent))
                    .Sum(payment => payment.Recovery),
            })
            // Los agentes sin cobranza no ocupan espacio, salvo la persona que
            // abrió la pantalla: siempre debe poder reconocer su posición.
            .Where(agent => agent.Recovery > 0m || agent.IsCurrentUser)
            .OrderByDescending(agent => agent.Recovery)
            .ThenBy(agent => agent.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select((agent, index) => new WeeklyAgentRecoveryRank(
                index + 1,
                agent.DisplayName,
                agent.Recovery,
                agent.IsCurrentUser))
            .ToArray();

        if (ranked.Length == 0) return [];

        var visible = ranked.Take(Math.Max(1, topCount)).ToList();
        var current = ranked.FirstOrDefault(agent => agent.IsCurrentUser);
        if (current is not null && !visible.Any(agent => agent.IsCurrentUser))
        {
            // Conserva el Top 4 y agrega la fila personal al final si quedó fuera.
            visible.Add(current);
        }
        return _rankingCache[cacheKey] = visible;
    }

    private void EnsureSnapshotCaches(string version)
    {
        if (string.Equals(_cachedSnapshotVersion, version, StringComparison.Ordinal)) return;
        _cachedSnapshotVersion = version;
        _scopeCacheKey = null;
        _scopeCache = null;
        _teamScopeCacheKey = null;
        _teamScopeCache = null;
        _rankingCache.Clear();
    }

    private IReadOnlyList<RankingAgent> ActiveRankingRoster()
    {
        var currentUser = session.User;
        var agents = new Dictionary<string, RankingAgent>(StringComparer.OrdinalIgnoreCase);

        // El historial completo permanece disponible para reconciliar nombres,
        // pero el ranking sólo debe mostrar a los agentes actualmente activos.
        foreach (var directory in Snapshot.AgentDirectory.Where(directory => directory.IsActive
            && directory.Role.Equals("Agente", StringComparison.OrdinalIgnoreCase)))
        {
            var id = TextNormalization.AgentId(directory.Id);
            var fullName = directory.DisplayName;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(fullName)) continue;
            agents.TryAdd(id, new RankingAgent(
                id,
                fullName,
                CompactAgentName(fullName),
                IsCurrentAgent(id, fullName, currentUser)));
        }

        // Si el archivo de agentes activos está pendiente, el padrón de acceso
        // conserva el ranking funcional con los agentes habilitados.
        if (agents.Count == 0)
        {
            foreach (var user in Snapshot.Users.Where(user => user.IsActive && user.IsAgent))
            {
                if (string.IsNullOrWhiteSpace(user.Id) || string.IsNullOrWhiteSpace(user.DisplayName)) continue;
                agents.TryAdd(user.Id, new RankingAgent(
                    user.Id,
                    user.DisplayName,
                    CompactAgentName(user.DisplayName),
                    IsCurrentAgent(user.Id, user.DisplayName, currentUser)));
            }
        }

        // Asegura el highlight incluso si el usuario recién se habilitó y aún no
        // aparece en el archivo de agentes activos del corte.
        if (currentUser?.CanUsePersonalDashboard == true && !string.IsNullOrWhiteSpace(currentUser.Id) && !agents.ContainsKey(currentUser.Id))
        {
            agents[currentUser.Id] = new RankingAgent(
                currentUser.Id,
                currentUser.DisplayName,
                CompactAgentName(currentUser.DisplayName),
                true);
        }

        return agents.Values.ToArray();
    }

    private static bool PaymentBelongsTo(PaymentRecord payment, RankingAgent agent) =>
        (!string.IsNullOrWhiteSpace(payment.AgentId) &&
            string.Equals(payment.AgentId, agent.Id, StringComparison.OrdinalIgnoreCase)) ||
        (string.IsNullOrWhiteSpace(payment.AgentId) &&
            TextNormalization.AgentNameMatches(payment.Agent, agent.MatchName));

    private static bool IsCurrentAgent(string agentId, string agentName, AgentUser? currentUser) =>
        currentUser?.CanUsePersonalDashboard == true &&
        (string.Equals(agentId, currentUser.Id, StringComparison.OrdinalIgnoreCase) ||
            TextNormalization.AgentNameMatches(agentName, currentUser.DisplayName));

    private static string CompactAgentName(string value)
    {
        var tokens = value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return "Agente";

        var culture = CultureInfo.GetCultureInfo("es-MX");
        var firstName = culture.TextInfo.ToTitleCase(tokens[0].ToLower(culture));
        return tokens.Length == 1
            ? firstName
            : $"{firstName} {char.ToUpper(tokens[^1][0], culture)}.";
    }

    private static string CompactAgentName(string firstName, string paternalSurname)
    {
        var nameTokens = firstName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var surname = paternalSurname.Trim().FirstOrDefault(char.IsLetter);
        if (nameTokens.Length == 0) return "Agente";

        var culture = CultureInfo.GetCultureInfo("es-MX");
        var displayName = culture.TextInfo.ToTitleCase(nameTokens[0].ToLower(culture));
        return surname == default
            ? displayName
            : $"{displayName} {char.ToUpper(surname, culture)}.";
    }

    private sealed record RankingAgent(string Id, string MatchName, string DisplayName, bool IsCurrentUser);

    public PromiseComplianceSummary PersonalPromiseSummary(ScopedOperations scope, int week)
        => PersonalPromiseSummary(scope.Promises, week);

    public PromiseComplianceSummary PersonalPromiseSummary(IEnumerable<PromiseRecord> promises, int week)
    {
        var records = promises.Where(x => PromiseWeek(x) == week).ToArray();
        var active = records.Count(x => IsStatus(x.Status, "activa", "cumplida", "cumplido"));
        var open = records.Count(x => IsStatus(x.Status, "vigente"));
        var failed = records.Count(x => IsStatus(x.Status, "incumplida"));
        var stolen = records.Count(x => IsStatus(x.Status, "robada"));
        var duplicate = records.Count(x => IsStatus(x.Status, "duplicada"));
        var eligible = active + open + failed;
        var focus = failed == 1 ? "Tienes una promesa sin pago que requiere atención."
            : failed > 1 ? $"Tienes {failed:N0} promesas sin pago que requieren atención."
            : open == 1 ? "Tienes una promesa en espera de pago."
            : open > 1 ? $"Tienes {open:N0} promesas en espera de pago."
            : active > 0 ? "Todas tus promesas elegibles están pagadas."
            : "Aún no hay promesas elegibles en este corte.";
        return new PromiseComplianceSummary(eligible == 0 ? null : (decimal)active / eligible, active, open, failed, stolen, duplicate, eligible, focus);
    }

    public IReadOnlyList<MetricCard> RecoveryCards(ScopedOperations scope, int week)
    {
        var payments = scope.Payments.Where(x => x.Week == week && x.Recovery > 0m).ToArray();
        var recovery = payments.Sum(x => x.Recovery);
        var clients = payments.Select(x => x.ClientId).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Count();
        var summary = PersonalPromiseSummary(scope, week);
        return [
            new("Cobranza semanal", Currency(recovery), $"{payments.Length:N0} pagos · {clients:N0} cuentas", "positive"),
            new("Cumplimiento", summary.Rate is null ? "—" : summary.Rate.Value.ToString("P0", CultureInfo.GetCultureInfo("es-MX")), $"{summary.Active:N0} pagadas de {summary.Eligible:N0} elegibles", summary.Eligible == 0 ? "neutral" : "accent"),
            new("Esperando pago", $"{summary.Open:N0}", "En seguimiento esta semana", "warning"),
            new("No pagó", $"{summary.Failed:N0}", "Requieren atención", "danger"),
        ];
    }

    public IReadOnlyList<PromiseRecord> FilterPromises(
        ScopedOperations scope, string? id, string? client, string? agent, string? type,
        string? status, DateOnly? promiseStart, DateOnly? promiseEnd, DateOnly? createdStart, DateOnly? createdEnd,
        int? week = null)
    {
        IEnumerable<PromiseRecord> query = scope.Promises;
        if (week is not null) query = query.Where(x => PromiseWeek(x) == week);
        if (!string.IsNullOrWhiteSpace(id)) query = query.Where(x => x.Id.Contains(id.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(client)) query = query.Where(x => x.ClientId.Contains(client.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(agent)) query = query.Where(x => x.Agent.Equals(agent, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(type)) query = query.Where(x => x.Type.Equals(type, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(x => x.Status.Equals(status, StringComparison.OrdinalIgnoreCase));
        if (promiseStart is not null) query = query.Where(x => x.PromiseDate is not null && x.PromiseDate >= promiseStart);
        if (promiseEnd is not null) query = query.Where(x => x.PromiseDate is not null && x.PromiseDate <= promiseEnd);
        if (createdStart is not null) query = query.Where(x => x.CreatedOn is not null && x.CreatedOn >= createdStart);
        if (createdEnd is not null) query = query.Where(x => x.CreatedOn is not null && x.CreatedOn <= createdEnd);
        return query.OrderByDescending(x => x.PromiseDate).ThenByDescending(x => x.CreatedOn).Take(600).ToArray();
    }

    /// <summary>Filtra los grupos de estatus que se muestran en el resumen personal de promesas.</summary>
    public static IEnumerable<PromiseRecord> FilterPromiseStatusGroup(IEnumerable<PromiseRecord> records, string? group)
    {
        return TextNormalization.Normalize(group) switch
        {
            "activa" => records.Where(record => IsChartStatus(record.Status, "activa")),
            "vigente" => records.Where(record => IsChartStatus(record.Status, "vigente")),
            "incumplida" => records.Where(record => IsChartStatus(record.Status, "incumplida")),
            "robada" => records.Where(record => IsChartStatus(record.Status, "robada")),
            "duplicada" => records.Where(record => IsChartStatus(record.Status, "duplicada")),
            "elegible" => records.Where(record => IsChartStatus(record.Status, "activa")
                || IsChartStatus(record.Status, "vigente")
                || IsChartStatus(record.Status, "incumplida")),
            _ => records,
        };
    }

    public ChartModel DailyRecoveryChart(ScopedOperations scope, int week, bool personal)
    {
        var payments = scope.Payments.Where(x => x.Week == week && x.Recovery > 0m).ToArray();
        var values = Days.Select(day => payments.Where(x => x.Day.Equals(day, StringComparison.OrdinalIgnoreCase)).Sum(x => x.Recovery)).ToArray();
        var counts = Days.Select(day => payments.Count(x => x.Day.Equals(day, StringComparison.OrdinalIgnoreCase))).ToArray();
        var colors = values.Select(RecoveryColor).ToArray();
        return new ChartModel(
        [new
        {
            type = "bar", x = Days, y = values, text = values.Select(value => value == 0 ? "" : MoneyLabel(value)).ToArray(),
            textposition = "outside", textangle = 0, cliponaxis = false, textfont = new { color = "#111827", size = 12 },
            marker = new { color = colors, line = new { color = "rgba(255,255,255,.62)", width = 1 }, cornerradius = 8 },
            customdata = counts.Select(x => new[] { x }).ToArray(),
            hovertemplate = "<b>%{x}</b><br><b>Recuperación:</b> $%{y:,.2f}<br><b>Pagos:</b> %{customdata[0]}<extra></extra>",
        }],
        BaseLayout(
            personal ? $"Mi recuperación por día · Semana {week}" : $"Cobranza diaria · Semana {week}",
            "Recuperación", 338, 56),
        Config());
    }

    public ChartModel PromiseStatusChart(ScopedOperations scope, int week)
        => PromiseStatusChart(scope.Promises, week);

    public ChartModel PromiseStatusChart(IEnumerable<PromiseRecord> promises, int week)
    {
        var records = promises.ToArray();
        var statuses = new[]
        {
            (Key: "vigente", Label: PromiseStatusLabel("vigente"), Color: "rgba(68, 139, 232, .93)", Border: "rgba(142, 190, 255, .92)"),
            (Key: "activa", Label: PromiseStatusLabel("activa"), Color: "rgba(45, 163, 119, .93)", Border: "rgba(143, 226, 193, .92)"),
            (Key: "incumplida", Label: PromiseStatusLabel("incumplida"), Color: "rgba(206, 78, 92, .93)", Border: "rgba(255, 174, 183, .92)"),
            (Key: "robada", Label: PromiseStatusLabel("robada"), Color: "rgba(218, 135, 55, .93)", Border: "rgba(255, 199, 128, .92)"),
            (Key: "duplicada", Label: PromiseStatusLabel("duplicada"), Color: "rgba(124, 87, 194, .93)", Border: "rgba(190, 166, 244, .92)"),
        };
        var series = statuses.Select(status => (object)new
        {
            type = "bar", name = status.Label, x = Days,
            y = Days.Select(day => records.Count(x => PromiseWeek(x) == week && DayName(x.PromiseDate) == day && IsChartStatus(x.Status, status.Key))).ToArray(),
            text = Days.Select(day => records.Count(x => PromiseWeek(x) == week && DayName(x.PromiseDate) == day && IsChartStatus(x.Status, status.Key))).Select(x => x == 0 ? "" : x.ToString(CultureInfo.InvariantCulture)).ToArray(),
            texttemplate = "%{text}", textangle = 0, textposition = "inside", insidetextanchor = "middle", textfont = new { color = "#ffffff", size = 12 },
            marker = new { color = status.Color, line = new { color = status.Border, width = 1 }, cornerradius = 6 },
            hovertemplate = $"<b>%{{x}}</b><br><b>{status.Label}:</b> %{{y}}<extra></extra>",
        }).ToArray();
        return new ChartModel(series, BaseLayout($"Mis promesas por día · Semana {week}", "Promesas", 364, 56, "stack"), Config());
    }

    /// <summary>Devuelve las promesas del mismo día y estatus de una barra personal.</summary>
    public IReadOnlyList<PromiseRecord> PromiseChartDetail(
        ScopedOperations scope, int week, string? day, string? chartStatus)
        => PromiseChartDetail(scope.Promises, week, day, chartStatus);

    public IReadOnlyList<PromiseRecord> PromiseChartDetail(
        IEnumerable<PromiseRecord> promises, int week, string? day, string? chartStatus)
    {
        if (!Days.Contains(day ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(chartStatus)) return [];

        return promises
            .Where(x => PromiseWeek(x) == week
                && DayName(x.PromiseDate).Equals(day, StringComparison.OrdinalIgnoreCase)
                && IsChartStatus(x.Status, chartStatus))
            .OrderByDescending(x => x.PromiseDate)
            .ThenByDescending(x => x.CreatedOn)
            .Take(600)
            .ToArray();
    }

    /// <summary>Pagos descargables de la semana seleccionada para el usuario autenticado.</summary>
    public IReadOnlyList<PaymentRecord> WeeklyPaymentExport(ScopedOperations scope, int week) => scope.Payments
        .Where(x => x.Week == week && x.Recovery > 0m)
        .OrderBy(x => x.ReceivedOn)
        .ThenBy(x => x.ClientId, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public IReadOnlyList<CollectionMatrixRow> CollectionMatrix(ScopedOperations scope, int week, string? status)
    {
        var directory = Snapshot.AgentDirectory
            .Where(agent => agent.Role.Equals("Agente", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var byAlias = directory.SelectMany(agent => agent.Aliases.Select(alias => (Alias: TextNormalization.Normalize(alias), Agent: agent)))
            .Where(item => item.Alias.Length > 0)
            .GroupBy(item => item.Alias, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Agent, StringComparer.OrdinalIgnoreCase);
        var agents = new Dictionary<string, (string Name, string Id, bool IsActive)>(StringComparer.OrdinalIgnoreCase);

        foreach (var agent in directory)
            agents[TextNormalization.AgentId(agent.Id)] = (agent.DisplayName, agent.Id, agent.IsActive);

        var weeklyPayments = scope.Payments.Where(payment => payment.Week == week && payment.Recovery > 0m).ToArray();
        foreach (var payment in weeklyPayments)
        {
            var id = TextNormalization.AgentId(payment.AgentId);
            if (id.Length == 0 && byAlias.TryGetValue(TextNormalization.Normalize(payment.Agent), out var aliasAgent))
                id = TextNormalization.AgentId(aliasAgent.Id);
            if (id.Length == 0) id = TextNormalization.Normalize(payment.Agent);
            if (id.Length == 0) id = "sin-agente";
            if (agents.ContainsKey(id)) continue;
            agents[id] = (string.IsNullOrWhiteSpace(payment.Agent) ? "Sin agente" : payment.Agent.Trim(), payment.AgentId, true);
        }

        var totalsByAgent = weeklyPayments
            .GroupBy(payment => CollectionAgentKey(payment, byAlias), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => Days.Select(day => group
                .Where(payment => CollectionPaymentDay(payment).Equals(day, StringComparison.OrdinalIgnoreCase))
                .Sum(payment => payment.Recovery)).ToArray(), StringComparer.OrdinalIgnoreCase);

        var rows = agents
            .Select(pair =>
            {
                var values = totalsByAgent.TryGetValue(pair.Key, out var totals) ? totals : new decimal[Days.Length];
                return new CollectionMatrixRow(pair.Key, pair.Value.Name, pair.Value.Id, pair.Value.IsActive, values);
            })
            .Where(row => status switch
            {
                "active" => row.IsActive,
                "inactive" => !row.IsActive,
                _ => true,
            })
            .OrderByDescending(row => row.Total)
            .ThenBy(row => row.Agent, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return rows;
    }

    public static decimal[] CollectionWeeklyTotals(IReadOnlyList<CollectionWeeklyMatrixRow> rows, int weekCount)
        => Enumerable.Range(0, weekCount).Select(index => rows.Sum(row => row.Values[index])).ToArray();

    public IReadOnlyList<CollectionWeeklyMatrixRow> CollectionWeeklyMatrix(ScopedOperations scope, IReadOnlyList<int> weeks, string? status)
    {
        var selectedWeeks = weeks.Distinct().Order().ToArray();
        if (selectedWeeks.Length == 0) return [];
        var directory = Snapshot.AgentDirectory
            .Where(agent => agent.Role.Equals("Agente", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var byAlias = directory.SelectMany(agent => agent.Aliases.Select(alias => (Alias: TextNormalization.Normalize(alias), Agent: agent)))
            .Where(item => item.Alias.Length > 0)
            .GroupBy(item => item.Alias, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Agent, StringComparer.OrdinalIgnoreCase);
        var agents = directory.ToDictionary(agent => TextNormalization.AgentId(agent.Id), agent => (agent.DisplayName, agent.Id, agent.IsActive), StringComparer.OrdinalIgnoreCase);
        var payments = scope.Payments.Where(payment => payment.Recovery > 0m && payment.Week.HasValue && selectedWeeks.Contains(payment.Week.Value)).ToArray();
        foreach (var payment in payments)
        {
            var key = CollectionAgentKey(payment, byAlias);
            if (!agents.ContainsKey(key)) agents[key] = (string.IsNullOrWhiteSpace(payment.Agent) ? "Sin agente" : payment.Agent.Trim(), payment.AgentId, true);
        }
        var valuesByAgent = payments.GroupBy(payment => CollectionAgentKey(payment, byAlias), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => selectedWeeks.Select(week => group.Where(payment => payment.Week == week).Sum(payment => payment.Recovery)).ToArray(), StringComparer.OrdinalIgnoreCase);
        return agents.Select(pair => new CollectionWeeklyMatrixRow(
                pair.Key, pair.Value.DisplayName, pair.Value.Id, pair.Value.IsActive, selectedWeeks,
                valuesByAgent.TryGetValue(pair.Key, out var values) ? values : new decimal[selectedWeeks.Length]))
            .Where(row => status switch { "active" => row.IsActive, "inactive" => !row.IsActive, _ => true })
            .OrderByDescending(row => row.Total)
            .ThenBy(row => row.Agent, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<PaymentRecord> CollectionPaymentDetail(ScopedOperations scope, int week, string agentKey, string day)
    {
        var directory = Snapshot.AgentDirectory
            .Where(agent => agent.Role.Equals("Agente", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var byAlias = directory.SelectMany(agent => agent.Aliases.Select(alias => (Alias: TextNormalization.Normalize(alias), Agent: agent)))
            .Where(item => item.Alias.Length > 0)
            .GroupBy(item => item.Alias, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Agent, StringComparer.OrdinalIgnoreCase);
        return scope.Payments
            .Where(payment => payment.Week == week && payment.Recovery > 0m
                && CollectionAgentKey(payment, byAlias).Equals(agentKey, StringComparison.OrdinalIgnoreCase)
                && CollectionPaymentDay(payment).Equals(day, StringComparison.OrdinalIgnoreCase))
            .OrderBy(payment => payment.ReceivedOn)
            .ThenBy(payment => payment.ClientId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string CollectionAgentKey(PaymentRecord payment, IReadOnlyDictionary<string, AgentDirectoryRecord> byAlias)
    {
        var id = TextNormalization.AgentId(payment.AgentId);
        if (id.Length > 0) return id;
        if (byAlias.TryGetValue(TextNormalization.Normalize(payment.Agent), out var agent))
            return TextNormalization.AgentId(agent.Id);
        return TextNormalization.Normalize(payment.Agent) switch { { Length: > 0 } value => value, _ => "sin-agente" };
    }

    private static string CollectionPaymentDay(PaymentRecord payment) =>
        !string.IsNullOrWhiteSpace(payment.Day) ? payment.Day : DayName(payment.ReceivedOn);

    /// <summary>
    /// Pagos históricos de un cliente para la vista personal. El alcance sigue
    /// siendo el del agente autenticado; sólo se omite el filtro de semana.
    /// </summary>
    public static IReadOnlyList<PaymentRecord> PaymentHistoryExport(ScopedOperations scope) => scope.Payments
        .Where(x => x.Recovery > 0m)
        .OrderBy(x => x.ReceivedOn)
        .ThenBy(x => x.ClientId, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    /// <summary>
    /// Promesas descargables de la selección actual. El scope recibido es
    /// personal, así que nunca incorpora promesas de otros gestores.
    /// </summary>
    public IReadOnlyList<PromiseRecord> PromiseExport(
        ScopedOperations scope, int week, string? status, string? metric, string? day, string? chartStatus)
    {
        IEnumerable<PromiseRecord> records = scope.Promises.Where(x => PromiseWeek(x) == week);
        if (!string.IsNullOrWhiteSpace(status))
            records = records.Where(x => x.Status.Equals(status, StringComparison.OrdinalIgnoreCase));
        records = FilterPromiseStatusGroup(records, metric);
        if (Days.Contains(day ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(chartStatus))
        {
            records = records.Where(x => DayName(x.PromiseDate).Equals(day, StringComparison.OrdinalIgnoreCase)
                && IsChartStatus(x.Status, chartStatus));
        }
        return records
            .OrderByDescending(x => x.PromiseDate)
            .ThenByDescending(x => x.CreatedOn)
            .ThenBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string? PromiseChartStatusKey(string? traceName) =>
        TextNormalization.Normalize(traceName) switch
        {
            "esperando pago" or "vigentes" => "vigente",
            "pagada" or "activas" => "activa",
            "no pago" or "incumplidas" => "incumplida",
            "robada" or "robadas" => "robada",
            "duplicada" or "duplicadas" => "duplicada",
            _ => null,
        };

    public static string PromiseChartStatusLabel(string? chartStatus) => chartStatus switch
    {
        "vigente" => PromiseStatusLabel("vigente"),
        "activa" => PromiseStatusLabel("activa"),
        "incumplida" => PromiseStatusLabel("incumplida"),
        "robada" => PromiseStatusLabel("robada"),
        "duplicada" => PromiseStatusLabel("duplicada"),
        "elegible" => "elegibles",
        _ => "seleccionadas",
    };

    public ChartModel TeamPromiseComplianceChart(ScopedOperations scope, int week, string? selectedAgent = null)
    {
        var records = scope.Promises.Where(x => PromiseWeek(x) == week && !string.IsNullOrWhiteSpace(x.Agent)
            && IsStatus(x.Status, "vigente", "activa", "cumplida", "cumplido", "incumplida"));
        if (!string.IsNullOrWhiteSpace(selectedAgent)) records = records.Where(x => x.Agent.Equals(selectedAgent, StringComparison.OrdinalIgnoreCase));
        var rows = records.GroupBy(x => x.Agent).Select(group =>
        {
            var daily = Days.Select(day => group.Where(x => DayName(x.PromiseDate) == day).ToArray()).ToArray();
            var dayRates = daily.Select(CalculateCompliance).ToArray();
            var all = group.ToArray();
            var weeklyRate = CalculateCompliance(all);
            // Plotly interpreta un null como celda sin dato. Es preferible a NaN,
            // que puede romper la serialización JSON de un componente interactivo.
            return new { Agent = group.Key, Rates = dayRates.Append(weeklyRate).ToArray(), Labels = dayRates.Append(weeklyRate).Select(Percent).ToArray(), Details = daily.Select(ComplianceDetail).Append(ComplianceDetail(all)).ToArray(), SortRate = weeklyRate ?? -1d, Eligible = all.Length };
        }).OrderByDescending(x => x.SortRate).ThenByDescending(x => x.Eligible).ThenBy(x => x.Agent, StringComparer.OrdinalIgnoreCase).ToArray();

        if (rows.Length == 0) return EmptyChart($"Cumplimiento de promesas · Semana {week}", "No hay promesas elegibles para esta semana.");
        return new ChartModel(
        [new
        {
            type = "heatmap", z = rows.Select(x => x.Rates).ToArray(), x = Days.Concat(["Prom. semanal"]).ToArray(), y = rows.Select(x => x.Agent).ToArray(),
            customdata = rows.Select(x => x.Details).ToArray(), text = rows.Select(x => x.Labels).ToArray(), texttemplate = "%{text}", textfont = new { size = 12 },
            colorscale = new object[][] { [0d, "rgba(244,249,255,.45)"], [.2d, "rgba(184,215,240,.58)"], [.48d, "rgba(105,171,217,.72)"], [.74d, "rgba(43,123,191,.88)"], [1d, "rgba(12,62,133,.98)"] },
            zmin = 0d, zmax = 1d, xgap = 3, ygap = 3, hoverongaps = false, colorbar = new { title = "Cumplimiento", tickformat = ".0%", thickness = 12 },
            hovertemplate = "<b>Agente:</b> %{y}<br><b>Periodo:</b> %{x}<br><b>Cumplimiento:</b> %{z:.1%}<br>Pagadas: %{customdata[0]}<br>Esperando pago: %{customdata[1]}<br>No pagó: %{customdata[2]}<br>Total elegible: %{customdata[3]}<extra></extra>",
        }],
        HeatmapLayout($"Cumplimiento de promesas · Semana {week}<br><sup>Pagadas ÷ (Esperando pago + Pagadas + No pagó). Robada y Duplicada se excluyen.</sup>", rows.Length), Config());
    }

    public ChartModel TeamDailyRecoveryChart(ScopedOperations scope, int week, string? selectedAgent = null) => RecoveryMatrix(scope, week, Days, "Día", "Recuperación diaria por agente", selectedAgent);

    public ChartModel TeamProductRecoveryChart(ScopedOperations scope, int week, string? selectedAgent = null)
    {
        var products = scope.Payments.Where(x => x.Week == week && !string.IsNullOrWhiteSpace(x.Product)).Select(x => x.Product).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return RecoveryMatrix(scope, week, products, "Producto", "Recuperación por agente y producto", selectedAgent);
    }

    public ChartModel TeamWeeklyRecoveryChart(ScopedOperations scope, IReadOnlyList<int>? selectedWeeks, string? selectedAgent = null)
    {
        var weeks = (selectedWeeks is { Count: > 0 } ? selectedWeeks : scope.Weeks).Distinct().Order().ToArray();
        var payments = scope.Payments.Where(x => weeks.Contains(x.Week ?? -1));
        if (!string.IsNullOrWhiteSpace(selectedAgent)) payments = payments.Where(x => x.Agent.Equals(selectedAgent, StringComparison.OrdinalIgnoreCase));
        var rows = payments.GroupBy(x => string.IsNullOrWhiteSpace(x.Agent) ? "Sin agente" : x.Agent).Select(group => new { Agent = group.Key, Values = weeks.Select(week => group.Where(x => x.Week == week).Sum(x => x.Recovery)).ToArray() }).OrderByDescending(x => x.Values.Sum()).ThenBy(x => x.Agent, StringComparer.OrdinalIgnoreCase).ToArray();
        if (rows.Length == 0) return EmptyChart("Comparativo semanal por agente", "No hay cobranza de agentes para comparar.");
        var values = rows.Select(x => x.Values.Select(value => (double)value).ToArray()).ToArray();
        return new ChartModel(
        [new { type = "heatmap", z = values, x = weeks.Select(x => $"Semana {x}").ToArray(), y = rows.Select(x => x.Agent).ToArray(), text = rows.Select(x => x.Values.Select(MoneyLabel).ToArray()).ToArray(), texttemplate = "%{text}", colorscale = "Blues", xgap = 4, ygap = 4, zmin = 0d, zmax = Math.Max(values.SelectMany(x => x).DefaultIfEmpty(0d).Max(), 1d), colorbar = new { title = "Cobranza", thickness = 10 }, hovertemplate = "<b>Agente:</b> %{y}<br><b>%{x}</b><br>Cobranza: $%{z:,.2f}<extra></extra>" }],
        HeatmapLayout("Comparativo semanal por agente", rows.Length), Config());
    }

    /// <summary>
    /// Replica el escenario diario del dashboard Python. La proyección usa
    /// semanas cerradas, la mediana del mismo día y un ajuste por la promesa
    /// objetivo ponderado por el cumplimiento resuelto.
    /// </summary>
    public (DailyProjectionContext Context, DailyProjectionValidation Validation) DailyProjection(
        ScopedOperations scope,
        DateOnly targetDate,
        IReadOnlyList<int>? selectedWeeks,
        string? metricKey,
        int validationWindow = DailyProjectionDefaultValidationWindow)
    {
        var index = ProjectionIndexFor(scope);
        var validation = DailyProjectionBacktest(scope, metricKey, validationWindow, targetDate, index);
        var context = BuildDailyProjectionContext(scope, selectedWeeks, targetDate, metricKey, validation, index);
        return (context, validation);
    }

    public IReadOnlyList<int> DefaultDailyProjectionWeeks(ScopedOperations scope, DateOnly targetDate)
    {
        var index = ProjectionIndexFor(scope);
        return CompletedProjectionWeeks(index, index.PaymentsByWeek.Keys, targetDate).TakeLast(8).ToArray();
    }

    private ProjectionIndex ProjectionIndexFor(ScopedOperations scope)
    {
        if (_projectionIndexCache is not null && ReferenceEquals(_projectionIndexScope, scope)) return _projectionIndexCache;
        _projectionIndexScope = scope;
        return _projectionIndexCache = BuildProjectionIndex(scope);
    }

    public ChartModel DailyProjectionChart(DailyProjectionContext context)
    {
        if (context.SelectedWeeks.Count == 0)
            return EmptyChart("Proyección diaria", "Selecciona semanas cerradas de referencia.");

        var fig = new List<object>();
        var targetPosition = Array.IndexOf(Days, context.TargetDay);
        var useViolin = context.SelectedWeeks.Count >= 8;
        for (var position = 0; position < Days.Length; position++)
        {
            var day = Days[position];
            var values = context.HistoricalCollectionsByDay.TryGetValue(day, out var daily)
                ? daily
                : Array.Empty<decimal>();
            var target = string.Equals(day, context.TargetDay, StringComparison.OrdinalIgnoreCase);
            var lineColor = target ? "#0a84ff" : "rgba(83,111,151,.55)";
            var fillColor = target ? "rgba(10,132,255,.22)" : "rgba(83,111,151,.09)";
            var pointColor = target ? "rgba(10,132,255,.86)" : "rgba(83,111,151,.58)";
            var x = Enumerable.Repeat((double)position, values.Count).ToArray();
            var y = values.Select(value => (double)value).ToArray();
            var hover = $"<b>{day}</b><br>Cobranza histórica: $%{{y:,.2f}}<extra></extra>";
            fig.Add(useViolin
                ? new
                {
                    type = "violin", x, y, name = day, showlegend = false, points = "all", jitter = .22,
                    pointpos = 0, line = new { color = lineColor }, fillcolor = fillColor,
                    box = new { visible = true }, meanline = new { visible = true }, hovertemplate = hover,
                }
                : new
                {
                    type = "box", x, y, name = day, showlegend = false, boxpoints = "all", jitter = .24,
                    pointpos = 0, line = new { color = lineColor, width = 2 }, fillcolor = fillColor,
                    marker = new { color = pointColor, size = 7, opacity = .78 }, hovertemplate = hover,
                });
        }

        fig.Add(new
        {
            type = "scatter", x = new[] { targetPosition - .075 }, y = new[] { (double)context.Projection },
            mode = "markers", showlegend = false, hoverinfo = "skip",
            marker = new { symbol = "circle", size = 28, color = "rgba(10,132,255,.13)", line = new { color = "rgba(10,132,255,.22)", width = 1 } },
        });
        fig.Add(new
        {
            type = "scatter", x = new[] { targetPosition - .075 }, y = new[] { (double)context.Projection },
            name = "Proyección operativa", mode = "markers",
            marker = new { symbol = "diamond", size = 16, color = "#0a84ff", line = new { color = "#ffffff", width = 2.4 } },
            hovertemplate = $"<b>Proyección operativa</b><br>{context.TargetDay}: $%{{y:,.2f}}<extra></extra>",
        });
        fig.Add(new
        {
            type = "scatter", x = new[] { targetPosition + .075 }, y = new[] { (double)context.TargetAmount },
            name = "Promesa objetivo", mode = "markers",
            marker = new { symbol = "circle-open", size = 15, color = "#8b5cf6", line = new { width = 3 } },
            hovertemplate = $"<b>Promesa objetivo</b><br>{context.TargetDay}: $%{{y:,.2f}}<extra></extra>",
        });

        var weeksLabel = string.Join(", ", context.SelectedWeeks);
        var shapes = targetPosition >= 0
            ? new[] { new { type = "rect", x0 = targetPosition - .43, x1 = targetPosition + .43, y0 = 0d, y1 = 1d, xref = "x", yref = "paper", line = new { width = 1, color = "rgba(10,132,255,.15)" }, fillcolor = "rgba(10,132,255,.07)", layer = "below" } }
            : Array.Empty<object>();
        var layout = new
        {
            title = new { text = $"Distribución histórica · Semanas {weeksLabel}", x = .5, xanchor = "center" },
            height = 520, margin = new { l = 86, r = 46, t = 96, b = 78 },
            paper_bgcolor = "rgba(0,0,0,0)", plot_bgcolor = "rgba(0,0,0,0)", font = new { color = "#1e3a5f" },
            boxmode = "group", shapes,
            legend = new { orientation = "h", yanchor = "bottom", y = 1.02, xanchor = "center", x = .5 },
            xaxis = new { title = (string?)null, tickmode = "array", tickvals = Enumerable.Range(0, Days.Length).ToArray(), ticktext = Days, range = new[] { -.55, Days.Length - .45 }, fixedrange = true },
            yaxis = new { title = "Cobranza recibida", tickprefix = "$", separatethousands = true, rangemode = "tozero" },
            annotations = new[] { new { text = $"Distribución: {(useViolin ? "violín" : "caja y puntos")} · {context.SelectedWeeks.Count} semanas", xref = "paper", yref = "paper", x = .01, y = 1.12, showarrow = false, font = new { size = 11, color = "#718096" }, align = "left" } },
        };
        return new ChartModel(fig.ToArray(), layout, Config());
    }

    public ChartModel DailyValidationChart(DailyProjectionValidation validation)
    {
        if (validation.Points.Count == 0)
            return EmptyChart("Validación histórica", "Aún no hay días cerrados suficientes para validar el modelo.");

        var points = validation.Points.TakeLast(14).ToArray();
        var labels = points.Select(point => point.Date.ToString("dd/MM", CultureInfo.GetCultureInfo("es-MX"))).ToArray();
        var lower = points.Select(point => (double)Math.Max(0m, point.Projection + validation.ResidualP10)).ToArray();
        var upper = points.Select((point, index) => Math.Max(lower[index], (double)(point.Projection + validation.ResidualP90))).ToArray();
        var projection = points.Select(point => (double)point.Projection).ToArray();
        var actual = points.Select(point => (double)point.Actual).ToArray();
        var customData = points.Select(point => new object[] { (double)point.Error, (double)point.AbsoluteError }).ToArray();
        var data = new object[]
        {
            new { type = "scatter", x = labels, y = upper, mode = "lines", name = "Banda empírica 80%", line = new { width = 0, color = "rgba(139,92,246,0)" }, hoverinfo = "skip", showlegend = false },
            new { type = "scatter", x = labels, y = lower, mode = "lines", name = "Banda empírica 80%", line = new { width = 0, color = "rgba(139,92,246,0)" }, fill = "tonexty", fillcolor = "rgba(139,92,246,.11)", hoverinfo = "skip" },
            new { type = "scatter", x = labels, y = actual, mode = "lines+markers", name = "Cobranza real", line = new { color = "#0a84ff", width = 3 }, marker = new { size = 7, color = "#0a84ff" }, hovertemplate = "<b>%{x}</b><br>Cobranza real: $%{y:,.2f}<extra></extra>" },
            new { type = "scatter", x = labels, y = projection, mode = "lines+markers", name = "Proyección", line = new { color = "#8b5cf6", width = 2.5, dash = "dot" }, marker = new { size = 6, color = "#8b5cf6" }, customdata = customData, hovertemplate = "<b>%{x}</b><br>Proyección: $%{y:,.2f}<br>Error: $%{customdata[0]:,.2f}<br>Error absoluto: $%{customdata[1]:,.2f}<extra></extra>" },
        };
        var layout = new
        {
            title = new { text = $"Estimado contra cobranza real · últimos {points.Length} días", x = .015, xanchor = "left" },
            height = 365, margin = new { l = 72, r = 30, t = 62, b = 58 }, paper_bgcolor = "rgba(0,0,0,0)", plot_bgcolor = "rgba(0,0,0,0)",
            legend = new { orientation = "h", yanchor = "bottom", y = 1.03, xanchor = "right", x = 1d }, hovermode = "x unified",
            yaxis = new { title = "Cobranza", tickprefix = "$", separatethousands = true, rangemode = "tozero" }, xaxis = new { title = (string?)null, type = "category", fixedrange = true },
        };
        return new ChartModel(data, layout, Config());
    }

    public string DailyProjectionMethod(DailyProjectionContext context, DailyProjectionValidation validation)
    {
        var references = context.SelectedWeeks.Count == 0 ? "ninguna" : string.Join(", ", context.SelectedWeeks);
        var exclusion = context.ExcludedWeeks.Count == 0
            ? string.Empty
            : $" Se excluyeron las semanas {string.Join(", ", context.ExcludedWeeks)} porque aún no estaban cerradas.";
        var calibration = validation.UsesCalibration
            ? $" Se añadió una corrección por sesgo de {Currency(validation.NextBiasCorrection)} porque redujo el WAPE histórico."
            : " La corrección por sesgo no se activó porque no redujo el WAPE histórico.";
        return $"Semanas cerradas: {references}. La base es la mediana de cobranza del mismo día; la diferencia entre la promesa objetivo ({context.MetricLabel.ToLowerInvariant()}) y la mediana prometida se pondera por el cumplimiento resuelto. Vigentes no entran al denominador; Robadas y Duplicadas se excluyen.{calibration}{exclusion}";
    }

    public string DailyProjectionCutoffLabel(ScopedOperations scope, DateOnly targetDate)
    {
        var cutoff = ProjectionCutoff(scope, targetDate);
        return cutoff.ToString("HH:mm", CultureInfo.GetCultureInfo("es-MX"));
    }

    private DailyProjectionContext BuildDailyProjectionContext(
        ScopedOperations scope,
        IReadOnlyList<int>? selectedWeeks,
        DateOnly targetDate,
        string? metricKey,
        DailyProjectionValidation? validation,
        ProjectionIndex index)
    {
        var metric = DailyProjectionMetrics.FirstOrDefault(x => x.Key.Equals(metricKey ?? "initial", StringComparison.OrdinalIgnoreCase)) ?? DailyProjectionMetrics[0];
        var availableWeeks = index.PaymentsByWeek.Keys.ToArray();
        var requested = (selectedWeeks is { Count: > 0 } ? selectedWeeks : CompletedProjectionWeeks(index, index.PaymentsByWeek.Keys, targetDate).TakeLast(8))
            .Where(availableWeeks.Contains).Distinct().Order().ToArray();
        var completed = CompletedProjectionWeeks(index, requested, targetDate).ToArray();
        var excluded = requested.Except(completed).Order().ToArray();
        var targetDay = DayName(targetDate);
        var collectionsByDay = Days.ToDictionary(
            day => day,
            day => (IReadOnlyList<decimal>)completed.Select(week => index.PaymentTotalsByWeekDay.TryGetValue(week, out var totals) && totals.TryGetValue(day, out var total) ? total : 0m).ToArray(),
            StringComparer.OrdinalIgnoreCase);
        var historicalCollections = collectionsByDay[targetDay];
        var cutoff = ProjectionCutoff(scope, targetDate);
        var historicalPromises = completed
            .SelectMany(week => index.PromisesByWeek.GetValueOrDefault(week, Array.Empty<PromiseRecord>()))
            .Where(promise => !IsExcludedProjectionStatus(promise.Status) && PromiseCreatedBefore(promise, cutoff))
            .ToArray();
        var sameDayPromises = historicalPromises.Where(promise => DayName(promise.PromiseDate).Equals(targetDay, StringComparison.OrdinalIgnoreCase)).ToArray();
        var historicalPromised = completed.Select(week => sameDayPromises
            .Where(promise => PromiseWeek(promise) == week)
            .Sum(promise => PromiseAmount(promise, metric.Key))).ToArray();
        var targetAmount = index.PromisesByDate.GetValueOrDefault(targetDate, Array.Empty<PromiseRecord>())
            .Where(promise => !IsExcludedProjectionStatus(promise.Status) && PromiseCreatedBefore(promise, cutoff))
            .Sum(promise => PromiseAmount(promise, metric.Key));
        var resolved = sameDayPromises.Where(promise => IsResolvedProjectionStatus(promise.Status)).ToArray();
        var paid = resolved.Count(promise => IsPaidProjectionStatus(promise.Status));
        var successRate = resolved.Length == 0 ? null : (double?)paid / resolved.Length;
        var resolvedAmount = resolved.Sum(promise => PromiseAmount(promise, metric.Key));
        var paidAmount = resolved.Where(promise => IsPaidProjectionStatus(promise.Status)).Sum(promise => PromiseAmount(promise, metric.Key));
        var amountSuccessRate = resolvedAmount == 0m ? null : (double?)((double)paidAmount / (double)resolvedAmount);
        var collectionMedian = Median(historicalCollections);
        var promisedMedian = Median(historicalPromised);
        var adjustment = (targetAmount - promisedMedian) * (decimal)(successRate ?? 0d);
        var baseProjection = Math.Max(0m, collectionMedian + adjustment);
        var biasCorrection = validation?.UsesCalibration == true ? validation.NextBiasCorrection : 0m;
        var projection = Math.Max(0m, baseProjection + biasCorrection);
        return new DailyProjectionContext(
            metric.Key, metric.Label, targetDate, targetDay, requested, completed, excluded, collectionsByDay,
            targetAmount, collectionMedian, Quantile(historicalCollections, .25), Quantile(historicalCollections, .75),
            promisedMedian, resolved.Length, resolved.Count(promise => IsFailedProjectionStatus(promise.Status)),
            resolved.Length == 0 ? null : 1d - (successRate ?? 0d), amountSuccessRate,
            baseProjection, biasCorrection, projection, validation?.UsesCalibration == true ? "Modelo calibrado" : "Modelo base");
    }

    private DailyProjectionValidation DailyProjectionBacktest(
        ScopedOperations scope,
        string? metricKey,
        int referenceWindow,
        DateOnly beforeDate,
        ProjectionIndex index)
    {
        if (!DailyProjectionValidationWindows.Contains(referenceWindow)) referenceWindow = DailyProjectionDefaultValidationWindow;
        var today = OperationalClock.Date(DateTimeOffset.UtcNow);
        if (index.DailyPaymentTotals.Count == 0) return EmptyDailyProjectionValidation(referenceWindow);
        var historyEnd = index.HistoryEnd;
        if (today.AddDays(-1) < historyEnd) historyEnd = today.AddDays(-1);
        if (beforeDate.AddDays(-1) < historyEnd) historyEnd = beforeDate.AddDays(-1);
        var historyStart = index.HistoryStart;
        if (historyEnd < historyStart) return EmptyDailyProjectionValidation(referenceWindow);
        var rows = new List<DailyProjectionValidationPoint>();
        for (var date = historyStart; date <= historyEnd; date = date.AddDays(1))
        {
            var references = CompletedProjectionWeeks(index, index.PaymentsByWeek.Keys, date).TakeLast(referenceWindow).ToArray();
            if (references.Length < referenceWindow) continue;
            var context = BuildDailyProjectionContext(scope, references, date, metricKey, null, index);
            if (context.SelectedWeeks.Count < referenceWindow) continue;
            var actual = index.DailyPaymentTotals.GetValueOrDefault(date);
            rows.Add(new DailyProjectionValidationPoint(date, actual, context.BaseProjection, 0m, context.BaseProjection, context.BaseProjection, context.BaseProjection - actual, Math.Abs(context.BaseProjection - actual)));
        }
        if (rows.Count == 0) return EmptyDailyProjectionValidation(referenceWindow);

        var residuals = rows.Select(row => row.Actual - row.BaseProjection).ToArray();
        var calibratedRows = new List<DailyProjectionValidationPoint>(rows.Count);
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var prior = residuals.Take(rowIndex).TakeLast(14).ToArray();
            var correction = prior.Length >= 8 ? Median(prior) : 0m;
            var calibrated = Math.Max(0m, rows[rowIndex].BaseProjection + correction);
            calibratedRows.Add(rows[rowIndex] with { BiasCorrection = correction, CalibratedProjection = calibrated });
        }
        var baseWape = Wape(calibratedRows.Select(row => row.BaseProjection), calibratedRows.Select(row => row.Actual));
        var calibratedWape = Wape(calibratedRows.Select(row => row.CalibratedProjection), calibratedRows.Select(row => row.Actual));
        // El desplazamiento de una fila y min_periods=8 hacen válida la
        // primera corrección en el noveno día del histórico.
        var calibrationDays = Math.Max(0, calibratedRows.Count - 8);
        var useCalibration = calibrationDays >= 8 && calibratedWape < baseWape;
        var finalRows = calibratedRows.Select(row =>
        {
            var projection = useCalibration ? row.CalibratedProjection : row.BaseProjection;
            var error = projection - row.Actual;
            return row with { Projection = projection, Error = error, AbsoluteError = Math.Abs(error) };
        }).ToArray();
        var finalResiduals = finalRows.Select(row => row.Actual - row.Projection).ToArray();
        var nextBias = useCalibration && finalRows.Length >= 8 ? Median(residuals.TakeLast(14).ToArray()) : 0m;
        return new DailyProjectionValidation(
            finalRows, referenceWindow, finalRows.Length,
            finalRows.Length == 0 ? 0m : finalRows.Average(row => row.AbsoluteError),
            Wape(finalRows.Select(row => row.Projection), finalRows.Select(row => row.Actual)),
            finalRows.Length == 0 ? 0m : finalRows.Average(row => row.Error),
            Quantile(finalResiduals, .10), Quantile(finalResiduals, .90), baseWape, calibratedWape,
            calibrationDays, nextBias, useCalibration, useCalibration ? "Modelo calibrado" : "Modelo base");
    }

    private static DailyProjectionValidation EmptyDailyProjectionValidation(int window) =>
        new([], window, 0, 0m, 0d, 0m, 0m, 0m, 0d, 0d, 0, 0m, false, "Modelo base");

    private static ProjectionIndex BuildProjectionIndex(ScopedOperations scope)
    {
        var datedPayments = scope.Payments.Where(payment => payment.ReceivedOn.HasValue).ToArray();
        var paymentsByWeek = scope.Payments
            .Where(payment => payment.Week.HasValue)
            .GroupBy(payment => payment.Week!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<PaymentRecord>)group.ToArray());
        var totalsByWeekDay = paymentsByWeek.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyDictionary<string, decimal>)pair.Value
                .GroupBy(ProjectionPaymentDay, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Sum(payment => payment.Recovery), StringComparer.OrdinalIgnoreCase));
        var dailyTotals = datedPayments
            .GroupBy(payment => payment.ReceivedOn!.Value)
            .ToDictionary(group => group.Key, group => group.Sum(payment => payment.Recovery));
        var promisesByWeek = scope.Promises
            .Select(promise => (Promise: promise, Week: PromiseWeek(promise)))
            .Where(item => item.Week.HasValue)
            .GroupBy(item => item.Week!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<PromiseRecord>)group.Select(item => item.Promise).ToArray());
        var promisesByDate = scope.Promises
            .Where(promise => promise.PromiseDate.HasValue)
            .GroupBy(promise => promise.PromiseDate!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<PromiseRecord>)group.ToArray());
        var weekEnds = paymentsByWeek.ToDictionary(pair => pair.Key, pair =>
        {
            var firstDate = pair.Value.Where(payment => payment.ReceivedOn.HasValue).Select(payment => payment.ReceivedOn!.Value).Order().FirstOrDefault();
            if (firstDate == default) return DateOnly.MinValue;
            var mondayIndex = ((int)firstDate.DayOfWeek + 6) % 7;
            return firstDate.AddDays(6 - mondayIndex);
        });
        var dataAsOf = datedPayments.Select(payment => payment.ReceivedOn!.Value).DefaultIfEmpty(DateOnly.MinValue).Max();
        return new ProjectionIndex
        {
            PaymentsByWeek = paymentsByWeek,
            PaymentTotalsByWeekDay = totalsByWeekDay,
            DailyPaymentTotals = dailyTotals,
            PromisesByWeek = promisesByWeek,
            PromisesByDate = promisesByDate,
            WeekEnds = weekEnds,
            DataAsOf = dataAsOf,
            HistoryStart = datedPayments.Select(payment => payment.ReceivedOn!.Value).DefaultIfEmpty(DateOnly.MinValue).Min(),
            HistoryEnd = dataAsOf,
        };
    }

    private static IEnumerable<int> CompletedProjectionWeeks(
        ProjectionIndex index,
        IEnumerable<int> requestedWeeks,
        DateOnly target)
    {
        foreach (var week in requestedWeeks.Distinct().Order())
        {
            if (index.WeekEnds.TryGetValue(week, out var weekEnd) && weekEnd != DateOnly.MinValue && weekEnd < target && weekEnd <= index.DataAsOf)
                yield return week;
        }
    }

    private static DateTime ProjectionCutoff(ScopedOperations scope, DateOnly target)
    {
        var now = OperationalClock.LocalDateTime(DateTimeOffset.UtcNow);
        if (target >= OperationalClock.Date(DateTimeOffset.UtcNow)) return now;
        var latestTime = scope.Promises.Where(promise => promise.SourceCreatedAt.HasValue).Select(promise => promise.SourceCreatedAt!.Value.TimeOfDay).DefaultIfEmpty(new TimeSpan(23, 59, 59)).Max();
        return target.ToDateTime(TimeOnly.MinValue).Add(latestTime);
    }

    private static bool PromiseCreatedBefore(PromiseRecord promise, DateTime cutoff) => promise.SourceCreatedAt.HasValue
        ? promise.SourceCreatedAt.Value <= cutoff
        : promise.CreatedOn.HasValue && promise.CreatedOn.Value <= DateOnly.FromDateTime(cutoff);

    private static bool IsExcludedProjectionStatus(string status) => IsStatus(status, "duplicada", "robada");
    private static bool IsResolvedProjectionStatus(string status) => IsStatus(status, "activa", "incumplida");
    private static bool IsPaidProjectionStatus(string status) => IsStatus(status, "activa");
    private static bool IsFailedProjectionStatus(string status) => IsStatus(status, "incumplida");
    private static string ProjectionPaymentDay(PaymentRecord payment) => !string.IsNullOrWhiteSpace(payment.Day) ? payment.Day : DayName(payment.ReceivedOn);
    private static decimal PromiseAmount(PromiseRecord promise, string metricKey) => metricKey.Equals("weekly", StringComparison.OrdinalIgnoreCase) ? promise.WeeklyAmount : promise.InitialAmount;
    private static double Wape(IEnumerable<decimal> predictions, IEnumerable<decimal> actuals)
    {
        var predicted = predictions.ToArray();
        var observed = actuals.ToArray();
        var total = observed.Sum();
        return total == 0m ? 0d : (double)predicted.Zip(observed, (estimate, actual) => Math.Abs(estimate - actual)).Sum() / (double)total;
    }
    private static decimal Median(IEnumerable<decimal> values) => Quantile(values, .5);
    private static decimal Quantile(IEnumerable<decimal> values, double quantile)
    {
        var ordered = values.Order().ToArray();
        if (ordered.Length == 0) return 0m;
        var position = (ordered.Length - 1) * quantile;
        var lower = (int)Math.Floor(position);
        var upper = (int)Math.Ceiling(position);
        if (lower == upper) return ordered[lower];
        var fraction = (decimal)(position - lower);
        return ordered[lower] + (ordered[upper] - ordered[lower]) * fraction;
    }

    private ChartModel RecoveryMatrix(ScopedOperations scope, int week, IReadOnlyList<string> dimensions, string dimensionLabel, string title, string? selectedAgent)
    {
        var payments = scope.Payments.Where(x => x.Week == week);
        if (!string.IsNullOrWhiteSpace(selectedAgent)) payments = payments.Where(x => x.Agent.Equals(selectedAgent, StringComparison.OrdinalIgnoreCase));
        var rows = payments.GroupBy(x => string.IsNullOrWhiteSpace(x.Agent) ? "Sin agente" : x.Agent).Select(group => new { Agent = group.Key, Values = dimensions.Select(dimension => group.Where(x => (dimensionLabel == "Día" ? x.Day : x.Product).Equals(dimension, StringComparison.OrdinalIgnoreCase)).Sum(x => x.Recovery)).ToArray() }).OrderByDescending(x => x.Values.Sum()).ThenBy(x => x.Agent, StringComparer.OrdinalIgnoreCase).ToArray();
        if (rows.Length == 0) return EmptyChart($"{title} · Semana {week}", $"No hay información para la semana {week}.");

        var displayValues = rows.Select(x => x.Values.Append(x.Values.Sum()).ToArray()).ToArray();
        var colorValues = rows.Select(x => x.Values.Select(value => (double?)value).Append(null).ToArray()).ToArray();
        var allValues = rows.SelectMany(x => x.Values).Select(x => (double)x).ToArray();
        return new ChartModel(
        [new { type = "heatmap", z = colorValues, x = dimensions.Append("Total").ToArray(), y = rows.Select(x => x.Agent).ToArray(), text = displayValues.Select(row => row.Select(MoneyLabel).ToArray()).ToArray(), texttemplate = "%{text}", customdata = displayValues, colorscale = "Blues", xgap = 2, ygap = 2, zmin = 0d, zmax = Math.Max(allValues.DefaultIfEmpty(0d).Max(), 1d), colorbar = new { title = "Cobranza", thickness = 10 }, hovertemplate = $"<b>Agente:</b> %{{y}}<br><b>{dimensionLabel}:</b> %{{x}}<br>Cobranza: $%{{customdata:,.2f}}<extra></extra>" }],
        HeatmapLayout($"{title} · Semana {week}", rows.Length), Config());
    }

    private static ScopedOperations BuildScope(IReadOnlyList<PaymentRecord> payments, IReadOnlyList<PromiseRecord> promises, IReadOnlyList<PortfolioRecord> portfolio)
    {
        var weeks = payments.Select(x => x.Week).Concat(promises.Select(PromiseWeek)).Where(x => x.HasValue).Select(x => x!.Value).Distinct().Order().ToArray();
        return new ScopedOperations(payments, promises, portfolio, weeks);
    }

    public static int? PromiseWeek(PromiseRecord promise) => promise.PromiseDate is null ? null : ISOWeek.GetWeekOfYear(promise.PromiseDate.Value.ToDateTime(TimeOnly.MinValue));
    public static string DayName(DateOnly? date) => date?.DayOfWeek switch { DayOfWeek.Monday => "Lunes", DayOfWeek.Tuesday => "Martes", DayOfWeek.Wednesday => "Miércoles", DayOfWeek.Thursday => "Jueves", DayOfWeek.Friday => "Viernes", DayOfWeek.Saturday => "Sábado", DayOfWeek.Sunday => "Domingo", _ => string.Empty };
    public static string Currency(decimal amount) => amount.ToString("C2", CultureInfo.GetCultureInfo("es-MX"));
    public static bool IsStatus(string source, params string[] candidates) => candidates.Contains(TextNormalization.Normalize(source), StringComparer.OrdinalIgnoreCase);

    private static bool IsChartStatus(string source, string key) => key.Equals("activa", StringComparison.OrdinalIgnoreCase)
        ? IsStatus(source, "activa", "cumplida", "cumplido")
        : IsStatus(source, key);

    private static object[] ComplianceDetail(IEnumerable<PromiseRecord> records)
    {
        var list = records.ToArray();
        var active = list.Count(x => IsStatus(x.Status, "activa", "cumplida", "cumplido"));
        var open = list.Count(x => IsStatus(x.Status, "vigente"));
        var failed = list.Count(x => IsStatus(x.Status, "incumplida"));
        return [active, open, failed, active + open + failed];
    }
    private static double? CalculateCompliance(IEnumerable<PromiseRecord> promises)
    {
        var records = promises.ToArray();
        if (records.Length == 0) return null;
        var active = records.Count(x => IsStatus(x.Status, "activa", "cumplida", "cumplido"));
        return (double)active / records.Length;
    }
    private static string Percent(double? value) => value is null ? "—" : value.Value.ToString("P0", CultureInfo.GetCultureInfo("es-MX"));
    private static string MoneyLabel(decimal value) => value == 0 ? string.Empty : value.ToString("C0", CultureInfo.GetCultureInfo("es-MX"));
    private static string RecoveryColor(decimal value) => value >= 5_000m ? "#1f9b72" : value >= 4_000m ? "#c38d25" : value > 0m ? "#c74857" : "rgba(124,145,169,.48)";
    private static object Config() => new { responsive = true, displayModeBar = false };
    private static ChartModel EmptyChart(string title, string message) => new([new { type = "scatter", x = Array.Empty<string>(), y = Array.Empty<string>() }], new { title = new { text = title, x = .02 }, annotations = new[] { new { text = message, showarrow = false, x = .5, y = .5, xref = "paper", yref = "paper" } }, height = 300, paper_bgcolor = "rgba(0,0,0,0)", plot_bgcolor = "rgba(0,0,0,0)" }, Config());
    private static object HeatmapLayout(string title, int rowCount) => new
    {
        title = new { text = title, x = .015, font = new { size = 16, color = "#111827" } }, height = Math.Max(440, 156 + rowCount * 34), margin = new { l = 210, r = 76, t = 78, b = 54 }, paper_bgcolor = "rgba(0,0,0,0)", plot_bgcolor = "rgba(0,0,0,0)", font = new { family = "-apple-system, BlinkMacSystemFont, 'SF Pro Text', sans-serif", color = "#111827" }, xaxis = new { side = "top", fixedrange = true, gridcolor = "rgba(47,68,94,.22)" }, yaxis = new { autorange = "reversed", fixedrange = true, tickfont = new { size = 12, color = "#0b1220" }, gridcolor = "rgba(47,68,94,.22)" },
    };
    private static object BaseLayout(string title, string yAxis, int height, int topMargin, string? barmode = null) => new
    {
        title = new { text = title, x = .015, font = new { size = 16, color = "#111827" } }, height, margin = new { l = 60, r = 34, t = topMargin, b = 52 }, paper_bgcolor = "rgba(0,0,0,0)", plot_bgcolor = "rgba(0,0,0,0)", font = new { family = "-apple-system, BlinkMacSystemFont, 'SF Pro Text', sans-serif", color = "#111827" }, xaxis = new { fixedrange = true, gridcolor = "rgba(47,68,94,.16)", tickfont = new { color = "#111827", size = 12 } }, yaxis = new { title = yAxis, tickprefix = yAxis == "Recuperación" || yAxis == "Cobranza" ? "$" : "", tickformat = yAxis == "Promesas" ? ",d" : ",.0f", rangemode = "tozero", fixedrange = true, gridcolor = "rgba(47,68,94,.16)", tickfont = new { color = "#111827", size = 12 } }, legend = new { orientation = "h", yanchor = "bottom", y = 1.02, xanchor = "right", x = 1d, font = new { size = 11 } }, barmode,
    };
}
