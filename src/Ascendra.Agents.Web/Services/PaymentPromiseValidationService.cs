using Ascendra.Agents.Domain;
using Ascendra.Agents.Web.Domain;
using Ascendra.Agents.Infrastructure;
using Ascendra.Agents.Web.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Ascendra.Agents.Web.Services;

/// <summary>
/// Revisión administrativa de pagos atribuidos a promesas. Lee el pago crudo
/// y el corte vigente, pero sólo escribe una decisión y su bitácora; nunca
/// altera el lote Excel de origen.
/// </summary>
public sealed class PaymentPromiseValidationService(PostgresDatabase database)
{
    private static readonly TimeZoneInfo MexicoCity = LoadMexicoCity();

    public static string FormatMexico(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value, MexicoCity).ToString("dd/MM/yyyy · HH:mm");

    public static string PromiseTypeLabel(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "Sin tipo de promesa" : value.Trim();

    public static IReadOnlyList<PaymentPromiseValidationCase> FilterCases(
        IEnumerable<PaymentPromiseValidationCase> cases,
        string? agentQuery,
        string? clientQuery,
        string? promiseTypeQuery,
        DateOnly? createdStart,
        DateOnly? createdEnd,
        DateOnly? receivedStart,
        DateOnly? receivedEnd) => cases
        .Where(validation => MatchesFilters(validation, agentQuery, clientQuery, promiseTypeQuery, createdStart, createdEnd, receivedStart, receivedEnd))
        .OrderByDescending(ValidationSortInstant)
        .ThenByDescending(validation => validation.ReceivedAtLocal ?? DateTime.MinValue)
        .ThenByDescending(validation => validation.PaymentSourceId)
        .ToArray();

    public async Task<IReadOnlyList<PaymentPromiseValidationCase>> GetPendingAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(CurrentCasesSql + " ORDER BY promise.fecha_creacion DESC NULLS LAST, raw.fecha_recepcion::timestamp DESC NULLS LAST, pago.id_pago_origen DESC;", connection)
        {
            CommandTimeout = 20,
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await ReadCasesAsync(reader, cancellationToken);
    }

    public async Task<IReadOnlyList<PaymentPromiseValidationCase>> GetHistoryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT id_pago_origen, id_promesa, id_promesa_visible, cliente_unico,
                   nombre_cliente, agente, agente_id, fecha_recepcion,
                   fecha_creacion_promesa, fecha_promesa,
                   COALESCE(promesas.tipo_promesa, ''), recuperacion,
                   tipo_asignacion, motivo, estatus, resuelto_en, resuelto_por
            FROM crm_pago_promesa_validaciones
            LEFT JOIN promesas ON promesas.id_promesa = crm_pago_promesa_validaciones.id_promesa
            ORDER BY resuelto_en DESC, id DESC
            LIMIT 200;
            """, connection)
        {
            CommandTimeout = 20,
        };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<PaymentPromiseValidationCase>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new(
                reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), NullableTimestamp(reader, 7),
                NullableTimestampTz(reader, 8), NullableDate(reader, 9), reader.GetString(10), reader.GetDecimal(11),
                reader.GetString(12), reader.GetString(14), reader.GetString(13),
                reader.GetFieldValue<DateTimeOffset>(15), reader.GetString(16)));
        }
        return rows;
    }

    public async Task ResolveAsync(long paymentSourceId, int promiseId, PaymentPromiseValidationDecision decision,
        AgentUser actor, CancellationToken cancellationToken = default)
    {
        if (!OperationalPermissions.CanReviewPaymentPromiseValidation(actor.Role))
            throw new InvalidOperationException("Sólo Gerencia y Dirección pueden resolver estas validaciones.");

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(831731, 4);", connection, transaction))
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);

        PaymentPromiseValidationCase? current;
        await using (var command = new NpgsqlCommand(CurrentCasesSql + " AND pago.id_pago_origen=@paymentId AND pago.id_promesa_base=@promiseId ORDER BY pago.id_pago_origen;", connection, transaction))
        {
            command.Parameters.AddWithValue("paymentId", paymentSourceId);
            command.Parameters.AddWithValue("promiseId", promiseId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var cases = await ReadCasesAsync(reader, cancellationToken);
            current = cases.FirstOrDefault();
        }

        if (current is null)
            throw new InvalidOperationException("El caso ya fue resuelto, dejó de estar vigente o todavía no tiene hora disponible.");
        if (current.Status != PaymentPromiseValidationStatuses.PendingReview)
            throw new InvalidOperationException("No se puede resolver un pago pendiente de hora. Espera al archivo del día siguiente.");

        var resolvedStatus = decision == PaymentPromiseValidationDecision.Approve
            ? PaymentPromiseValidationStatuses.Approved
            : PaymentPromiseValidationStatuses.MovedToOrganic;
        var actorLabel = string.IsNullOrWhiteSpace(actor.Username)
            ? actor.DisplayName
            : $"{actor.DisplayName} ({actor.Username})";
        actorLabel = actorLabel.Length <= 100 ? actorLabel : actorLabel[..100];

        await using (var insert = new NpgsqlCommand("""
            INSERT INTO crm_pago_promesa_validaciones (
                id_pago_origen, id_promesa, id_promesa_visible, cliente_unico,
                nombre_cliente, agente, agente_id, fecha_recepcion,
                fecha_creacion_promesa, fecha_promesa, recuperacion,
                tipo_asignacion, motivo, estatus, resuelto_por)
            VALUES (@paymentId, @promiseId, @visibleId, @clientId, @clientName,
                @agent, @agentId, @receivedAt, @promiseCreatedAt, @promiseDate,
                @recovery, @assignmentType, @reason, @status, @resolvedBy);
            """, connection, transaction))
        {
            Add(insert, "paymentId", current.PaymentSourceId);
            Add(insert, "promiseId", current.PromiseId);
            Add(insert, "visibleId", current.PromiseVisibleId);
            Add(insert, "clientId", current.ClientId);
            Add(insert, "clientName", current.ClientName);
            Add(insert, "agent", current.Agent);
            Add(insert, "agentId", current.AgentId);
            Add(insert, "receivedAt", current.ReceivedAtLocal, NpgsqlDbType.Timestamp);
            Add(insert, "promiseCreatedAt", current.PromiseCreatedAt, NpgsqlDbType.TimestampTz);
            Add(insert, "promiseDate", current.PromiseDate, NpgsqlDbType.Date);
            Add(insert, "recovery", current.Recovery);
            Add(insert, "assignmentType", current.AssignmentType);
            Add(insert, "reason", current.Reason);
            Add(insert, "status", resolvedStatus);
            Add(insert, "resolvedBy", actorLabel);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var history = new NpgsqlCommand("""
            INSERT INTO promesas_historial
                (id_promesa, accion, registrado_en, registrado_por, datos_anteriores, datos_nuevos)
            SELECT id_promesa, @action, now(), @actor, to_jsonb(promise),
                   jsonb_set(to_jsonb(promise), ARRAY['estatus'], to_jsonb('No validada'::text), true)
                       || jsonb_build_object('pago_validado', @paymentId, 'decision', @decision)
            FROM promesas promise WHERE promise.id_promesa=@promiseId;
            UPDATE promesas SET estatus='No validada', modificado_por=@actor, fecha_modificacion=now()
            WHERE id_promesa=@promiseId;
            """, connection, transaction))
        {
            Add(history, "action", decision == PaymentPromiseValidationDecision.Approve
                ? "Validación pago aprobada" : "Pago movido a orgánico");
            Add(history, "actor", actorLabel);
            Add(history, "paymentId", paymentSourceId);
            Add(history, "decision", resolvedStatus);
            Add(history, "promiseId", promiseId);
            await history.ExecuteNonQueryAsync(cancellationToken);
        }

        if (decision == PaymentPromiseValidationDecision.MoveToOrganic)
        {
            await using var organic = new NpgsqlCommand("""
                UPDATE crm_proceso_pagos pago
                SET agente='Orgánico', agente_id=NULL, tipo_asignacion='Orgánico'
                WHERE pago.id_pago_origen=@paymentId
                  AND pago.id_ejecucion=(SELECT id_ejecucion FROM crm_proceso_actual WHERE id=true);
                """, connection, transaction);
            organic.Parameters.AddWithValue("paymentId", paymentSourceId);
            await organic.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<PaymentPromiseValidationCase>> ReadCasesAsync(NpgsqlDataReader reader,
        CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, MexicoCity).DateTime);
        var rows = new List<PaymentPromiseValidationCase>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var receivedAt = NullableTimestamp(reader, 2);
            var promiseCreatedAt = NullableTimestampTz(reader, 10);
            var promiseDate = NullableDate(reader, 11);
            rows.Add(new(
                reader.GetInt64(0), reader.GetInt32(8), reader.GetString(9), reader.GetString(1),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), receivedAt,
                promiseCreatedAt, promiseDate, reader.GetString(12), reader.GetDecimal(6), reader.GetString(7),
                PaymentPromiseValidationRules.Status(receivedAt, promiseDate, promiseCreatedAt, today),
                PaymentPromiseValidationRules.Reason(receivedAt, promiseDate, promiseCreatedAt, today)));
        }
        return rows;
    }

    private static bool MatchesFilters(
        PaymentPromiseValidationCase validation,
        string? agentQuery,
        string? clientQuery,
        string? promiseTypeQuery,
        DateOnly? createdStart,
        DateOnly? createdEnd,
        DateOnly? receivedStart,
        DateOnly? receivedEnd)
    {
        var normalizedAgentQuery = TextNormalization.Normalize(agentQuery);
        var normalizedClientQuery = clientQuery?.Trim();
        var normalizedPromiseTypeQuery = promiseTypeQuery?.Trim();
        var createdDate = validation.PromiseCreatedAt is { } createdAt
            ? OperationalClock.Date(createdAt)
            : (DateOnly?)null;
        var receivedDate = validation.ReceivedAtLocal is { } receivedAt
            ? DateOnly.FromDateTime(receivedAt)
            : (DateOnly?)null;

        return (string.IsNullOrWhiteSpace(normalizedAgentQuery)
                || TextNormalization.Normalize(validation.Agent).Contains(normalizedAgentQuery, StringComparison.Ordinal)
                || TextNormalization.Normalize(validation.AgentId).Contains(normalizedAgentQuery, StringComparison.Ordinal))
            && (string.IsNullOrWhiteSpace(normalizedClientQuery)
                || validation.ClientId.Contains(normalizedClientQuery, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(normalizedPromiseTypeQuery)
                || PromiseTypeLabel(validation.PromiseType).Equals(normalizedPromiseTypeQuery, StringComparison.OrdinalIgnoreCase))
            && (createdStart is null || createdDate >= createdStart)
            && (createdEnd is null || createdDate <= createdEnd)
            && (receivedStart is null || receivedDate >= receivedStart)
            && (receivedEnd is null || receivedDate <= receivedEnd);
    }

    private static DateTimeOffset ValidationSortInstant(PaymentPromiseValidationCase validation)
    {
        if (validation.PromiseCreatedAt is { } createdAt) return createdAt;
        if (validation.ReceivedAtLocal is { } receivedAt)
            return OperationalClock.FromMexicoCityLocal(receivedAt);
        return DateTimeOffset.MinValue;
    }

    private const string CurrentCasesSql = """
        SELECT pago.id_pago_origen, COALESCE(pago.cliente_unico, ''),
               raw.fecha_recepcion::timestamp AS fecha_recepcion,
               COALESCE(pago.nombre_cliente, ''), COALESCE(pago.agente, ''),
               COALESCE(pago.agente_id, ''), COALESCE(pago.recuperacion_por_gestion, 0),
               COALESCE(pago.tipo_asignacion, ''), promise.id_promesa,
               CASE WHEN lower(COALESCE(promise.origen, 'Ascendra')) <> 'ascendra'
                    AND NULLIF(btrim(promise.id_promesa_origen), '') IS NOT NULL
                    THEN btrim(promise.id_promesa_origen)
                    ELSE 'ASC-' || lpad(promise.id_promesa::text, 6, '0') END,
               promise.fecha_creacion, promise.fecha_promesa,
               COALESCE(promise.tipo_promesa, '')
        FROM crm_proceso_pagos_vigentes pago
        JOIN crm_pagos_vigentes raw ON raw._id=pago.id_pago_origen
        JOIN promesas promise ON promise.id_promesa=pago.id_promesa_base
        LEFT JOIN crm_pago_promesa_validaciones resolved
          ON resolved.id_pago_origen=pago.id_pago_origen
         AND resolved.id_promesa=pago.id_promesa_base
        WHERE pago.id_promesa_base IS NOT NULL
          AND resolved.id IS NULL
          AND (
              raw.fecha_recepcion IS NULL
              OR (raw.fecha_recepcion::timestamp::date=(now() AT TIME ZONE 'America/Mexico_City')::date
                  AND raw.fecha_recepcion::timestamp::time=time '00:00')
              OR promise.fecha_promesa <> raw.fecha_recepcion::timestamp::date
              OR (raw.fecha_recepcion::timestamp AT TIME ZONE 'America/Mexico_City') < promise.fecha_creacion
          )
        """;

    private static DateTime? NullableTimestamp(NpgsqlDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetFieldValue<DateTime>(index);
    private static DateTimeOffset? NullableTimestampTz(NpgsqlDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetFieldValue<DateTimeOffset>(index);
    private static DateOnly? NullableDate(NpgsqlDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetFieldValue<DateOnly>(index);

    private static void Add(NpgsqlCommand command, string name, object? value, NpgsqlDbType? type = null)
    {
        var parameter = type is null ? command.Parameters.AddWithValue(name, value ?? DBNull.Value) : command.Parameters.Add(name, type.Value);
        if (type is not null) parameter.Value = value ?? DBNull.Value;
    }

    private static TimeZoneInfo LoadMexicoCity()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Mexico_City"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time (Mexico)"); }
    }
}

public enum PaymentPromiseValidationDecision
{
    Approve,
    MoveToOrganic,
}
