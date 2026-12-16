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

        var total = Stopwatch.StartNew();
        var results = new List<DataImportResult>();
        foreach (var batch in preview.Batches)
        {
            var import = Stopwatch.StartNew();
            results.Add(await ImportWithRetryAsync(batch with { UploadedBy = actor }, cancellationToken));
            logger.LogInformation("Carga {Kind} {SourceKey}: {Rows} filas importadas en {ElapsedMs} ms.",
                preview.Kind, batch.SourceKey, batch.Rows.Count, import.ElapsedMilliseconds);
        }

        // La importación ya quedó confirmada en PostgreSQL. El recálculo puede
        // tocar cientos de miles de filas y no debe mantener abierta la
        // petición de Blazor ni bloquear la siguiente carga mientras termina.
        _ = RecalculateInBackgroundAsync(preview, actor, results);
        var current = await ReadCurrentForReceiptAsync();
        var counts = current?.Counts ?? new OperationalProcessingCounts(0, 0, 0, 0);
        logger.LogInformation("Carga {Kind}: lotes publicados; recálculo enviado a segundo plano.", preview.Kind);
        return new OperationalUploadResult(preview.Kind, preview.FileName, results, current?.Id ?? Guid.Empty,
            counts.Portfolio, counts.Contacts, counts.Payments, counts.Promises, true);
    }

    private async Task RecalculateInBackgroundAsync(OperationalUploadPreview preview, string actor,
        IReadOnlyList<DataImportResult> results)
    {
        using var lifetimeCancellation = CancellationTokenSource.CreateLinkedTokenSource(applicationLifetime.ApplicationStopping);
        var cancellationToken = lifetimeCancellation.Token;
        var processingStopwatch = Stopwatch.StartNew();
        var canProcessPaymentsIncrementally = preview.Kind == OperationalUploadKind.Payments;
        var canProcessReferencesIncrementally = preview.Kind == OperationalUploadKind.References;
        var mode = canProcessPaymentsIncrementally ? "recálculo dirigido de pagos"
            : canProcessReferencesIncrementally ? "recálculo dirigido de referencias"
            : "recálculo completo";
        logger.LogInformation("Carga {Kind}: inicia {Mode} en segundo plano después de importar {Rows} filas.",
            preview.Kind, mode, preview.Batches.Sum(batch => batch.Rows.Count));
        try
        {
            var run = canProcessPaymentsIncrementally
                ? await ProcessPaymentsWithRetryAsync(ClientIds(preview.Batches, results), cancellationToken)
                : canProcessReferencesIncrementally
                    ? await ProcessWithRetryAsync(
                        () => processing.ProcessReferencesIncrementallyAsync(OperationalClock.Date(DateTimeOffset.UtcNow),
                            ClientIds(preview.Batches, results), cancellationToken),
                        "referencias", cancellationToken)
                    : await ProcessWithRetryAsync(
                        () => processing.ProcessAsync(OperationalClock.Date(DateTimeOffset.UtcNow), cancellationToken),
                        "cartera", cancellationToken);
            logger.LogInformation("Carga {Kind}: {Mode} terminado en {ProcessingMs} ms.",
                preview.Kind, mode, processingStopwatch.ElapsedMilliseconds);
            if (preview.Kind == OperationalUploadKind.Portfolio)
            {
                var removedFromAssignment = await assignments.ReconcileWithActivePortfolioAsync(actor, cancellationToken);
                if (removedFromAssignment > 0)
                    logger.LogInformation("La cartera diaria retiró {Accounts} cuenta(s) inactivas de asignación manual.", removedFromAssignment);
            }
            logger.LogInformation("Carga {Kind}: {Mode} {ProcessingMs} ms; cartera {Portfolio}, contactos {Contacts}, pagos {Payments}, promesas {Promises}.",
                preview.Kind, mode, processingStopwatch.ElapsedMilliseconds,
                run.Counts.Portfolio, run.Counts.Contacts, run.Counts.Payments, run.Counts.Promises);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Carga {Kind}: el {Mode} se canceló porque el servicio está deteniéndose; la carga queda publicada y se reintentará al volver a iniciar.", preview.Kind, mode);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Carga {Kind}: falló el {Mode} en segundo plano; la carga queda publicada.", preview.Kind, mode);
        }
    }

    private async Task<OperationalProcessingRun?> ReadCurrentForReceiptAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { return await processing.GetCurrentAsync(timeout.Token); }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or OperationCanceledException)
        {
            logger.LogWarning(exception, "No se pudo leer el corte anterior para mostrar el comprobante de la carga.");
            return null;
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
                    "No se pudo publicar la carga {Dataset}/{SourceKey}. SQLSTATE {SqlState}; detalle: {Detail}; restricción: {Constraint}.",
                    batch.Dataset, batch.SourceKey, exception.SqlState, exception.Detail, exception.ConstraintName);
                throw;
            }
        }
    }

    private static void Validate(OperationalUploadKind kind, IReadOnlyList<DataImportBatch> batches)
    {
        if (batches.Count == 0 || batches.Any(batch => batch.Rows.Count == 0))
            throw new InvalidDataException("El archivo no contiene filas de datos para publicar.");
        if (kind != OperationalUploadKind.Payments) return;
        if (batches.Count != 1)
            throw new InvalidDataException("Un archivo de pagos debe contener una sola semana y un solo año.");
        var batch = batches[0];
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

    private static IReadOnlyList<string> ClientIds(IReadOnlyList<DataImportBatch> batches,
        IReadOnlyList<DataImportResult> results)
    {
        var clients = new HashSet<string>(StringComparer.Ordinal);
        foreach (var result in results)
        foreach (var clientId in result.AffectedClientIds ?? [])
            if (!string.IsNullOrWhiteSpace(clientId)) clients.Add(clientId.Trim().ToUpperInvariant());
        foreach (var batch in batches)
        {
            var column = batch.Columns.ToList().FindIndex(value => value.Name == "cliente_unico");
            if (column < 0) throw new InvalidDataException("Cada pago debe incluir CLIENTE_UNICO.");
            foreach (var row in batch.Rows)
                clients.Add((row.Values[column]?.ToString() ?? string.Empty).Trim().ToUpperInvariant());
        }
        return clients.ToArray();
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

public sealed record OperationalUploadResult(OperationalUploadKind Kind, string FileName,
    IReadOnlyList<DataImportResult> Results, Guid ProcessingRunId, int PortfolioRows, int ContactRows,
    int PaymentRows, int PromiseRows, bool ProcessingPending = false);
