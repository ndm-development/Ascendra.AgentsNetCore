using Ascendra.Agents.Application;
using Ascendra.Agents.Domain;
using Ascendra.Agents.Infrastructure;

namespace Ascendra.Agents.Web.Services;

/// <summary>Vista previa efímera para la carga y goteo de asignaciones.</summary>
public sealed class AssignmentUploadService(
    AssignmentWorkbookReader reader,
    AssignmentService assignments)
{
    private const long MaximumFileBytes = 50L * 1024 * 1024;

    public async Task<AssignmentUploadPreview> PrepareAsync(AssignmentLoadKind kind, string fileName, Stream content,
        CancellationToken cancellationToken = default)
    {
        if (kind is not (AssignmentLoadKind.PortfolioReplacement or AssignmentLoadKind.Drip))
            throw new InvalidDataException("Selecciona una carga de cartera o de goteo.");
        if (Path.GetExtension(fileName) is not ".xlsx" and not ".xls")
            throw new InvalidDataException("Selecciona un archivo Excel (.xlsx o .xls).");
        if (content.CanSeek && content.Length > MaximumFileBytes)
            throw new InvalidDataException("El archivo supera el límite de 50 MB.");
        var workbook = await reader.ReadAsync(content, fileName, cancellationToken);
        return new AssignmentUploadPreview(kind, workbook);
    }

    public Task<AssignmentOperationResult> PublishAsync(AssignmentUploadPreview preview, string actorId,
        CancellationToken cancellationToken = default) =>
        assignments.PublishAsync(new AssignmentUploadRequest(preview.Kind, preview.Workbook.FileName,
            preview.Workbook.Fingerprint, preview.Workbook.Rows), actorId, cancellationToken);

    public Task<AssignmentOperationResult> RecalculateAsync(string actorId, CancellationToken cancellationToken = default) =>
        assignments.RecalculateAsync(actorId, cancellationToken);

    public Task<AssignmentOperationResult> MixAsync(string actorId, CancellationToken cancellationToken = default) =>
        assignments.MixAsync(actorId, cancellationToken);
}

public sealed record AssignmentUploadPreview(AssignmentLoadKind Kind, AssignmentWorkbook Workbook);
