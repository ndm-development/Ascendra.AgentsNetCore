namespace Ascendra.Agents.Domain;

/// <summary>Resultado de la revisión administrativa de un pago atribuido a una promesa.</summary>
public static class PaymentPromiseValidationStatuses
{
    public const string PendingReview = "Pendiente de revisión";
    public const string PendingHour = "Pendiente de hora";
    public const string Approved = "Aprobado";
    public const string MovedToOrganic = "Movido a Orgánico";
}

public sealed record PaymentPromiseValidationCase(
    long PaymentSourceId,
    int PromiseId,
    string PromiseVisibleId,
    string ClientId,
    string ClientName,
    string Agent,
    string AgentId,
    DateTime? ReceivedAtLocal,
    DateTimeOffset? PromiseCreatedAt,
    DateOnly? PromiseDate,
    string PromiseType,
    decimal Recovery,
    string AssignmentType,
    string Status,
    string Reason,
    DateTimeOffset? ResolvedAt = null,
    string? ResolvedBy = null);

/// <summary>
/// Regla pura para poder probar la decisión sin depender de PostgreSQL. Los
/// pagos del día corriente con hora cero se consideran aún sin timestamp;
/// los archivos del día anterior ya deben traer la hora real.
/// </summary>
public static class PaymentPromiseValidationRules
{
    public static string Status(DateTime? receivedAtLocal, DateOnly? promiseDate,
        DateTimeOffset? promiseCreatedAt, DateOnly mexicoToday)
    {
        if (receivedAtLocal is null
            || receivedAtLocal.Value.Date == mexicoToday.ToDateTime(TimeOnly.MinValue).Date
                && receivedAtLocal.Value.TimeOfDay == TimeSpan.Zero)
            return PaymentPromiseValidationStatuses.PendingHour;

        var receivedDate = DateOnly.FromDateTime(receivedAtLocal.Value);
        if (promiseDate is not null && promiseDate.Value != receivedDate)
            return PaymentPromiseValidationStatuses.PendingReview;

        if (promiseCreatedAt is not null
            && receivedAtLocal.Value < promiseCreatedAt.Value.ToOffset(TimeSpan.FromHours(-6)).DateTime)
            return PaymentPromiseValidationStatuses.PendingReview;

        return string.Empty;
    }

    public static string Reason(DateTime? receivedAtLocal, DateOnly? promiseDate,
        DateTimeOffset? promiseCreatedAt, DateOnly mexicoToday)
    {
        var status = Status(receivedAtLocal, promiseDate, promiseCreatedAt, mexicoToday);
        if (status == PaymentPromiseValidationStatuses.PendingHour)
            return "El archivo del día todavía no incluye la hora de recepción.";
        if (receivedAtLocal is not null && promiseDate is not null
            && promiseDate.Value != DateOnly.FromDateTime(receivedAtLocal.Value))
            return "La fecha de la promesa no coincide con la fecha de recepción.";
        return "La promesa fue creada después de la recepción del pago.";
    }
}
