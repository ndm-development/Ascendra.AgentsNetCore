using System.Globalization;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace Ascendra.Agents.Infrastructure;

/// <summary>
/// Adaptador PostgreSQL del proceso operativo. Lee exclusivamente las vistas
/// vigentes de importación y publica cortes completos o dirigidos en tablas
/// separadas; nunca modifica los lotes crudos.
/// </summary>
public sealed class PostgresOperationalProcessingRepository(PostgresDatabase database) : IOperationalProcessingRepository
{
    private const string RuleVersion = OperationalProcessingRules.Version;

    public async Task<string> ReadSourceFingerprintAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        return await SourceFingerprintAsync(connection, cancellationToken);
    }

    public async Task<OperationalProcessingInput> ReadInputAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var snapshot = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var payments = (await RawRowsAsync(connection, "crm_pagos_vigentes", cancellationToken,
            "cliente_unico", "fecha_recepcion", "recuperacion_por_gestion", "semana", "producto",
            "concepto_calculo", "plan_de_pago", "zona_geografica")).Select(row => new OperationalPayment(
            row.Id, Text(row.Data, "cliente_unico"), Date(row.Data, "fecha_recepcion"), Decimal(row.Data, "recuperacion_por_gestion"),
            Integer(row.Data, "semana"), Text(row.Data, "producto"), Text(row.Data, "concepto_calculo"),
            Text(row.Data, "plan_de_pago"), Text(row.Data, "zona_geografica"), Timestamp(row.Data, "fecha_recepcion"))).ToArray();
        var portfolio = (await RawRowsAsync(connection, "crm_cartera_vigentes", cancellationToken,
            "cliente_unico", "nombre_cte", "nombre_cliente", "nombre", "producto", "saldo_total", "saldo", "estatus",
            "fidiapago", "dia_de_pago", "zona_geografica", "telefono1", "telefono_1", "telefono2", "telefono_2",
            "telefono3", "telefono_3", "telefono4", "telefono_4")).Select(row => new OperationalPortfolio(
            Text(row.Data, "cliente_unico"), Text(row.Data, "nombre_cte", "nombre_cliente", "nombre"),
            Text(row.Data, "producto"), Decimal(row.Data, "saldo_total", "saldo"), Text(row.Data, "estatus"),
            Text(row.Data, "fidiapago", "dia_de_pago"), Text(row.Data, "zona_geografica"),
            [Text(row.Data, "telefono1", "telefono_1"), Text(row.Data, "telefono2", "telefono_2"),
             Text(row.Data, "telefono3", "telefono_3"), Text(row.Data, "telefono4", "telefono_4")])).ToArray();
        var references = (await RawRowsAsync(connection, "crm_referencias_vigentes", cancellationToken,
            "cliente_unico", "telefono_1", "telefono1", "telefono", "referencia", "nombre_referencia", "parentesco")).Select(row => new OperationalReference(
            Text(row.Data, "cliente_unico"), Text(row.Data, "telefono_1", "telefono1", "telefono"),
            Text(row.Data, "referencia", "nombre_referencia"), Text(row.Data, "parentesco"))).ToArray();
        var seeds = (await RawRowsIfExistsAsync(connection, "crm_referencias_acumuladas_vigentes", cancellationToken,
            "cliente_unico", "telefono_1", "telefono1", "telefono", "referencia", "nombre_referencia", "parentesco"))
            .Select(row => new OperationalContactSeed(Text(row.Data, "cliente_unico"), Text(row.Data, "telefono_1", "telefono1", "telefono"),
                Text(row.Data, "referencia", "nombre_referencia"), Text(row.Data, "parentesco"), "Referencia"))
            .Concat((await RawRowsIfExistsAsync(connection, "crm_referencias_manuales", cancellationToken,
                "cliente_unico", "telefono", "referencia", "parentesco"))
                .Select(row => new OperationalContactSeed(Text(row.Data, "cliente_unico"), Text(row.Data, "telefono"),
                    Text(row.Data, "referencia"), Text(row.Data, "parentesco"), "Referencia")))
            .Concat((await RawRowsIfExistsAsync(connection, "crm_contactos_vigentes", cancellationToken,
                "cliente_unico", "telefono", "telefono_1", "telefono1", "nombre_referencia", "referencia", "parentesco", "origen", "source"))
                .Select(row => new OperationalContactSeed(Text(row.Data, "cliente_unico"), Text(row.Data, "telefono", "telefono_1", "telefono1"),
                    Text(row.Data, "nombre_referencia", "referencia"), Text(row.Data, "parentesco"), Text(row.Data, "origen", "source"))))
            .ToArray();
        var geography = (await RawRowsIfExistsAsync(connection, "crm_geografia_maestro_vigentes", cancellationToken,
            "cliente_unico", "zona_geografica", "zona"))
            .Select(row => new OperationalGeography(Text(row.Data, "cliente_unico"), Text(row.Data, "zona_geografica", "zona"))).ToArray();
        var agents = await AgentsAsync(connection, cancellationToken);
        var promises = await PromisesAsync(connection, cancellationToken);
        var clientHistory = await ClientHistoryAsync(connection, cancellationToken);
        return new(await SourceFingerprintAsync(connection, cancellationToken), payments, promises, portfolio, references, seeds, geography, agents,
            clientHistory, await NonPaymentSourceFingerprintAsync(connection, cancellationToken));
    }

    public async Task<OperationalProcessingInput> ReadPaymentIncrementalInputAsync(IReadOnlyCollection<string> clientIds,
        CancellationToken cancellationToken = default)
    {
        var normalizedClients = NormalizedClients(clientIds);
        if (normalizedClients.Length == 0)
            throw new InvalidOperationException("El recálculo dirigido requiere al menos un cliente.");

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var snapshot = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var payments = (await RawRowsForClientsAsync(connection, "crm_pagos_vigentes", normalizedClients, cancellationToken,
            "cliente_unico", "fecha_recepcion", "recuperacion_por_gestion", "semana", "producto",
            "concepto_calculo", "plan_de_pago", "zona_geografica")).Select(row => new OperationalPayment(
            row.Id, Text(row.Data, "cliente_unico"), Date(row.Data, "fecha_recepcion"), Decimal(row.Data, "recuperacion_por_gestion"),
            Integer(row.Data, "semana"), Text(row.Data, "producto"), Text(row.Data, "concepto_calculo"),
            Text(row.Data, "plan_de_pago"), Text(row.Data, "zona_geografica"), Timestamp(row.Data, "fecha_recepcion"))).ToArray();
        var portfolio = (await RawRowsForClientsAsync(connection, "crm_cartera_vigentes", normalizedClients, cancellationToken,
            "cliente_unico", "nombre_cte", "nombre_cliente", "nombre", "producto", "saldo_total", "saldo", "estatus",
            "fidiapago", "dia_de_pago", "zona_geografica", "telefono1", "telefono_1", "telefono2", "telefono_2",
            "telefono3", "telefono_3", "telefono4", "telefono_4")).Select(row => new OperationalPortfolio(
            Text(row.Data, "cliente_unico"), Text(row.Data, "nombre_cte", "nombre_cliente", "nombre"),
            Text(row.Data, "producto"), Decimal(row.Data, "saldo_total", "saldo"), Text(row.Data, "estatus"),
            Text(row.Data, "fidiapago", "dia_de_pago"), Text(row.Data, "zona_geografica"),
            [Text(row.Data, "telefono1", "telefono_1"), Text(row.Data, "telefono2", "telefono_2"),
             Text(row.Data, "telefono3", "telefono_3"), Text(row.Data, "telefono4", "telefono_4")])).ToArray();
        var geography = (await RawRowsForClientsIfExistsAsync(connection, "crm_geografia_maestro_vigentes", normalizedClients,
            cancellationToken, "cliente_unico", "zona_geografica", "zona"))
            .Select(row => new OperationalGeography(Text(row.Data, "cliente_unico"), Text(row.Data, "zona_geografica", "zona"))).ToArray();
        var promises = await PromisesForClientsAsync(connection, normalizedClients, cancellationToken);
        var history = await ClientHistoryForClientsAsync(connection, normalizedClients, cancellationToken);
        return new(await SourceFingerprintAsync(connection, cancellationToken), payments, promises, portfolio, [], [], geography,
            await AgentsAsync(connection, cancellationToken), history,
            await NonPaymentSourceFingerprintAsync(connection, cancellationToken));
    }

    public async Task<OperationalProcessingInput> ReadReferenceIncrementalInputAsync(IReadOnlyCollection<string> clientIds,
        CancellationToken cancellationToken = default)
    {
        var normalizedClients = NormalizedClients(clientIds);
        if (normalizedClients.Length == 0)
            throw new InvalidOperationException("El recálculo dirigido requiere al menos un cliente.");

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var snapshot = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var portfolio = (await RawRowsForClientsAsync(connection, "crm_cartera_vigentes", normalizedClients, cancellationToken,
            "cliente_unico", "nombre_cte", "nombre_cliente", "nombre", "producto", "saldo_total", "saldo", "estatus",
            "fidiapago", "dia_de_pago", "zona_geografica", "telefono1", "telefono_1", "telefono2", "telefono_2",
            "telefono3", "telefono_3", "telefono4", "telefono_4")).Select(row => new OperationalPortfolio(
            Text(row.Data, "cliente_unico"), Text(row.Data, "nombre_cte", "nombre_cliente", "nombre"),
            Text(row.Data, "producto"), Decimal(row.Data, "saldo_total", "saldo"), Text(row.Data, "estatus"),
            Text(row.Data, "fidiapago", "dia_de_pago"), Text(row.Data, "zona_geografica"),
            [Text(row.Data, "telefono1", "telefono_1"), Text(row.Data, "telefono2", "telefono_2"),
             Text(row.Data, "telefono3", "telefono_3"), Text(row.Data, "telefono4", "telefono_4")])).ToArray();
        var references = (await RawRowsForClientsIfExistsAsync(connection, "crm_referencias_vigentes", normalizedClients,
            cancellationToken, "cliente_unico", "telefono_1", "telefono1", "telefono", "referencia", "nombre_referencia", "parentesco"))
            .Select(row => new OperationalReference(Text(row.Data, "cliente_unico"),
                Text(row.Data, "telefono_1", "telefono1", "telefono"),
                Text(row.Data, "referencia", "nombre_referencia"), Text(row.Data, "parentesco"))).ToArray();
        var seeds = (await RawRowsForClientsIfExistsAsync(connection, "crm_referencias_acumuladas_vigentes", normalizedClients,
            cancellationToken, "cliente_unico", "telefono_1", "telefono1", "telefono", "referencia", "nombre_referencia", "parentesco"))
            .Select(row => new OperationalContactSeed(Text(row.Data, "cliente_unico"),
                Text(row.Data, "telefono_1", "telefono1", "telefono"),
                Text(row.Data, "referencia", "nombre_referencia"), Text(row.Data, "parentesco"), "Referencia"))
            .Concat((await RawRowsForClientsIfExistsAsync(connection, "crm_referencias_manuales", normalizedClients,
                cancellationToken, "cliente_unico", "telefono", "referencia", "parentesco"))
                .Select(row => new OperationalContactSeed(Text(row.Data, "cliente_unico"), Text(row.Data, "telefono"),
                    Text(row.Data, "referencia"), Text(row.Data, "parentesco"), "Referencia")))
            .Concat((await RawRowsForClientsIfExistsAsync(connection, "crm_contactos_vigentes", normalizedClients,
                cancellationToken, "cliente_unico", "telefono", "telefono_1", "telefono1", "nombre_referencia", "referencia",
                    "parentesco", "origen", "source"))
                .Select(row => new OperationalContactSeed(Text(row.Data, "cliente_unico"),
                    Text(row.Data, "telefono", "telefono_1", "telefono1"),
                    Text(row.Data, "nombre_referencia", "referencia"), Text(row.Data, "parentesco"),
                    Text(row.Data, "origen", "source"))))
            .ToArray();
        var geography = (await RawRowsForClientsIfExistsAsync(connection, "crm_geografia_maestro_vigentes", normalizedClients,
            cancellationToken, "cliente_unico", "zona_geografica", "zona"))
            .Select(row => new OperationalGeography(Text(row.Data, "cliente_unico"), Text(row.Data, "zona_geografica", "zona"))).ToArray();
        var history = await ClientHistoryForClientsAsync(connection, normalizedClients, cancellationToken);
        return new(await SourceFingerprintAsync(connection, cancellationToken), [], [], portfolio, references, seeds, geography,
            await AgentsAsync(connection, cancellationToken), history,
            await NonPaymentSourceFingerprintAsync(connection, cancellationToken),
            await NonReferenceSourceFingerprintAsync(connection, cancellationToken));
    }

    public async Task<IReadOnlyList<string>> ReadPaymentClientIdsAsync(DateOnly? start, DateOnly? end,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT DISTINCT upper(btrim(cliente_unico::text))
            FROM crm_pagos_vigentes
            WHERE nullif(btrim(cliente_unico::text), '') IS NOT NULL
              AND (@start IS NULL OR fecha_recepcion >= @start)
              AND (@end IS NULL OR fecha_recepcion <= @end)
            ORDER BY 1;
            """, connection);
        command.Parameters.Add("start", NpgsqlDbType.Date).Value = (object?)start ?? DBNull.Value;
        command.Parameters.Add("end", NpgsqlDbType.Date).Value = (object?)end ?? DBNull.Value;
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var clients = new List<string>();
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!reader.IsDBNull(0)) clients.Add(reader.GetString(0));
            }
            return clients;
        }
        catch (PostgresException exception) when (exception.SqlState == "42P01")
        {
            throw new InvalidOperationException("Falta la vista crm_pagos_vigentes; carga y publica primero su fuente de pagos.", exception);
        }
    }

    public async Task<OperationalProcessingCurrent?> ReadCurrentMetadataAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT run.id_ejecucion, run.huella_fuentes, run.terminado_en, run.huella_fuentes_sin_pagos
            FROM crm_proceso_actual current
            JOIN crm_proceso_ejecuciones run ON run.id_ejecucion=current.id_ejecucion
            WHERE current.id=true;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var id = reader.GetGuid(0); var fingerprint = reader.GetString(1); var completed = Timestamp(reader.GetValue(2));
        return new OperationalProcessingCurrent(id, fingerprint, completed, NullableText(reader, 3));
    }

    public async Task<bool> TryEstablishPaymentIncrementalBaselineAsync(OperationalProcessingCurrent current,
        string nonPaymentFingerprint, DateOnly cutoff, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(connection, transaction, "SET LOCAL lock_timeout = '5s'; SELECT pg_advisory_xact_lock(831731, 3);", cancellationToken);

        // El corte heredado sólo puede reutilizarse si fue publicado después
        // de cualquier modificación de cartera/referencias/padrón/promesas.
        // Los pagos no se revisan aquí: precisamente son el alcance dirigido
        // y se validan de nuevo antes de publicar el corte nuevo.
        var sourceSuffix = $":{RuleVersion}:{cutoff:yyyyMMdd}";
        await using var command = new NpgsqlCommand("""
            WITH actual AS (
                SELECT current.id_ejecucion, current.actualizado_en
                FROM crm_proceso_actual current
                WHERE current.id=true
            )
            UPDATE crm_proceso_ejecuciones run
            SET huella_fuentes_sin_pagos=@fingerprint
            FROM actual
            WHERE run.id_ejecucion=actual.id_ejecucion
              AND run.id_ejecucion=@id
              AND run.huella_fuentes=@sourceFingerprint
              AND run.huella_fuentes_sin_pagos IS NULL
              AND right(run.huella_fuentes, char_length(@sourceSuffix))=@sourceSuffix
              AND NOT EXISTS (
                  SELECT 1 FROM crm_import_lotes lote
                  WHERE lote.vigente IS TRUE AND lote.conjunto <> 'pagos'
                    AND lote.cargado_en > actual.actualizado_en)
              AND NOT EXISTS (
                  SELECT 1 FROM crm_agent_directory directorio
                  WHERE directorio.updated_at > actual.actualizado_en)
              AND NOT EXISTS (
                  SELECT 1 FROM promesas promesa
                  WHERE greatest(promesa.fecha_creacion, coalesce(promesa.fecha_modificacion, promesa.fecha_creacion))
                        > actual.actualizado_en)
              AND NOT EXISTS (
                  SELECT 1 FROM promesas_historial historial
                  WHERE historial.registrado_en > actual.actualizado_en);
            """, connection, transaction);
        command.Parameters.AddWithValue("fingerprint", nonPaymentFingerprint);
        command.Parameters.AddWithValue("id", current.Id);
        command.Parameters.AddWithValue("sourceFingerprint", current.SourceFingerprint);
        command.Parameters.AddWithValue("sourceSuffix", sourceSuffix);
        var established = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        await transaction.CommitAsync(cancellationToken);
        return established;
    }

    public async Task<OperationalProcessingRun?> ReadCurrentAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var snapshot = await connection.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT run.id_ejecucion, run.huella_fuentes, run.terminado_en, run.huella_fuentes_sin_pagos
            FROM crm_proceso_actual current
            JOIN crm_proceso_ejecuciones run ON run.id_ejecucion=current.id_ejecucion
            WHERE current.id=true;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var id = reader.GetGuid(0); var fingerprint = reader.GetString(1); var completed = Timestamp(reader.GetValue(2));
        await reader.CloseAsync();
        return new OperationalProcessingRun(id, fingerprint, completed,
            new(await PortfolioAsync(connection, id, cancellationToken), await ContactsAsync(connection, id, cancellationToken), await PaymentsAsync(connection, id, cancellationToken),
                await ProcessedPromisesAsync(connection, id, cancellationToken)));
    }

    public async Task<OperationalProcessingRun> SaveAsync(string sourceFingerprint, string nonPaymentFingerprint,
        OperationalProcessingResult result,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(connection, transaction, "SET LOCAL lock_timeout = '5s'; SELECT pg_advisory_xact_lock(831731, 3);", cancellationToken);

        await using (var existing = new NpgsqlCommand("""
            SELECT run.id_ejecucion, run.terminado_en FROM crm_proceso_ejecuciones run
            JOIN crm_proceso_actual current ON current.id_ejecucion=run.id_ejecucion
            WHERE run.huella_fuentes=@fingerprint AND current.id=true;
            """, connection, transaction))
        {
            existing.Parameters.AddWithValue("fingerprint", sourceFingerprint);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var existingId = reader.GetGuid(0); var completed = reader.GetFieldValue<DateTimeOffset>(1);
                await reader.CloseAsync();
                await transaction.CommitAsync(cancellationToken);
                return new OperationalProcessingRun(existingId, sourceFingerprint, completed, result);
            }
        }

        var id = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO crm_proceso_ejecuciones (id_ejecucion, huella_fuentes, huella_fuentes_sin_pagos, version_reglas)
            VALUES (@id, @fingerprint, @nonPaymentFingerprint, @rules) RETURNING terminado_en;
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("fingerprint", sourceFingerprint);
            insert.Parameters.AddWithValue("nonPaymentFingerprint", nonPaymentFingerprint);
            insert.Parameters.AddWithValue("rules", RuleVersion);
            var completed = Timestamp((await insert.ExecuteScalarAsync(cancellationToken))!);
            await CopyPortfolioAsync(connection, id, result.Portfolio, cancellationToken);
            await CopyContactsAsync(connection, id, result.Contacts, cancellationToken);
            await CopyPaymentsAsync(connection, id, result.Payments, cancellationToken);
            await CopyPromisesAsync(connection, id, result.Promises, cancellationToken);
            await PublishClientAndContactHistoryAsync(connection, transaction, id, cancellationToken);
            await AuditAndApplyStatusesAsync(connection, transaction, id, cancellationToken: cancellationToken);
            await ApplyPaymentPromiseValidationOverridesAsync(connection, transaction, id, cancellationToken: cancellationToken);
            await using var publish = new NpgsqlCommand("""
                INSERT INTO crm_proceso_actual (id, id_ejecucion, actualizado_en)
                VALUES (true, @id, now())
                ON CONFLICT (id) DO UPDATE SET id_ejecucion=excluded.id_ejecucion, actualizado_en=excluded.actualizado_en;
                """, connection, transaction);
            publish.Parameters.AddWithValue("id", id);
            await publish.ExecuteNonQueryAsync(cancellationToken);
            await TrimRetainedSnapshotsAsync(connection, transaction, id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new OperationalProcessingRun(id, sourceFingerprint, completed, result);
        }
    }

    public async Task<OperationalProcessingRun> SavePaymentIncrementalAsync(string sourceFingerprint,
        string nonPaymentFingerprint, IReadOnlyCollection<string> clientIds, OperationalProcessingResult result,
        CancellationToken cancellationToken = default)
        => await SavePaymentIncrementalCoreAsync(sourceFingerprint, nonPaymentFingerprint, clientIds, result, false, cancellationToken);

    public async Task<OperationalProcessingRun> SavePaymentScopedAsync(string sourceFingerprint,
        string nonPaymentFingerprint, IReadOnlyCollection<string> clientIds, OperationalProcessingResult result,
        CancellationToken cancellationToken = default)
        => await SavePaymentIncrementalCoreAsync(sourceFingerprint, nonPaymentFingerprint, clientIds, result, true, cancellationToken);

    public async Task<OperationalProcessingRun> SaveReferencesIncrementalAsync(string sourceFingerprint,
        string nonPaymentFingerprint, string nonReferenceFingerprint, IReadOnlyCollection<string> clientIds,
        OperationalProcessingResult result, CancellationToken cancellationToken = default)
    {
        var normalizedClients = NormalizedClients(clientIds);
        if (normalizedClients.Length == 0)
            throw new InvalidOperationException("El recálculo dirigido requiere al menos un cliente.");

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(connection, transaction, "SET LOCAL lock_timeout = '5s'; SELECT pg_advisory_xact_lock(831731, 3);", cancellationToken);

        Guid previousId;
        DateTimeOffset? previousCompleted = null;
        await using (var current = new NpgsqlCommand("""
            SELECT run.id_ejecucion, run.huella_fuentes, run.terminado_en
            FROM crm_proceso_actual actual
            JOIN crm_proceso_ejecuciones run ON run.id_ejecucion=actual.id_ejecucion
            WHERE actual.id=true;
            """, connection, transaction))
        {
            await using var reader = await current.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new OperationalProcessingFullRebuildRequiredException("No existe un corte previo para conservar durante la carga de referencias.");
            previousId = reader.GetGuid(0);
            if (reader.GetString(1) == sourceFingerprint) previousCompleted = Timestamp(reader.GetValue(2));
        }
        if (previousCompleted is not null)
        {
            var counts = await CountsAsync(connection, transaction, previousId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new OperationalProcessingRun(previousId, sourceFingerprint, previousCompleted.Value, result, counts);
        }

        var currentBase = await NonReferenceSourceFingerprintAsync(connection, transaction, cancellationToken);
        if (!nonReferenceFingerprint.StartsWith($"{currentBase}:{RuleVersion}:", StringComparison.Ordinal))
            throw new OperationalProcessingFullRebuildRequiredException(
                "Cambió una fuente ajena a referencias durante la carga dirigida.");

        // No marcar como procesados pagos/cartera/promesas que llegaron antes
        // de estas referencias pero aún no pertenecen al corte anterior.
        await using (var baseline = new NpgsqlCommand("""
            SELECT right(run.huella_fuentes, length(@suffix))=@suffix
              AND NOT EXISTS (SELECT 1 FROM crm_import_lotes lote
                  WHERE lote.vigente AND lote.conjunto <> 'referencias' AND lote.cargado_en > run.terminado_en)
              AND NOT EXISTS (SELECT 1 FROM crm_agent_directory d WHERE d.updated_at > run.terminado_en)
              AND NOT EXISTS (SELECT 1 FROM promesas p
                  WHERE greatest(p.fecha_creacion, p.fecha_modificacion) > run.terminado_en)
              AND NOT EXISTS (SELECT 1 FROM promesas_historial h WHERE h.registrado_en > run.terminado_en)
            FROM crm_proceso_ejecuciones run WHERE id_ejecucion=@previousId;
            """, connection, transaction))
        {
            baseline.Parameters.AddWithValue("previousId", previousId);
            baseline.Parameters.AddWithValue("suffix", sourceFingerprint[sourceFingerprint.IndexOf(':')..]);
            if (await baseline.ExecuteScalarAsync(cancellationToken) is not true
                || !await PaymentScopeIsCompleteAsync(connection, transaction, previousId, [], cancellationToken))
                throw new OperationalProcessingFullRebuildRequiredException("El corte anterior tiene cambios pendientes ajenos a referencias.");
        }

        var id = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO crm_proceso_ejecuciones (id_ejecucion, huella_fuentes, huella_fuentes_sin_pagos, version_reglas)
            VALUES (@id, @fingerprint, @nonPaymentFingerprint, @rules) RETURNING terminado_en;
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("fingerprint", sourceFingerprint);
            insert.Parameters.AddWithValue("nonPaymentFingerprint", nonPaymentFingerprint);
            insert.Parameters.AddWithValue("rules", RuleVersion);
            var completed = Timestamp((await insert.ExecuteScalarAsync(cancellationToken))!);
            await CopyUnchangedSnapshotAsync(connection, transaction, previousId, id, normalizedClients, cancellationToken, true);
            var positionOffset = await NextContactPositionAsync(connection, transaction, id, cancellationToken);
            await CopyContactsAsync(connection, id, result.Contacts, cancellationToken, positionOffset);
            await PublishContactHistoryAsync(connection, transaction, id, normalizedClients, cancellationToken);
            await ApplyPaymentPromiseValidationOverridesAsync(connection, transaction, id, cancellationToken: cancellationToken);
            await using var publish = new NpgsqlCommand("""
                INSERT INTO crm_proceso_actual (id, id_ejecucion, actualizado_en)
                VALUES (true, @id, now())
                ON CONFLICT (id) DO UPDATE SET id_ejecucion=excluded.id_ejecucion, actualizado_en=excluded.actualizado_en;
                """, connection, transaction);
            publish.Parameters.AddWithValue("id", id);
            await publish.ExecuteNonQueryAsync(cancellationToken);
            var counts = await CountsAsync(connection, transaction, id, cancellationToken);
            await TrimRetainedSnapshotsAsync(connection, transaction, id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new OperationalProcessingRun(id, sourceFingerprint, completed, result, counts);
        }
    }

    private async Task<OperationalProcessingRun> SavePaymentIncrementalCoreAsync(string sourceFingerprint,
        string nonPaymentFingerprint, IReadOnlyCollection<string> clientIds, OperationalProcessingResult result,
        bool allowPartialPaymentScope, CancellationToken cancellationToken)
    {
        var normalizedClients = NormalizedClients(clientIds);
        if (normalizedClients.Length == 0)
            throw new InvalidOperationException("El recálculo dirigido requiere al menos un cliente.");

        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync(connection, transaction, "SET LOCAL lock_timeout = '5s'; SELECT pg_advisory_xact_lock(831731, 3);", cancellationToken);

        Guid previousId;
        DateTimeOffset? previousCompleted = null;
        await using (var current = new NpgsqlCommand("""
            SELECT run.id_ejecucion, run.huella_fuentes, run.terminado_en
            FROM crm_proceso_actual actual
            JOIN crm_proceso_ejecuciones run ON run.id_ejecucion=actual.id_ejecucion
            WHERE actual.id=true;
            """, connection, transaction))
        {
            await using var reader = await current.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("No existe un corte previo para conservar durante el recálculo dirigido.");
            previousId = reader.GetGuid(0);
            if (reader.GetString(1) == sourceFingerprint) previousCompleted = Timestamp(reader.GetValue(2));
        }
        if (previousCompleted is not null)
        {
            var counts = await CountsAsync(connection, transaction, previousId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new OperationalProcessingRun(previousId, sourceFingerprint, previousCompleted.Value, result, counts);
        }
        var currentNonPaymentSource = await NonPaymentSourceFingerprintAsync(connection, transaction, cancellationToken);
        if (!nonPaymentFingerprint.StartsWith($"{currentNonPaymentSource}:{RuleVersion}:", StringComparison.Ordinal))
            throw new OperationalProcessingFullRebuildRequiredException(
                "Cambió una fuente ajena a pagos durante el recálculo dirigido.");
        if (!allowPartialPaymentScope
            && !await PaymentScopeIsCompleteAsync(connection, transaction, previousId, normalizedClients, cancellationToken))
            throw new OperationalProcessingFullRebuildRequiredException(
                "Llegaron o cambiaron pagos fuera del alcance de la carga dirigida.");

        var id = Guid.NewGuid();
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO crm_proceso_ejecuciones (id_ejecucion, huella_fuentes, huella_fuentes_sin_pagos, version_reglas)
            VALUES (@id, @fingerprint, @nonPaymentFingerprint, @rules) RETURNING terminado_en;
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("fingerprint", sourceFingerprint);
            insert.Parameters.AddWithValue("nonPaymentFingerprint", nonPaymentFingerprint);
            insert.Parameters.AddWithValue("rules", RuleVersion);
            var completed = Timestamp((await insert.ExecuteScalarAsync(cancellationToken))!);

            await CopyUnchangedSnapshotAsync(connection, transaction, previousId, id, normalizedClients, cancellationToken);
            await CopyPaymentsAsync(connection, id, result.Payments, cancellationToken);
            await CopyPromisesAsync(connection, id, result.Promises, cancellationToken);
            // Pagos y recálculos dirigidos no cambian cartera ni contactos.
            // Evitamos recorrer y reescribir el historial global en cada carga;
            // sólo se actualizan los estados de promesa de los clientes afectados.
            await AuditAndApplyStatusesAsync(connection, transaction, id, normalizedClients, cancellationToken);
            await ApplyPaymentPromiseValidationOverridesAsync(connection, transaction, id, normalizedClients, cancellationToken);
            await using var publish = new NpgsqlCommand("""
                INSERT INTO crm_proceso_actual (id, id_ejecucion, actualizado_en)
                VALUES (true, @id, now())
                ON CONFLICT (id) DO UPDATE SET id_ejecucion=excluded.id_ejecucion, actualizado_en=excluded.actualizado_en;
                """, connection, transaction);
            publish.Parameters.AddWithValue("id", id);
            await publish.ExecuteNonQueryAsync(cancellationToken);
            var counts = await CountsAsync(connection, transaction, id, cancellationToken);
            await TrimRetainedSnapshotsAsync(connection, transaction, id, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new OperationalProcessingRun(id, sourceFingerprint, completed, result, counts);
        }
    }

    private static async Task<IReadOnlyList<OperationalPromise>> PromisesAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id_promesa,
                   CASE WHEN lower(coalesce(origen, 'Ascendra')) <> 'ascendra'
                             AND nullif(btrim(id_promesa_origen), '') IS NOT NULL
                        THEN btrim(id_promesa_origen)
                        ELSE 'ASC-' || lpad(id_promesa::text, 6, '0') END,
                   CASE WHEN lower(coalesce(origen, 'Ascendra')) = 'ascendra' THEN id_promesa ELSE NULL END,
                   cliente_unico, numero_cliente, agente, usu_alta, fecha_promesa,
                   monto_inicial, monto_semanal, tipo_promesa, numero_semanas,
                   fecha_creacion AT TIME ZONE 'America/Mexico_City'
            FROM promesas ORDER BY fecha_creacion, id_promesa;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<OperationalPromise>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new(reader.GetInt32(0), reader.GetString(1), NullableInt(reader, 2), NullableText(reader, 3),
                NullableText(reader, 4), NullableText(reader, 5), NullableText(reader, 6), NullableDate(reader, 7),
                NullableDecimal(reader, 8), NullableDecimal(reader, 9), NullableText(reader, 10), NullableInt(reader, 11),
                reader.IsDBNull(12) ? null : reader.GetDateTime(12)));
        }
        return rows;
    }

    private static async Task<IReadOnlyList<OperationalPromise>> PromisesForClientsAsync(NpgsqlConnection connection,
        string[] clientIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id_promesa,
                   CASE WHEN lower(coalesce(origen, 'Ascendra')) <> 'ascendra'
                             AND nullif(btrim(id_promesa_origen), '') IS NOT NULL
                        THEN btrim(id_promesa_origen)
                        ELSE 'ASC-' || lpad(id_promesa::text, 6, '0') END,
                   CASE WHEN lower(coalesce(origen, 'Ascendra')) = 'ascendra' THEN id_promesa ELSE NULL END,
                   cliente_unico, numero_cliente, agente, usu_alta, fecha_promesa,
                   monto_inicial, monto_semanal, tipo_promesa, numero_semanas,
                   fecha_creacion AT TIME ZONE 'America/Mexico_City'
            FROM promesas
            WHERE upper(btrim(coalesce(cliente_unico, ''))) = ANY(@clients)
            ORDER BY fecha_creacion, id_promesa;
            """, connection);
        command.Parameters.AddWithValue("clients", NpgsqlDbType.Array | NpgsqlDbType.Text, clientIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<OperationalPromise>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new(reader.GetInt32(0), reader.GetString(1), NullableInt(reader, 2), NullableText(reader, 3),
                NullableText(reader, 4), NullableText(reader, 5), NullableText(reader, 6), NullableDate(reader, 7),
                NullableDecimal(reader, 8), NullableDecimal(reader, 9), NullableText(reader, 10), NullableInt(reader, 11),
                reader.IsDBNull(12) ? null : reader.GetDateTime(12)));
        }
        return rows;
    }

    private static async Task<string> SourceFingerprintAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
        => await SourceFingerprintAsync(connection, includePayments: true, transaction: null, cancellationToken);

    private static async Task<string> NonPaymentSourceFingerprintAsync(NpgsqlConnection connection,
        CancellationToken cancellationToken)
        => await SourceFingerprintAsync(connection, includePayments: false, transaction: null, cancellationToken);

    private static async Task<string> NonReferenceSourceFingerprintAsync(NpgsqlConnection connection,
        CancellationToken cancellationToken)
        => await SourceFingerprintAsync(connection, includePayments: false, includeReferences: false, transaction: null, cancellationToken);

    private static async Task<string> NonReferenceSourceFingerprintAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
        => await SourceFingerprintAsync(connection, includePayments: false, includeReferences: false, transaction, cancellationToken);

    private static async Task<string> NonPaymentSourceFingerprintAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
        => await SourceFingerprintAsync(connection, includePayments: false, transaction, cancellationToken);

    private static async Task<string> SourceFingerprintAsync(NpgsqlConnection connection, bool includePayments,
        NpgsqlTransaction? transaction, CancellationToken cancellationToken)
        => await SourceFingerprintAsync(connection, includePayments, includeReferences: true, transaction, cancellationToken);

    private static async Task<string> SourceFingerprintAsync(NpgsqlConnection connection, bool includePayments,
        bool includeReferences, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var sourceFilter = string.Join(" AND ", new[]
        {
            includePayments ? string.Empty : "conjunto <> 'pagos'",
            includeReferences ? string.Empty : "conjunto <> 'referencias'"
        }.Where(value => value.Length > 0));
        var lotFilter = sourceFilter.Length == 0 ? string.Empty : $" AND {sourceFilter}";
        var manualReference = includeReferences
            ? "coalesce((SELECT md5(coalesce(string_agg(md5(to_jsonb(referencia)::text), '' ORDER BY _id), '')) FROM crm_referencias_manuales referencia), '')"
            : "''";
        await using var command = new NpgsqlCommand("""
            SELECT md5(concat_ws('|',
                coalesce((SELECT string_agg(conjunto || ':' || clave_origen || ':' || sha256, '|' ORDER BY conjunto, clave_origen)
                          FROM crm_import_lotes
                          WHERE vigente IS TRUE AND conjunto IN ('pagos', 'cartera', 'referencias', 'referencias_acumuladas',
                              'contactos', 'catalogo_agentes', 'geografia_maestro')%SOURCE_FILTER%), ''),
                coalesce((SELECT md5(coalesce(string_agg(md5(to_jsonb(directorio)::text), '' ORDER BY id), ''))
                          FROM crm_agent_directory directorio), ''),
                coalesce((SELECT md5(coalesce(string_agg(md5((to_jsonb(p) - 'estatus')::text), '' ORDER BY id_promesa), ''))
                          FROM promesas p), ''),
                %MANUAL_REFERENCE%));
            """.Replace("%SOURCE_FILTER%", lotFilter, StringComparison.Ordinal)
                .Replace("%MANUAL_REFERENCE%", manualReference, StringComparison.Ordinal), connection, transaction);
        return (string)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<IReadOnlyDictionary<string, string>> CanonicalAgentNamesAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT btrim(id), concat_ws(' ', nullif(btrim(first_name), ''),
                nullif(btrim(paternal_surname), ''), nullif(btrim(maternal_surname), ''))
            FROM crm_agent_directory
            WHERE nullif(btrim(id), '') IS NOT NULL;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = TextNormalization.AgentId(reader.GetString(0));
            var name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1).Trim();
            if (id.Length > 0 && name.Length > 0) names[id] = name;
        }
        return names;
    }

    private static async Task<IReadOnlyList<OperationalAgent>> AgentsAsync(NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        var canonicalAgentNames = await CanonicalAgentNamesAsync(connection, cancellationToken);
        var rawAgentRows = await RawRowsAsync(connection, "crm_catalogo_agentes_vigentes", cancellationToken,
            "agente_id", "id_agente", "id", "agente", "nombre");
        var rawAgentIds = rawAgentRows
            .Select(row => TextNormalization.AgentId(Text(row.Data, "agente_id", "id_agente", "id")))
            .Where(id => id.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // El catálogo importado es evidencia de origen y puede venir abreviado.
        // Para el corte se usa el padrón por ID; si aún no existe la persona en
        // él, se conserva el texto de origen como respaldo.
        return rawAgentRows.Select(row =>
        {
            var id = Text(row.Data, "agente_id", "id_agente", "id");
            var normalizedId = TextNormalization.AgentId(id);
            return new OperationalAgent(id, canonicalAgentNames.TryGetValue(normalizedId, out var name)
                ? name
                : Text(row.Data, "agente", "nombre"));
        }).Concat(canonicalAgentNames
            .Where(entry => !rawAgentIds.Contains(entry.Key))
            .Select(entry => new OperationalAgent(entry.Key, entry.Value)))
            .ToArray();
    }

    private static Task<IReadOnlyList<RawRow>> RawRowsAsync(NpgsqlConnection connection, string view,
        CancellationToken cancellationToken, params string[] fields) =>
        ReadRowsAsync(connection, view, null, fields, optional: false, cancellationToken);

    private static Task<IReadOnlyList<RawRow>> RawRowsForClientsAsync(NpgsqlConnection connection, string view,
        string[] clientIds, CancellationToken cancellationToken, params string[] fields) =>
        ReadRowsAsync(connection, view, clientIds, fields, optional: false, cancellationToken);

    private static Task<IReadOnlyList<RawRow>> RawRowsIfExistsAsync(NpgsqlConnection connection, string view,
        CancellationToken cancellationToken, params string[] fields) =>
        ReadRowsAsync(connection, view, null, fields, optional: true, cancellationToken);

    private static Task<IReadOnlyList<RawRow>> RawRowsForClientsIfExistsAsync(NpgsqlConnection connection,
        string view, string[] clientIds, CancellationToken cancellationToken, params string[] fields) =>
        ReadRowsAsync(connection, view, clientIds, fields, optional: true, cancellationToken);

    private static async Task<IReadOnlyList<RawRow>> ReadRowsAsync(NpgsqlConnection connection, string view,
        string[]? clientIds, string[] fields, bool optional, CancellationToken cancellationToken)
    {
        // Las fuentes antiguas pueden omitir columnas opcionales. Consultar sus
        // nombres evita convertir toda la fila a JSON una vez por cada campo.
        var available = new HashSet<string>(StringComparer.Ordinal);
        await using (var columns = new NpgsqlCommand("""
            SELECT attname FROM pg_catalog.pg_attribute
            WHERE attrelid=to_regclass(@view) AND attnum > 0 AND NOT attisdropped;
            """, connection))
        {
            columns.Parameters.AddWithValue("view", $"public.{view}");
            await using var reader = await columns.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) available.Add(reader.GetString(0));
        }
        if (available.Count == 0)
        {
            if (optional) return [];
            throw new InvalidOperationException($"Falta la vista {view}; carga y publica primero su fuente operativa.");
        }

        // Tanto la vista como los campos vienen de las listas fijas de este repositorio.
        var json = string.Join(", ", fields.Where(available.Contains).Select(field => $"'{field}', fila.\"{field}\""));
        var filter = clientIds is null ? string.Empty :
            "WHERE upper(btrim(coalesce(fila.cliente_unico::text, ''))) = ANY(@clients)";
        await using var command = new NpgsqlCommand($"""
            SELECT _id, jsonb_strip_nulls(jsonb_build_object({json}))::text
            FROM public.{view} fila {filter} ORDER BY _id;
            """, connection);
        if (clientIds is not null)
            command.Parameters.AddWithValue("clients", NpgsqlDbType.Array | NpgsqlDbType.Text, clientIds);
        await using var data = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<RawRow>();
        while (await data.ReadAsync(cancellationToken))
        {
            using var document = JsonDocument.Parse(data.GetString(1));
            rows.Add(new(data.GetInt64(0), document.RootElement.Clone()));
        }
        return rows;
    }
    /// <summary>
    /// Perfil que sobrevivió a cortes diarios anteriores. No decide si un
    /// cliente sigue activo: sólo evita perder su contexto cuando ya no viene
    /// en la cartera vigente.
    /// </summary>
    private static async Task<IReadOnlyList<OperationalClientHistory>> ClientHistoryAsync(NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT cliente_unico, nombre_cliente_ultimo, producto_ultimo, saldo_total_ultimo, zona_geografica_ultima
            FROM crm_clientes_operativos
            WHERE nullif(btrim(cliente_unico), '') IS NOT NULL;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<OperationalClientHistory>();
        while (await reader.ReadAsync(cancellationToken)) rows.Add(new(NullableText(reader, 0), NullableText(reader, 1),
            NullableText(reader, 2), NullableDecimal(reader, 3), NullableText(reader, 4)));
        return rows;
    }

    private static async Task<IReadOnlyList<OperationalClientHistory>> ClientHistoryForClientsAsync(NpgsqlConnection connection,
        string[] clientIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT cliente_unico, nombre_cliente_ultimo, producto_ultimo, saldo_total_ultimo, zona_geografica_ultima
            FROM crm_clientes_operativos
            WHERE upper(btrim(coalesce(cliente_unico, ''))) = ANY(@clients);
            """, connection);
        command.Parameters.AddWithValue("clients", NpgsqlDbType.Array | NpgsqlDbType.Text, clientIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<OperationalClientHistory>();
        while (await reader.ReadAsync(cancellationToken)) rows.Add(new(NullableText(reader, 0), NullableText(reader, 1),
            NullableText(reader, 2), NullableDecimal(reader, 3), NullableText(reader, 4)));
        return rows;
    }

    private static async Task<IReadOnlyList<ProcessedContact>> ContactsAsync(NpgsqlConnection connection, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT contacto.cliente_unico, contacto.telefono, contacto.nombre_referencia, contacto.parentesco,
                   COALESCE(cliente.nombre_cliente_ultimo, ''),
                   COALESCE(cliente.producto_ultimo, ''),
                   cliente.saldo_total_ultimo,
                   CASE WHEN cliente.activo THEN 'Activo' ELSE 'Inactivo' END, contacto.origen
            FROM crm_contactos_operativos contacto
            JOIN crm_clientes_operativos cliente ON cliente.cliente_unico=contacto.cliente_unico
            ORDER BY contacto.cliente_unico, contacto.telefono, contacto.origen, contacto.nombre_referencia, contacto.parentesco;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<ProcessedContact>();
        while (await reader.ReadAsync(cancellationToken)) rows.Add(new(NullableText(reader, 0) ?? string.Empty,
            NullableText(reader, 1) ?? string.Empty, NullableText(reader, 2) ?? string.Empty, NullableText(reader, 3) ?? string.Empty,
            NullableText(reader, 4) ?? string.Empty, NullableText(reader, 5) ?? string.Empty, NullableDecimal(reader, 6),
            NullableText(reader, 7) ?? string.Empty, NullableText(reader, 8) ?? string.Empty));
        return rows;
    }

    private static async Task<IReadOnlyList<ProcessedPortfolio>> PortfolioAsync(NpgsqlConnection connection, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT cliente_unico, nombre_cliente, producto, saldo_total, estatus, dia_pago, zona_geografica,
                   telefonos::text FROM crm_proceso_cartera WHERE id_ejecucion=@id ORDER BY posicion;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<ProcessedPortfolio>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var phones = reader.IsDBNull(7) ? Array.Empty<string>() : JsonSerializer.Deserialize<string[]>(reader.GetString(7)) ?? Array.Empty<string>();
            rows.Add(new(NullableText(reader, 0) ?? string.Empty, NullableText(reader, 1) ?? string.Empty,
                NullableText(reader, 2) ?? string.Empty, NullableDecimal(reader, 3), NullableText(reader, 4) ?? string.Empty,
                NullableText(reader, 5) ?? string.Empty, NullableText(reader, 6) ?? string.Empty, phones));
        }
        return rows;
    }

    private static async Task<IReadOnlyList<ProcessedPayment>> PaymentsAsync(NpgsqlConnection connection, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT pago.id_pago_origen, pago.cliente_unico, pago.fecha_recepcion, raw.fecha_recepcion::timestamp,
                   pago.recuperacion_por_gestion, pago.semana,
                   pago.producto, pago.concepto_calculo, pago.plan_de_pago, pago.zona_geografica, pago.agente, pago.agente_id,
                   pago.nombre_cliente, pago.dia_semana, pago.id_promesa_asignada, pago.id_promesa_base, pago.tipo_asignacion
            FROM crm_proceso_pagos pago
            LEFT JOIN crm_pagos_vigentes raw ON raw._id=pago.id_pago_origen
            WHERE pago.id_ejecucion=@id ORDER BY pago.id_pago_origen;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<ProcessedPayment>();
        while (await reader.ReadAsync(cancellationToken)) rows.Add(new(reader.GetInt64(0), NullableText(reader, 1) ?? string.Empty,
            NullableDate(reader, 2), NullableDecimal(reader, 4), NullableInt(reader, 5), NullableText(reader, 6) ?? string.Empty,
            NullableText(reader, 7) ?? string.Empty, NullableText(reader, 8) ?? string.Empty, NullableText(reader, 9) ?? string.Empty,
            NullableText(reader, 10) ?? string.Empty, NullableText(reader, 11) ?? string.Empty, NullableText(reader, 12) ?? string.Empty,
            NullableText(reader, 13) ?? string.Empty, NullableText(reader, 14) ?? string.Empty, NullableInt(reader, 15),
            NullableText(reader, 16) ?? string.Empty, NullableDateTime(reader, 3)));
        return rows;
    }

    private static async Task<IReadOnlyList<ProcessedPromise>> ProcessedPromisesAsync(NpgsqlConnection connection, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id_promesa_base, id_promesa, id_promesa_ascendra, cliente_unico, nombre_cliente,
                   numero_cliente, agente, agente_id, fecha_promesa, monto_inicial, monto_semanal,
                   tipo_promesa, numero_semanas, fecha_creacion, estatus
            FROM crm_proceso_promesas WHERE id_ejecucion=@id ORDER BY id_promesa_base;
            """, connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<ProcessedPromise>();
        while (await reader.ReadAsync(cancellationToken)) rows.Add(new(reader.GetInt32(0), NullableText(reader, 1) ?? string.Empty,
            NullableInt(reader, 2), NullableText(reader, 3) ?? string.Empty, NullableText(reader, 4) ?? string.Empty,
            NullableText(reader, 5) ?? string.Empty, NullableText(reader, 6) ?? string.Empty, NullableText(reader, 7) ?? string.Empty,
            NullableDate(reader, 8), NullableDecimal(reader, 9), NullableDecimal(reader, 10), NullableText(reader, 11) ?? string.Empty,
            NullableInt(reader, 12), reader.IsDBNull(13) ? null : reader.GetDateTime(13), NullableText(reader, 14) ?? string.Empty));
        return rows;
    }

    private static async Task CopyContactsAsync(NpgsqlConnection connection, Guid id, IReadOnlyList<ProcessedContact> rows,
        CancellationToken cancellationToken, int positionOffset = 0)
    {
        await using var copy = await connection.BeginBinaryImportAsync("""
            COPY crm_proceso_contactos (id_ejecucion, posicion, cliente_unico, telefono, nombre_referencia, parentesco,
                nombre_cliente, producto, saldo_total, estatus, origen) FROM STDIN (FORMAT BINARY)
            """, cancellationToken);
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index]; await copy.StartRowAsync(cancellationToken);
            await copy.WriteAsync(id, NpgsqlDbType.Uuid, cancellationToken); await copy.WriteAsync(positionOffset + index, NpgsqlDbType.Integer, cancellationToken);
            await WriteNullableAsync(copy, row.ClientId, NpgsqlDbType.Text, cancellationToken); await WriteNullableAsync(copy, row.Phone, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.ReferenceName, NpgsqlDbType.Text, cancellationToken); await WriteNullableAsync(copy, row.Relationship, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.ClientName, NpgsqlDbType.Text, cancellationToken); await WriteNullableAsync(copy, row.Product, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.TotalBalance, NpgsqlDbType.Numeric, cancellationToken); await WriteNullableAsync(copy, row.Status, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.Source, NpgsqlDbType.Text, cancellationToken);
        }
        await copy.CompleteAsync(cancellationToken);
    }

    private static async Task CopyPortfolioAsync(NpgsqlConnection connection, Guid id, IReadOnlyList<ProcessedPortfolio> rows, CancellationToken cancellationToken)
    {
        await using var copy = await connection.BeginBinaryImportAsync("""
            COPY crm_proceso_cartera (id_ejecucion, posicion, cliente_unico, nombre_cliente, producto, saldo_total,
                estatus, dia_pago, zona_geografica, telefonos) FROM STDIN (FORMAT BINARY)
            """, cancellationToken);
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index]; await copy.StartRowAsync(cancellationToken);
            await copy.WriteAsync(id, NpgsqlDbType.Uuid, cancellationToken); await copy.WriteAsync(index, NpgsqlDbType.Integer, cancellationToken);
            await WriteNullableAsync(copy, row.ClientId, NpgsqlDbType.Text, cancellationToken); await WriteNullableAsync(copy, row.ClientName, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.Product, NpgsqlDbType.Text, cancellationToken); await WriteNullableAsync(copy, row.TotalBalance, NpgsqlDbType.Numeric, cancellationToken);
            await WriteNullableAsync(copy, row.Status, NpgsqlDbType.Text, cancellationToken); await WriteNullableAsync(copy, row.PaymentDay, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.Zone, NpgsqlDbType.Text, cancellationToken);
            await copy.WriteAsync(JsonSerializer.Serialize(row.Phones), NpgsqlDbType.Jsonb, cancellationToken);
        }
        await copy.CompleteAsync(cancellationToken);
    }

    private static async Task CopyPaymentsAsync(NpgsqlConnection connection, Guid id, IReadOnlyList<ProcessedPayment> rows, CancellationToken cancellationToken)
    {
        await using var copy = await connection.BeginBinaryImportAsync("""
            COPY crm_proceso_pagos (id_ejecucion, id_pago_origen, cliente_unico, fecha_recepcion, recuperacion_por_gestion,
                semana, producto, concepto_calculo, plan_de_pago, zona_geografica, agente, agente_id, nombre_cliente,
                dia_semana, id_promesa_asignada, id_promesa_base, tipo_asignacion) FROM STDIN (FORMAT BINARY)
            """, cancellationToken);
        foreach (var row in rows)
        {
            await copy.StartRowAsync(cancellationToken); await copy.WriteAsync(id, NpgsqlDbType.Uuid, cancellationToken);
            await copy.WriteAsync(row.SourceId, NpgsqlDbType.Bigint, cancellationToken); await WriteNullableAsync(copy, row.ClientId, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.ReceivedOn, NpgsqlDbType.Date, cancellationToken); await WriteNullableAsync(copy, row.Recovery, NpgsqlDbType.Numeric, cancellationToken);
            await WriteNullableAsync(copy, row.Week, NpgsqlDbType.Integer, cancellationToken); await WriteNullableAsync(copy, row.Product, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.Concept, NpgsqlDbType.Text, cancellationToken); await WriteNullableAsync(copy, row.PaymentPlan, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.Zone, NpgsqlDbType.Text, cancellationToken); await WriteNullableAsync(copy, row.Agent, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.AgentId, NpgsqlDbType.Text, cancellationToken); await WriteNullableAsync(copy, row.ClientName, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.Day, NpgsqlDbType.Text, cancellationToken); await WriteNullableAsync(copy, row.PromiseId, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.DatabasePromiseId, NpgsqlDbType.Integer, cancellationToken); await WriteNullableAsync(copy, row.AssignmentType, NpgsqlDbType.Text, cancellationToken);
        }
        await copy.CompleteAsync(cancellationToken);
    }

    private static async Task CopyPromisesAsync(NpgsqlConnection connection, Guid id, IReadOnlyList<ProcessedPromise> rows, CancellationToken cancellationToken)
    {
        await using var copy = await connection.BeginBinaryImportAsync("""
            COPY crm_proceso_promesas (id_ejecucion, id_promesa_base, id_promesa, id_promesa_ascendra, cliente_unico,
                nombre_cliente, numero_cliente, agente, agente_id, fecha_promesa, monto_inicial, monto_semanal,
                tipo_promesa, numero_semanas, fecha_creacion, estatus) FROM STDIN (FORMAT BINARY)
            """, cancellationToken);
        foreach (var row in rows)
        {
            await copy.StartRowAsync(cancellationToken); await copy.WriteAsync(id, NpgsqlDbType.Uuid, cancellationToken);
            await copy.WriteAsync(row.DatabasePromiseId, NpgsqlDbType.Integer, cancellationToken); await WriteNullableAsync(copy, row.VisibleId, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.AscendraRegistrationId, NpgsqlDbType.Integer, cancellationToken); await WriteNullableAsync(copy, row.ClientId, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.ClientName, NpgsqlDbType.Text, cancellationToken); await WriteNullableAsync(copy, row.ClientNumber, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.Agent, NpgsqlDbType.Text, cancellationToken); await WriteNullableAsync(copy, row.AgentId, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.PromiseDate, NpgsqlDbType.Date, cancellationToken); await WriteNullableAsync(copy, row.InitialAmount, NpgsqlDbType.Numeric, cancellationToken);
            await WriteNullableAsync(copy, row.WeeklyAmount, NpgsqlDbType.Numeric, cancellationToken); await WriteNullableAsync(copy, row.PromiseType, NpgsqlDbType.Text, cancellationToken);
            await WriteNullableAsync(copy, row.NumberOfWeeks, NpgsqlDbType.Integer, cancellationToken); await WriteNullableAsync(copy, row.CreatedAt, NpgsqlDbType.Timestamp, cancellationToken);
            await WriteNullableAsync(copy, row.Status, NpgsqlDbType.Text, cancellationToken);
        }
        await copy.CompleteAsync(cancellationToken);
    }

    /// <summary>
    /// Bajo el mismo candado que publica el corte, confirma que el cambio de
    /// fuentes se limita al alcance solicitado. Impide publicar una huella que
    /// ya incluya una segunda carga concurrente de pagos sin recalcularla.
    /// </summary>
    private static async Task<bool> PaymentScopeIsCompleteAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid previousId, string[] clientIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT NOT EXISTS (
                SELECT 1
                FROM crm_pagos_vigentes raw
                LEFT JOIN crm_proceso_pagos previo
                  ON previo.id_ejecucion=@previousId AND previo.id_pago_origen=raw._id
                WHERE previo.id_pago_origen IS NULL
                  AND NOT (upper(btrim(coalesce(raw.cliente_unico::text, ''))) = ANY(@clients))
            )
            AND NOT EXISTS (
                SELECT 1
                FROM crm_proceso_pagos previo
                WHERE previo.id_ejecucion=@previousId
                  AND NOT (upper(btrim(coalesce(previo.cliente_unico, ''))) = ANY(@clients))
                  AND NOT EXISTS (
                      SELECT 1 FROM crm_pagos_vigentes raw WHERE raw._id=previo.id_pago_origen
                  )
            );
            """, connection, transaction);
        command.Parameters.AddWithValue("previousId", previousId);
        command.Parameters.AddWithValue("clients", NpgsqlDbType.Array | NpgsqlDbType.Text, clientIds);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>
    /// El corte sigue siendo completo y auditable. PostgreSQL copia sus filas
    /// sin moverlas al proceso web; sólo pagos/promesas de los clientes
    /// afectados se sustituyen por el resultado recalculado.
    /// </summary>
    private static async Task CopyUnchangedSnapshotAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid previousId, Guid id, string[] clientIds, CancellationToken cancellationToken, bool excludeContacts = false)
    {
        const string clients = "upper(btrim(coalesce(cliente_unico, ''))) = ANY(@clients)";
        // Una carga de referencias sólo sustituye contactos. Conserva TODOS
        // los pagos y promesas, incluso los de los clientes de esa referencia.
        var paymentFilter = excludeContacts ? string.Empty : $" AND NOT ({clients})";
        var contactCopy = excludeContacts ? $"""
            INSERT INTO crm_proceso_contactos (id_ejecucion, posicion, cliente_unico, telefono, nombre_referencia,
                parentesco, nombre_cliente, producto, saldo_total, estatus, origen)
            SELECT @id, posicion, cliente_unico, telefono, nombre_referencia, parentesco, nombre_cliente, producto,
                   saldo_total, estatus, origen
            FROM crm_proceso_contactos WHERE id_ejecucion=@previousId AND NOT ({clients});
            """ : """
            INSERT INTO crm_proceso_contactos (id_ejecucion, posicion, cliente_unico, telefono, nombre_referencia,
                parentesco, nombre_cliente, producto, saldo_total, estatus, origen)
            SELECT @id, posicion, cliente_unico, telefono, nombre_referencia, parentesco, nombre_cliente, producto,
                   saldo_total, estatus, origen
            FROM crm_proceso_contactos WHERE id_ejecucion=@previousId;
            """;
        if (excludeContacts)
            await ExecuteAsync(connection, transaction, contactCopy, cancellationToken,
                ("id", id), ("previousId", previousId), ("clients", clientIds));
        else
            await ExecuteAsync(connection, transaction, contactCopy, cancellationToken,
                ("id", id), ("previousId", previousId));
        await ExecuteAsync(connection, transaction, """
            INSERT INTO crm_proceso_cartera (id_ejecucion, posicion, cliente_unico, nombre_cliente, producto,
                saldo_total, estatus, dia_pago, zona_geografica, telefonos)
            SELECT @id, posicion, cliente_unico, nombre_cliente, producto, saldo_total, estatus, dia_pago,
                   zona_geografica, telefonos
            FROM crm_proceso_cartera WHERE id_ejecucion=@previousId;
            """, cancellationToken, ("id", id), ("previousId", previousId));
        await ExecuteAsync(connection, transaction, $"""
            INSERT INTO crm_proceso_pagos (id_ejecucion, id_pago_origen, cliente_unico, fecha_recepcion,
                recuperacion_por_gestion, semana, producto, concepto_calculo, plan_de_pago, zona_geografica,
                agente, agente_id, nombre_cliente, dia_semana, id_promesa_asignada, id_promesa_base, tipo_asignacion)
            SELECT @id, id_pago_origen, cliente_unico, fecha_recepcion, recuperacion_por_gestion, semana, producto,
                   concepto_calculo, plan_de_pago, zona_geografica, agente, agente_id, nombre_cliente, dia_semana,
                   id_promesa_asignada, id_promesa_base, tipo_asignacion
            FROM crm_proceso_pagos
            WHERE id_ejecucion=@previousId{paymentFilter};
            """, cancellationToken, ("id", id), ("previousId", previousId), ("clients", clientIds));
        await ExecuteAsync(connection, transaction, $"""
            INSERT INTO crm_proceso_promesas (id_ejecucion, id_promesa_base, id_promesa, id_promesa_ascendra,
                cliente_unico, nombre_cliente, numero_cliente, agente, agente_id, fecha_promesa, monto_inicial,
                monto_semanal, tipo_promesa, numero_semanas, fecha_creacion, estatus)
            SELECT @id, id_promesa_base, id_promesa, id_promesa_ascendra, cliente_unico, nombre_cliente,
                   numero_cliente, agente, agente_id, fecha_promesa, monto_inicial, monto_semanal, tipo_promesa,
                   numero_semanas, fecha_creacion, estatus
            FROM crm_proceso_promesas
            WHERE id_ejecucion=@previousId{paymentFilter};
            """, cancellationToken, ("id", id), ("previousId", previousId), ("clients", clientIds));
    }

    private static async Task<int> NextContactPositionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT COALESCE(max(posicion) + 1, 0) FROM crm_proceso_contactos WHERE id_ejecucion=@id;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static async Task PublishContactHistoryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid id, string[] clientIds, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, transaction, """
            INSERT INTO crm_contactos_operativos (
                clave_contacto, cliente_unico, telefono, nombre_referencia, parentesco, origen,
                primera_ejecucion, ultima_ejecucion, primera_visto_en, ultimo_visto_en)
            SELECT concat_ws(E'\\x1f', cliente_unico, telefono, nombre_referencia, parentesco, origen),
                   cliente_unico, telefono, nombre_referencia, parentesco, origen, @id, @id, now(), now()
            FROM crm_proceso_contactos
            WHERE id_ejecucion=@id
              AND upper(btrim(coalesce(cliente_unico, ''))) = ANY(@clients)
              AND nullif(btrim(cliente_unico), '') IS NOT NULL
              AND nullif(btrim(telefono), '') IS NOT NULL
            ON CONFLICT (clave_contacto) DO UPDATE SET ultima_ejecucion=excluded.ultima_ejecucion,
                ultimo_visto_en=excluded.ultimo_visto_en;
            """, cancellationToken, ("id", id), ("clients", clientIds));
    }

    private static async Task<OperationalProcessingCounts> CountsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM crm_proceso_cartera WHERE id_ejecucion=@id),
                   (SELECT count(*) FROM crm_proceso_contactos WHERE id_ejecucion=@id),
                   (SELECT count(*) FROM crm_proceso_pagos WHERE id_ejecucion=@id),
                   (SELECT count(*) FROM crm_proceso_promesas WHERE id_ejecucion=@id);
            """, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new(checked((int)reader.GetInt64(0)), checked((int)reader.GetInt64(1)),
            checked((int)reader.GetInt64(2)), checked((int)reader.GetInt64(3)));
    }

    /// <summary>
    /// La cartera diaria determina actividad, pero no destruye la libreta:
    /// teléfonos y referencias que desaparecen de la cartera siguen siendo
    /// buscables como Inactivos. Las filas del corte conservan además el
    /// historial de producto, saldo y zona por ejecución.
    /// </summary>
    private static async Task PublishClientAndContactHistoryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid id, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, transaction, """
            -- La ausencia en la cartera diaria desactiva, pero nunca borra ni
            -- desplaza el último perfil conocido de ese cliente.
            UPDATE crm_clientes_operativos cliente
            SET activo=false, actualizado_en=now()
            WHERE cliente.activo IS TRUE
              AND NOT EXISTS (
                  SELECT 1 FROM crm_proceso_cartera cartera
                  WHERE cartera.id_ejecucion=@id
                    AND upper(btrim(coalesce(cartera.cliente_unico, ''))) = upper(btrim(coalesce(cliente.cliente_unico, '')))
              );

            INSERT INTO crm_clientes_operativos (cliente_unico, activo, id_ejecucion_actual, primera_visto_en, actualizado_en)
            SELECT DISTINCT cliente_unico, false, @id, now(), now()
            FROM crm_proceso_contactos WHERE id_ejecucion=@id AND nullif(btrim(cliente_unico), '') IS NOT NULL
            ON CONFLICT (cliente_unico) DO UPDATE SET actualizado_en=excluded.actualizado_en;

            INSERT INTO crm_clientes_operativos (
                cliente_unico, activo, id_ejecucion_actual, nombre_cliente_ultimo, producto_ultimo,
                saldo_total_ultimo, zona_geografica_ultima, primera_visto_en, actualizado_en)
            SELECT DISTINCT ON (cliente_unico)
                cliente_unico, true, @id, nombre_cliente, producto, saldo_total, zona_geografica, now(), now()
            FROM crm_proceso_cartera
            WHERE id_ejecucion=@id AND nullif(btrim(cliente_unico), '') IS NOT NULL
            ORDER BY cliente_unico, posicion
            ON CONFLICT (cliente_unico) DO UPDATE SET
                activo=true,
                id_ejecucion_actual=excluded.id_ejecucion_actual,
                nombre_cliente_ultimo=COALESCE(NULLIF(btrim(excluded.nombre_cliente_ultimo), ''), crm_clientes_operativos.nombre_cliente_ultimo),
                producto_ultimo=COALESCE(NULLIF(btrim(excluded.producto_ultimo), ''), crm_clientes_operativos.producto_ultimo),
                saldo_total_ultimo=COALESCE(excluded.saldo_total_ultimo, crm_clientes_operativos.saldo_total_ultimo),
                zona_geografica_ultima=COALESCE(NULLIF(btrim(excluded.zona_geografica_ultima), ''), crm_clientes_operativos.zona_geografica_ultima),
                actualizado_en=excluded.actualizado_en;

            INSERT INTO crm_contactos_operativos (
                clave_contacto, cliente_unico, telefono, nombre_referencia, parentesco, origen,
                primera_ejecucion, ultima_ejecucion, primera_visto_en, ultimo_visto_en)
            SELECT concat_ws(E'\\x1f', cliente_unico, telefono, nombre_referencia, parentesco, origen),
                   cliente_unico, telefono, nombre_referencia, parentesco, origen, @id, @id, now(), now()
            FROM crm_proceso_contactos
            WHERE id_ejecucion=@id AND nullif(btrim(cliente_unico), '') IS NOT NULL AND nullif(btrim(telefono), '') IS NOT NULL
            ON CONFLICT (clave_contacto) DO UPDATE SET ultima_ejecucion=excluded.ultima_ejecucion,
                ultimo_visto_en=excluded.ultimo_visto_en;
            """, cancellationToken, ("id", id));
    }

    private static async Task AuditAndApplyStatusesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id,
        IReadOnlyCollection<string>? clientIds = null, CancellationToken cancellationToken = default)
    {
        var resultFilter = clientIds is null ? string.Empty
            : " AND upper(btrim(coalesce(result.cliente_unico, ''))) = ANY(@clients)";
        await using var command = new NpgsqlCommand($"""
            INSERT INTO promesas_historial (id_promesa, accion, registrado_en, registrado_por, datos_anteriores, datos_nuevos)
            SELECT promise.id_promesa, 'Conciliación automática', now(), 'Proceso automático', to_jsonb(promise),
                jsonb_set(to_jsonb(promise), ARRAY['estatus'], to_jsonb(result.estatus), true)
                    || jsonb_build_object('id_ejecucion_conciliacion', @id::text)
            FROM promesas promise
            JOIN crm_proceso_promesas result ON result.id_promesa_base=promise.id_promesa AND result.id_ejecucion=@id
            WHERE promise.estatus IS DISTINCT FROM result.estatus
              AND NOT EXISTS (
                  SELECT 1 FROM crm_pago_promesa_validaciones validacion
                  WHERE validacion.id_promesa=promise.id_promesa
                    AND validacion.estatus IN ('Aprobado', 'Movido a Orgánico')){resultFilter};
            UPDATE promesas promise SET estatus=result.estatus
            FROM crm_proceso_promesas result
            WHERE result.id_ejecucion=@id AND result.id_promesa_base=promise.id_promesa
              AND promise.estatus IS DISTINCT FROM result.estatus
              AND NOT EXISTS (
                  SELECT 1 FROM crm_pago_promesa_validaciones validacion
                  WHERE validacion.id_promesa=promise.id_promesa
                    AND validacion.estatus IN ('Aprobado', 'Movido a Orgánico')){resultFilter};
            """, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        if (clientIds is not null)
            command.Parameters.AddWithValue("clients", NpgsqlDbType.Array | NpgsqlDbType.Text, clientIds.ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Reaplica decisiones administrativas después de cada corte derivado. La
    /// fuente y las reglas siguen siendo reproducibles, pero una decisión de
    /// Gerencia no se pierde cuando llega una nueva carga o un recálculo.
    /// </summary>
    private static async Task ApplyPaymentPromiseValidationOverridesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid id, IReadOnlyCollection<string>? clientIds = null,
        CancellationToken cancellationToken = default)
    {
        var filter = clientIds is null ? string.Empty
            : " AND upper(btrim(coalesce(pago.cliente_unico, ''))) = ANY(@clients)";
        var promiseFilter = clientIds is null ? string.Empty
            : " AND upper(btrim(coalesce(promise.cliente_unico, ''))) = ANY(@clients)";
        await using var command = new NpgsqlCommand($"""
            UPDATE crm_proceso_pagos pago
            SET agente='Orgánico', agente_id=NULL, tipo_asignacion='Orgánico'
            FROM crm_pago_promesa_validaciones validacion
            WHERE pago.id_ejecucion=@id
              AND validacion.id_pago_origen=pago.id_pago_origen
              AND validacion.estatus='Movido a Orgánico'{filter};
            UPDATE promesas promise
            SET estatus='No validada'
            WHERE EXISTS (
                SELECT 1 FROM crm_pago_promesa_validaciones validacion
                WHERE validacion.id_promesa=promise.id_promesa
                  AND validacion.estatus IN ('Aprobado', 'Movido a Orgánico')){promiseFilter};
            """, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        if (clientIds is not null)
            command.Parameters.AddWithValue("clients", NpgsqlDbType.Array | NpgsqlDbType.Text, clientIds.ToArray());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Estas tablas contienen resultados derivados y reproducibles. Se
    /// conservan el corte vigente y su predecesor para recuperación inmediata;
    /// los lotes de origen, la bitácora de promesas y los históricos de
    /// clientes/contactos permanecen en sus propias tablas acumulativas.
    /// </summary>
    private static async Task TrimRetainedSnapshotsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid currentRunId, CancellationToken cancellationToken)
    {
        const string retained = """
            WITH conservadas AS (
                SELECT id_ejecucion
                FROM crm_proceso_ejecuciones
                ORDER BY CASE WHEN id_ejecucion=@id THEN 0 ELSE 1 END,
                         terminado_en DESC, id_ejecucion DESC
                LIMIT 2
            )
            DELETE FROM {0} fila
            WHERE NOT EXISTS (
                SELECT 1 FROM conservadas conservar
                WHERE conservar.id_ejecucion=fila.id_ejecucion);
            """;
        foreach (var table in new[]
                 {
                     "crm_proceso_contactos", "crm_proceso_cartera",
                     "crm_proceso_pagos", "crm_proceso_promesas",
                 })
        {
            await ExecuteAsync(connection, transaction, string.Format(retained, table), cancellationToken,
                ("id", currentRunId));
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task WriteNullableAsync<T>(NpgsqlBinaryImporter copy, T? value, NpgsqlDbType type,
        CancellationToken cancellationToken) where T : struct
    {
        if (value is null) await copy.WriteNullAsync(cancellationToken);
        else await copy.WriteAsync(value.Value, type, cancellationToken);
    }
    private static async Task WriteNullableAsync(NpgsqlBinaryImporter copy, string? value, NpgsqlDbType type,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(value)) await copy.WriteNullAsync(cancellationToken);
        else await copy.WriteAsync(value, type, cancellationToken);
    }

    private static string? Text(JsonElement row, params string[] names)
    {
        foreach (var name in names)
        {
            if (!row.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
        }
        return null;
    }
    private static decimal? Decimal(JsonElement row, params string[] names) => decimal.TryParse(Text(row, names), NumberStyles.Number,
        CultureInfo.InvariantCulture, out var value) ? value : null;
    private static int? Integer(JsonElement row, params string[] names) => int.TryParse(Text(row, names), NumberStyles.Integer,
        CultureInfo.InvariantCulture, out var value) ? value : null;
    private static DateOnly? Date(JsonElement row, params string[] names) => DateOnly.TryParse(Text(row, names), CultureInfo.InvariantCulture,
        DateTimeStyles.AllowWhiteSpaces, out var value) ? value : null;
    private static DateTime? Timestamp(JsonElement row, params string[] names) => DateTime.TryParse(Text(row, names), CultureInfo.InvariantCulture,
        DateTimeStyles.AllowWhiteSpaces, out var value) ? value : null;
    private static string? NullableText(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    private static int? NullableInt(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetInt32(index);
    private static decimal? NullableDecimal(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetDecimal(index);
    private static DateOnly? NullableDate(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetFieldValue<DateOnly>(index);
    private static DateTime? NullableDateTime(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetDateTime(index);
    // Npgsql devuelve timestamptz como DateTime UTC en las versiones actuales,
    // aunque instalaciones heredadas pueden entregar DateTimeOffset. El corte
    // debe poder leer ambos sin depender de esa diferencia del proveedor.
    private static DateTimeOffset Timestamp(object value) => value switch
    {
        DateTimeOffset offset => offset,
        DateTime dateTime => new DateTimeOffset(dateTime.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(dateTime, DateTimeKind.Utc) : dateTime),
        _ => throw new InvalidOperationException($"Timestamp PostgreSQL inesperado: {value.GetType().Name}.")
    };
    private static string[] NormalizedClients(IEnumerable<string> clientIds) => clientIds
        .Where(clientId => clientId is not null)
        .Select(clientId => clientId.Trim().ToUpperInvariant())
        .Distinct(StringComparer.Ordinal)
        .ToArray();
    private sealed record RawRow(long Id, JsonElement Data);
}
