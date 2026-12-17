using System.Diagnostics;
using System.Text.RegularExpressions;
using Ascendra.Agents.Web.Infrastructure;
using Npgsql;

namespace Ascendra.Agents.Web.Services;

/// <summary>
/// Puente de la pantalla de cargas al importador transaccional. El navegador
/// nunca recibe la conexión de PostgreSQL ni escribe tablas directamente.
/// </summary>
public sealed class OperationalUploadService(
    OperationalWorkbookReader reader,
    OperationalImportService imports,
    OperationalProcessingService processing,
    AssignmentService assignments,
    IHostApplicationLifetime applicationLifetime,
    ILogger<OperationalUploadService> logger)
{
    private const long MaximumFileBytes = 50L * 1024 * 1024;
    private static readonly Regex PaymentFileName = new(@"^Semana[ _-]*(\d{1,2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public async Task<OperationalUploadPreview> PrepareAsync(OperationalUploadKind kind, string fileName,
        Stream content, CancellationToken cancellationToken = default)
    {
        var source = SourceFor(kind);
        var extension = Path.GetExtension(fileName);
        if (extension is not ".xlsx" and not ".xls")
            throw new InvalidDataException("Selecciona un archivo Excel (.xlsx o .xls).");
        if (content.CanSeek && content.Length > MaximumFileBytes)
            throw new InvalidDataException("El archivo supera el límite de 50 MB.");
        if (kind == OperationalUploadKind.Payments
            && !PaymentFileName.IsMatch(Path.GetFileNameWithoutExtension(fileName)))
            throw new InvalidDataException("Para pagos, el archivo debe llamarse SemanaNN.xlsx; por ejemplo, Semana48.xlsx.");

        var batches = await reader.ReadAsync(source.Dataset, content, fileName, source.SheetName, source.SourceKey, cancellationToken);
        Validate(kind, batches);
        return new OperationalUploadPreview(kind, Path.GetFileName(fileName), batches,
            batches.Select(batch => new OperationalUploadBatchSummary(
                batch.SourceKey, batch.Rows.Count, batch.Rows.Count(row => row.Issues is not null), Recovery(batch))).ToArray());
    }

    public async Task<OperationalUploadResult> PublishAsync(OperationalUploadPreview preview, string uploaderId,
        CancellationToken cancellationToken = default)
    {
        var actor = IdentityNormalization.AgentId(uploaderId);
        if (string.IsNullOrWhiteSpace(actor)) throw new InvalidOperationException("No se identificó a la persona que publica la carga.");

        Validate(preview.Kind, preview.Batches);
        var batch = preview.Batches[0];
        var import = Stopwatch.StartNew();
        var result = await ImportWithRetryAsync(batch with { UploadedBy = actor }, cancellationToken);
        if (!result.Current)
            throw new InvalidOperationException("Este archivo corresponde a una versión anterior ya sustituida. Se conservó la versión más reciente.");

        logger.LogInformation("Carga {Kind} {SourceKey}: {Rows} filas verificadas en {ElapsedMs} ms. Lote nuevo: {Imported}.",
            preview.Kind, batch.SourceKey, result.Rows, import.ElapsedMilliseconds, result.Imported);

        // El trabajo conserva sólo los identificadores. La pantalla recibe la
        // confirmación del lote y puede observar por separado el fin del corte.
        var completion = RecalculateInBackgroundAsync(preview.Kind, actor, result.AffectedClientIds ?? [],
            result.Rows, result.Imported);
        return new(preview.FileName, result.Rows, result.Imported, completion);
    }

    private async Task<OperationalUploadOutcome> RecalculateInBackgroundAsync(OperationalUploadKind kind, string actor,
        IReadOnlyList<string> clientIds, int rows, bool imported)
    {
        var cancellationToken = applicationLifetime.ApplicationStopping;
        var processingStopwatch = Stopwatch.StartNew();
        var canProcessPaymentsIncrementally = kind == OperationalUploadKind.Payments;
        var canProcessReferencesIncrementally = kind == OperationalUploadKind.References;
        var mode = canProcessPaymentsIncrementally ? "recálculo dirigido de pagos"
            : canProcessReferencesIncrementally ? "recálculo dirigido de referencias"
            : "recálculo completo";
        try
        {
            if (!imported && await processing.IsCurrentAsync(OperationalClock.Date(DateTimeOffset.UtcNow), cancellationToken))
                return new(null, null);
            logger.LogInformation("Carga {Kind}: inicia {Mode} para {Rows} filas.", kind, mode, rows);
            var run = canProcessPaymentsIncrementally
                ? await ProcessPaymentsWithRetryAsync(clientIds, cancellationToken)
                : canProcessReferencesIncrementally
                    ? await ProcessWithRetryAsync(
                        () => processing.ProcessReferencesIncrementallyAsync(OperationalClock.Date(DateTimeOffset.UtcNow),
                            clientIds, cancellationToken),
                        "referencias", cancellationToken)
                    : await ProcessWithRetryAsync(
                        () => processing.ProcessAsync(OperationalClock.Date(DateTimeOffset.UtcNow), cancellationToken),
                        "cartera", cancellationToken);
            logger.LogInformation("Carga {Kind}: {Mode} terminado en {ProcessingMs} ms. Corte {RunId}, {Payments} pagos, {Portfolio} clientes.",
                kind, mode, processingStopwatch.ElapsedMilliseconds, run.Id, run.Counts.Payments, run.Counts.Portfolio);
            if (kind == OperationalUploadKind.Portfolio)
            {
                try
                {
                    var removed = await assignments.ReconcileWithActivePortfolioAsync(actor, cancellationToken);
                    logger.LogInformation("Cartera: {Accounts} cuenta(s) inactivas retiradas de asignación manual.", removed);
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Cartera actualizada, falló la conciliación de asignaciones.");
                    return new(run.Counts, "La cartera se actualizó, pero falló la conciliación de asignaciones.");
                }
            }
            return new(run.Counts, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Carga {Kind}: recálculo interrumpido al detener el servicio.", kind);
            return new(null, "El archivo se guardó. Se interrumpió el recálculo al reiniciar el servicio.");
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Carga {Kind}: falló el {Mode} después de guardar el lote.", kind, mode);
            return new(null, "El archivo se guardó, pero falló el recálculo. Selecciona «Todo» y pulsa «Recalcular corte».");
        }
    }

    private async Task<DataImportResult> ImportWithRetryAsync(DataImportBatch batch,
        CancellationToken cancellationToken)
    {
        const int attempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await imports.ImportAsync(batch, cancellationToken);
            }
            catch (PostgresException exception) when (exception.SqlState == "55P03" && attempt < attempts)
            {
                var delay = TimeSpan.FromSeconds(attempt * 2);
                logger.LogWarning(exception,
                    "Carga {Dataset}/{SourceKey} esperando un bloqueo transitorio; reintento {Attempt}/{Attempts} en {DelaySeconds} s.",
                    batch.Dataset, batch.SourceKey, attempt, attempts, delay.TotalSeconds);
                await Task.Delay(delay, cancellationToken);
            }
            catch (PostgresException exception)
            {
                logger.LogError(exception,
                    "No se pudo publicar la carga {Dataset}/{SourceKey}. SQLSTATE {SqlState}; restricción: {Constraint}.",
                    batch.Dataset, batch.SourceKey, exception.SqlState, exception.ConstraintName);
                throw;
            }
        }
    }

    private static void Validate(OperationalUploadKind kind, IReadOnlyList<DataImportBatch> batches)
    {
        if (batches.Count == 0 || batches.Any(batch => batch.Rows.Count == 0))
            throw new InvalidDataException("El archivo no contiene filas de datos para publicar.");
        if (batches.Count != 1)
            throw new InvalidDataException("Publica un solo lote por archivo. Los pagos deben corresponder a una sola semana y año.");
        var batch = batches[0];
        if (batch.Dataset != SourceFor(kind).Dataset || !batch.Columns.Any(column => column.Name == "cliente_unico"))
            throw new InvalidDataException("Verifica el tipo de archivo y la columna CLIENTE_UNICO antes de publicar.");
        if (kind != OperationalUploadKind.Payments) return;
        if (!batch.Columns.Any(column => column.Name == "recuperacion_por_gestion"))
            throw new InvalidDataException("Falta la columna de recuperación por gestión.");
        var week = batch.Columns.ToList().FindIndex(column => column.Name == "semana");
        var fileWeek = batch.Columns.ToList().FindIndex(column => column.Name == "semana_archivo");
        if (week < 0 || fileWeek < 0 || batch.Rows.Any(row => row.Values[fileWeek] is not int expected
            || expected is < 1 or > 53 || !Equals(row.Values[week], expected)))
            throw new InvalidDataException("La semana de los pagos debe coincidir con la del nombre del archivo.");
        var year = batch.Columns.ToList().FindIndex(column => column.Name == "anio");
        if (year < 0 || batch.Rows.Any(row => row.Values[year] is null))
            throw new InvalidDataException("Cada pago debe incluir un Año válido para separar correctamente el histórico semanal.");
        if (batch.SourceKey.Contains("sin-anio", StringComparison.Ordinal))
            throw new InvalidDataException("No se pudo identificar el año de los pagos.");
    }

    private static decimal? Recovery(DataImportBatch batch)
    {
        var index = batch.Columns.ToList().FindIndex(column => column.Name == "recuperacion_por_gestion");
        return index < 0 ? null : batch.Rows.Sum(row => row.Values[index] as decimal? ?? 0m);
    }

    private async Task<OperationalProcessingRun> ProcessPaymentsWithRetryAsync(IReadOnlyList<string> clientIds,
        CancellationToken cancellationToken)
        => await ProcessWithRetryAsync(
            () => processing.ProcessPaymentsIncrementallyAsync(OperationalClock.Date(DateTimeOffset.UtcNow),
                clientIds, cancellationToken),
            "pagos", cancellationToken);

    private async Task<OperationalProcessingRun> ProcessWithRetryAsync(
        Func<Task<OperationalProcessingRun>> operation, string source, CancellationToken cancellationToken)
    {
        const int attempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await operation();
            }
            catch (PostgresException exception) when (exception.SqlState == "55P03" && attempt < attempts)
            {
                var delay = TimeSpan.FromSeconds(attempt * 2);
                logger.LogWarning(exception,
                    "Carga de {Source} esperando el corte activo; reintento {Attempt}/{Attempts} en {DelaySeconds} s.",
                    source, attempt, attempts, delay.TotalSeconds);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private static UploadSource SourceFor(OperationalUploadKind kind) => kind switch
    {
        OperationalUploadKind.Portfolio => new("cartera", "CARTERA", "cartera"),
        OperationalUploadKind.Payments => new("pagos", "Segmento", null),
        OperationalUploadKind.References => new("referencias", "Dashboard", "referencias"),
        _ => throw new InvalidOperationException("Tipo de carga no reconocido."),
    };

    private sealed record UploadSource(string Dataset, string SheetName, string? SourceKey);
}

public enum OperationalUploadKind { Portfolio, Payments, References }

public sealed record OperationalUploadPreview(OperationalUploadKind Kind, string FileName,
    IReadOnlyList<DataImportBatch> Batches, IReadOnlyList<OperationalUploadBatchSummary> BatchesSummary);

public sealed record OperationalUploadBatchSummary(string SourceKey, int Rows, int IssueRows, decimal? Recovery);

public sealed record OperationalUploadResult(string FileName, int Rows, bool Imported,
    Task<OperationalUploadOutcome> Completion);

public sealed record OperationalUploadOutcome(OperationalProcessingCounts? Counts, string? Error);
