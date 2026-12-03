using System.Diagnostics;
using System.Text.RegularExpressions;
using Ascendra.Agents.Web.Infrastructure;

namespace Ascendra.Agents.Web.Services;

/// <summary>
/// Puente de la pantalla de cargas al importador transaccional. El navegador
/// nunca recibe la conexión de PostgreSQL ni escribe tablas directamente.
/// </summary>
public sealed class OperationalUploadService(
    OperationalWorkbookReader reader,
    OperationalImportService imports,
    OperationalProcessingService processing,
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
            results.Add(await imports.ImportAsync(batch with { UploadedBy = actor }, cancellationToken));
            logger.LogInformation("Carga {Kind} {SourceKey}: {Rows} filas importadas en {ElapsedMs} ms.",
                preview.Kind, batch.SourceKey, batch.Rows.Count, import.ElapsedMilliseconds);
        }

        var processingStopwatch = Stopwatch.StartNew();
        var canProcessPaymentsIncrementally = preview.Kind == OperationalUploadKind.Payments
            && results.All(result => !result.ReplacedCurrentSource);
        var run = canProcessPaymentsIncrementally
            ? await processing.ProcessPaymentsIncrementallyAsync(OperationalClock.Date(DateTimeOffset.UtcNow),
                PaymentClientIds(preview.Batches), cancellationToken)
            : await processing.ProcessAsync(OperationalClock.Date(DateTimeOffset.UtcNow), cancellationToken);
        var counts = run.Counts;
        logger.LogInformation("Carga {Kind}: {Mode} {ProcessingMs} ms, total {TotalMs} ms; cartera {Portfolio}, contactos {Contacts}, pagos {Payments}, promesas {Promises}.",
            preview.Kind, canProcessPaymentsIncrementally ? "recálculo dirigido" : "recalculo completo", processingStopwatch.ElapsedMilliseconds,
            total.ElapsedMilliseconds, counts.Portfolio, counts.Contacts, counts.Payments, counts.Promises);
        return new OperationalUploadResult(preview.Kind, preview.FileName, results, run.Id, counts.Portfolio,
            counts.Contacts, counts.Payments, counts.Promises);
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

    private static IReadOnlyList<string> PaymentClientIds(IReadOnlyList<DataImportBatch> batches)
    {
        var clients = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in batches)
        {
            var column = batch.Columns.ToList().FindIndex(value => value.Name == "cliente_unico");
            if (column < 0) throw new InvalidDataException("Cada pago debe incluir CLIENTE_UNICO.");
            foreach (var row in batch.Rows)
                clients.Add((row.Values[column]?.ToString() ?? string.Empty).Trim().ToUpperInvariant());
        }
        return clients.ToArray();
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
    int PaymentRows, int PromiseRows);
