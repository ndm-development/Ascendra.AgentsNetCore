namespace Ascendra.Agents.Web.Domain;

public sealed record PaymentRecord(
    string Agent,
    string AgentId,
    DateOnly? ReceivedOn,
    string Product,
    string Concept,
    decimal Recovery,
    int? Week,
    string ClientId,
    string ClientName,
    string Day,
    string PaymentPlan,
    string PromiseId,
    string AssignmentType,
    string Zone,
    DateTime? ReceivedAt = null);

public sealed record PromiseRecord(
    string Id,
    string ClientId,
    string ClientName,
    string ClientNumber,
    string Agent,
    string AgentId,
    DateOnly? PromiseDate,
    decimal InitialAmount,
    decimal WeeklyAmount,
    string Type,
    int? NumberOfWeeks,
    DateOnly? CreatedOn,
    string Status,
    // Sólo se llena cuando el corte proviene de una promesa capturada en
    // Ascendra. Permite reemplazar la vista provisional por el resultado del
    // cruce sin depender de fechas, importes o nombres.
    int? AscendraRegistrationId = null,
    // Identificador canónico de PostgreSQL. El Id histórico se conserva para
    // el cruce, pero nunca debe presentarse como el ID principal al usuario.
    int? DatabasePromiseId = null,
    // Fecha-hora original del corte. Se conserva para poder reconciliar de
    // forma segura los archivos heredados que todavía no incluyen el ID de
    // Ascendra, sin confundir promesas parecidas del mismo cliente.
    DateTime? SourceCreatedAt = null);

/// <summary>
/// Promesa capturada directamente por Ascendra. A diferencia del historial
/// importado desde Excel, estos registros viven en PostgreSQL.
/// </summary>
public sealed record PromiseRegistrationEntry(
    int IdPromise,
    string ClientId,
    string ClientName,
    string AgentName,
    string ClientNumber,
    DateOnly PromiseDate,
    decimal? InitialAmount,
    decimal? WeeklyAmount,
    string PromiseType,
    int NumberOfWeeks,
    DateTimeOffset CreatedAt,
    string CreatedByAgentId);

/// <summary>
/// Promesa leída directamente de PostgreSQL para seguimiento de Gerencia y
/// Supervisión. El identificador es interno a Ascendra y el estatus proviene
/// de la misma tabla, no del corte Excel.
/// </summary>
public sealed record DatabasePromiseEntry(
    int IdPromise,
    string ClientId,
    string ClientName,
    string AgentName,
    string AgentId,
    string ClientNumber,
    DateOnly PromiseDate,
    decimal? InitialAmount,
    decimal? WeeklyAmount,
    string PromiseType,
    int NumberOfWeeks,
    DateTimeOffset CreatedAt,
    string Status,
    string Origin,
    string? ModifiedBy = null,
    DateTimeOffset? ModifiedAt = null);

/// <summary>
/// Corrección administrativa de una promesa. La fecha de creación se recibe
/// como hora local de Ciudad de México y se normaliza en el servicio.
/// </summary>
public sealed record PromiseEditRequest(
    int IdPromise,
    string ClientId,
    string ClientNumber,
    DateOnly PromiseDate,
    decimal? InitialAmount,
    decimal? WeeklyAmount,
    string PromiseType,
    int NumberOfWeeks,
    DateTime CreatedAtLocal,
    string AssignedAgentId);

public sealed record MonitoringFilters(
    DateOnly? StartDate,
    DateOnly? EndDate,
    string? AgentKey,
    string? PromiseType,
    string? PromiseStatus,
    string? DispositionCategory,
    string? DispositionChannel);

public sealed record MonitoringAgent(string Key, string AgentId, string AgentName)
{
    public string Label => $"{AgentId} · {AgentName}";
}

public sealed record MonitoringAgentCount(string AgentKey, string AgentId, string AgentName, int Count)
{
    public string Label => $"{AgentId} · {AgentName}";
}

public sealed record MonitoringAssignmentProgress(
    string AgentKey,
    string AgentId,
    string AgentName,
    int AssignedCount,
    int ManagedCount)
{
    public string Label => $"{AgentId} · {AgentName}";
    public int PendingCount => Math.Max(0, AssignedCount - ManagedCount);
    public double ManagedPercentage => AssignedCount == 0 ? 0d : ManagedCount * 100d / AssignedCount;
}

public sealed record MonitoringSnapshot(
    IReadOnlyList<MonitoringAgent> Agents,
    IReadOnlyList<string> PromiseTypes,
    IReadOnlyList<string> PromiseStatuses,
    IReadOnlyList<string> DispositionCategories,
    IReadOnlyList<string> DispositionChannels,
    IReadOnlyList<MonitoringAgentCount> DispositionsByAgent,
    IReadOnlyList<MonitoringAgentCount> PromisesByAgent,
    IReadOnlyList<MonitoringAssignmentProgress> AssignmentProgress)
{
    public int DispositionCount => DispositionsByAgent.Sum(item => item.Count);
    public int PromiseCount => PromisesByAgent.Sum(item => item.Count);
}

/// <summary>
/// Fila de la fuente que consume el cruce externo. Las promesas históricas
/// conservan su IdPromesa original; las nuevas usan un identificador visible
/// de Ascendra más el rastreo técnico para poder regresar al corte sin
/// duplicarse en la aplicación.
/// </summary>
public sealed record PromiseCrossSourceEntry(
    int DatabasePromiseId,
    string PromiseId,
    int? AscendraRegistrationId,
    string ClientId,
    string ClientNumber,
    string AgentName,
    string? AgentId,
    DateOnly PromiseDate,
    decimal? InitialAmount,
    decimal? WeeklyAmount,
    string? PromiseType,
    int NumberOfWeeks,
    DateTimeOffset CreatedAt);

/// <summary>
/// Baja administrativa de una promesa. Se conserva después de eliminar la
/// fila operativa para impedir que un corte histórico anterior la vuelva a
/// mostrar en las vistas de Ascendra.
/// </summary>
public sealed record DeletedPromiseCrossSourceEntry(
    int DatabasePromiseId,
    string? PromiseId,
    int? AscendraRegistrationId);

public sealed record PromiseActiveLock(
    string PromiseId,
    DateOnly PromiseDate,
    string Source,
    string AgentId);

public sealed record PromiseClientLookup(
    string ClientId,
    string ClientName,
    bool Exists,
    PromiseActiveLock? ActivePromise,
    IReadOnlyList<PromiseContactNumber> ContactNumbers,
    IReadOnlyList<PromiseRecord>? RecentPromises = null,
    IReadOnlyList<PaymentRecord>? RecentPayments = null,
    string? AccountType = null)
{ }

public sealed record PromiseContactNumber(
    string Number,
    string Source);

/// <summary>
/// Seguimiento que un agente programa para un cliente. La fecha se almacena
/// como instante y se captura siempre en horario de Ciudad de México.
/// </summary>
public sealed record FollowUpReminder(
    Guid Id,
    string AgentId,
    string AgentName,
    string ClientId,
    string ClientName,
    string Phone,
    DateTimeOffset ScheduledAt,
    string Note,
    DateTimeOffset CreatedAt,
    DateTimeOffset? NotifiedAt,
    DateTimeOffset? CancelledAt);

public sealed record FollowUpReminderRequest(
    string ClientId,
    string Phone,
    DateTime ScheduledAtLocal,
    string Note);

public sealed record PortfolioRecord(
    string ClientId,
    string ClientName,
    string Product,
    decimal? TotalBalance,
    string Status,
    string PaymentDay,
    string Zone,
    IReadOnlyList<string> Phones);

public sealed record ContactRecord(
    string ClientId,
    string Phone,
    string ReferenceName,
    string Relationship,
    string ClientName,
    string Product,
    decimal? TotalBalance,
    string Status,
    string Source) : IClientPhone;

/// <summary>
/// Resultado acotado de la consulta de Referencias. Conserva los datos de
/// contacto y únicamente expone quién registró la última promesa del cliente
/// junto con su estatus; no incluye el detalle de promesas de otros agentes.
/// </summary>
public sealed record ReferenceLookupResult(
    ContactRecord Contact,
    string LatestPromiseAgent,
    string LatestPromiseStatus,
    string AssignedAgent = "");

/// <summary>
/// Catálogo visible de resultados de llamada. El código y la ponderación se
/// resuelven exclusivamente en el servidor para que no formen parte de la UI.
/// </summary>
public sealed record CallDispositionCategory(
    string Name,
    IReadOnlyList<string> Results);

/// <summary>
/// Vista operativa de una tipificación ya registrada. El evento queda ligado
/// al cliente y conserva el teléfono trabajado como evidencia de la llamada.
/// </summary>
public sealed record CallDispositionEntry(
    Guid Id,
    DateTimeOffset RecordedAt,
    string ClientId,
    string AgentId,
    string AgentName,
    string Category,
    string Result,
    string Channel,
    string Phone,
    string Comment);

public sealed record ClientDispositionHistory(
    IReadOnlyList<CallDispositionEntry> Entries,
    int TotalEntries,
    CallDispositionEntry? HighestWeight)
{
    public static ClientDispositionHistory Empty { get; } = new([], 0, null);
}

/// <summary>
/// Resumen de la disposición con mayor ponderación para cada cliente con
/// actividad. Sólo se usa en la vista consolidada de Gerencia.
/// </summary>
public sealed record ClientDispositionSummary(
    string ClientId,
    DateTimeOffset RecordedAt,
    string AgentId,
    string AgentName,
    string Category,
    string Result,
    string Channel,
    string Phone,
    int Weight = 0);

public sealed record AgentDataSnapshot(
    string Version,
    DateTimeOffset LoadedAt,
    IReadOnlyList<AgentUser> Users,
    IReadOnlyList<PaymentRecord> Payments,
    IReadOnlyList<PaymentRecord> OrganicPayments,
    IReadOnlyList<PromiseRecord> Promises,
    IReadOnlyList<PortfolioRecord> Portfolio,
    IReadOnlyList<ContactRecord> Contacts,
    IReadOnlyList<AgentDirectoryRecord> AgentDirectory,
    IReadOnlyList<string> Warnings)
{
    // Los índices se crean una sola vez al cargar el corte. Evitan recorrer
    // decenas de miles de contactos cada vez que un agente consulta, registra
    // una promesa o tipifica una llamada.
    public IReadOnlyDictionary<string, PortfolioRecord> PortfolioByClientId { get; } = Portfolio
        .GroupBy(record => record.ClientId, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, IReadOnlyList<ContactRecord>> ContactsByClientId { get; } = Contacts
        .GroupBy(record => record.ClientId, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => (IReadOnlyList<ContactRecord>)group.ToArray(), StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, IReadOnlyList<ContactRecord>> ContactsByPhone { get; } = Contacts
        .GroupBy(record => record.Phone, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => (IReadOnlyList<ContactRecord>)group.ToArray(), StringComparer.Ordinal);

    public IReadOnlyDictionary<string, IReadOnlyList<PromiseRecord>> PromisesByClientId { get; } = Promises
        .Where(record => !string.IsNullOrWhiteSpace(record.ClientId))
        .GroupBy(record => record.ClientId, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => (IReadOnlyList<PromiseRecord>)group.ToArray(), StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, PromiseRecord> LatestPromiseByClientId { get; } = Promises
        .Where(record => !string.IsNullOrWhiteSpace(record.ClientId))
        .GroupBy(record => record.ClientId, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(
            group => group.Key,
            group => group
                .OrderByDescending(record => record.CreatedOn ?? DateOnly.MinValue)
                .ThenByDescending(record => record.PromiseDate ?? DateOnly.MinValue)
                .ThenByDescending(record => record.Id, StringComparer.OrdinalIgnoreCase)
                .First(),
            StringComparer.OrdinalIgnoreCase);

    public IReadOnlySet<int> AscendraRegistrationIds { get; } = Promises
        .Where(record => record.AscendraRegistrationId is not null)
        .Select(record => record.AscendraRegistrationId!.Value)
        .ToHashSet();

    public static AgentDataSnapshot Empty { get; } = new(
        "pending",
        DateTimeOffset.MinValue,
        Array.Empty<AgentUser>(),
        Array.Empty<PaymentRecord>(),
        Array.Empty<PaymentRecord>(),
        Array.Empty<PromiseRecord>(),
        Array.Empty<PortfolioRecord>(),
        Array.Empty<ContactRecord>(),
        Array.Empty<AgentDirectoryRecord>(),
        Array.Empty<string>());
}

public sealed record DataHealth(bool IsReady, string Message, DateTimeOffset? LoadedAt, string Version);

public sealed record ScopedOperations(
    IReadOnlyList<PaymentRecord> Payments,
    IReadOnlyList<PromiseRecord> Promises,
    IReadOnlyList<PortfolioRecord> Portfolio,
    IReadOnlyList<int> Weeks);

/// <summary>
/// Definición de la métrica de promesa usada por la proyección diaria de
/// Gerencia. Mantiene el mismo contrato que el dashboard Python.
/// </summary>
public sealed record DailyProjectionMetric(string Key, string Label);

public sealed record DailyProjectionValidationPoint(
    DateOnly Date,
    decimal Actual,
    decimal BaseProjection,
    decimal BiasCorrection,
    decimal CalibratedProjection,
    decimal Projection,
    decimal Error,
    decimal AbsoluteError);

public sealed record DailyProjectionValidation(
    IReadOnlyList<DailyProjectionValidationPoint> Points,
    int Window,
    int ValidDays,
    decimal MeanAbsoluteError,
    double Wape,
    decimal Bias,
    decimal ResidualP10,
    decimal ResidualP90,
    double BaseWape,
    double CalibratedWape,
    int CalibrationDays,
    decimal NextBiasCorrection,
    bool UsesCalibration,
    string ModelLabel);

public sealed record DailyProjectionContext(
    string MetricKey,
    string MetricLabel,
    DateOnly TargetDate,
    string TargetDay,
    IReadOnlyList<int> RequestedWeeks,
    IReadOnlyList<int> SelectedWeeks,
    IReadOnlyList<int> ExcludedWeeks,
    IReadOnlyDictionary<string, IReadOnlyList<decimal>> HistoricalCollectionsByDay,
    decimal TargetAmount,
    decimal HistoricalCollectionMedian,
    decimal CollectionQ1,
    decimal CollectionQ3,
    decimal HistoricalPromisedMedian,
    int HistoricalPromiseCount,
    int FailedPromiseCount,
    double? FailureRate,
    double? AmountSuccessRate,
    decimal BaseProjection,
    decimal BiasCorrection,
    decimal Projection,
    string ModelLabel);

public sealed record MetricCard(string Label, string Value, string Supporting, string Tone = "neutral");

public sealed record ChartModel(object[] Data, object Layout, object? Config = null);

public sealed record CollectionMatrixRow(
    string AgentKey,
    string Agent,
    string AgentId,
    bool IsActive,
    IReadOnlyList<decimal> Values)
{
    public decimal Total => Values.Sum();
}

public sealed record CollectionWeeklyMatrixRow(
    string AgentKey,
    string Agent,
    string AgentId,
    bool IsActive,
    IReadOnlyList<int> Weeks,
    IReadOnlyList<decimal> Values)
{
    public decimal Total => Values.Sum();
}

/// <summary>
/// Marca elegida en una gráfica Plotly. Sólo conserva el cruce operativo que
/// permite consultar el detalle en el servidor.
/// </summary>
public sealed record ChartPointSelection(string X, string TraceName);

public sealed record WeeklyPulse(
    decimal Recovery,
    int PaymentCount,
    int ClientCount,
    string TierLabel,
    decimal EstimatedBonus,
    decimal? RemainingToNextTier,
    string NextTierLabel,
    decimal? NextTierBonus,
    double Progress);

/// <summary>
/// Posición semanal expuesta a Agentes: sólo nombre corto e importe agregado.
/// No contiene clientes, pagos individuales ni promesas de terceros.
/// </summary>
public sealed record WeeklyAgentRecoveryRank(
    int Position,
    string Agent,
    decimal Recovery,
    bool IsCurrentUser);

public sealed record PromiseComplianceSummary(
    decimal? Rate,
    int Active,
    int Open,
    int Failed,
    int Stolen,
    int Duplicate,
    int Eligible,
    string Focus);

public sealed record WhatsAppTemplate(string Value, string Label, string Message);
