using Ascendra.Agents.Domain;

namespace Ascendra.Agents.Application;

/// <summary>Fuentes necesarias para sustituir el corte Excel completo.</summary>
public sealed record OperationalProcessingInput(
    string SourceFingerprint,
    IReadOnlyList<OperationalPayment> Payments,
    IReadOnlyList<OperationalPromise> Promises,
    IReadOnlyList<OperationalPortfolio> Portfolio,
    IReadOnlyList<OperationalReference> References,
    IReadOnlyList<OperationalContactSeed> ContactSeeds,
    IReadOnlyList<OperationalGeography> Geography,
    IReadOnlyList<OperationalAgent> Agents,
    IReadOnlyList<OperationalClientHistory>? ClientHistory = null);

public sealed record OperationalProcessingRun(
    Guid Id, string SourceFingerprint, DateTimeOffset CompletedAt,
    OperationalProcessingResult Result);

public sealed record OperationalProcessingCurrent(
    Guid Id, string SourceFingerprint, DateTimeOffset CompletedAt);

public interface IOperationalProcessingRepository
{
    /// <summary>Huella ligera de lotes vigentes y promesas, sin leer sus filas.</summary>
    Task<string> ReadSourceFingerprintAsync(CancellationToken cancellationToken = default);
    Task<OperationalProcessingInput> ReadInputAsync(CancellationToken cancellationToken = default);
    /// <summary>Metadatos del corte actual sin reconstruir sus colecciones.</summary>
    Task<OperationalProcessingCurrent?> ReadCurrentMetadataAsync(CancellationToken cancellationToken = default);
    Task<OperationalProcessingRun?> ReadCurrentAsync(CancellationToken cancellationToken = default);
    Task<OperationalProcessingRun> SaveAsync(string sourceFingerprint, OperationalProcessingResult result,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Caso de uso único: toma las versiones vigentes en PostgreSQL, ejecuta las
/// reglas y publica contactos, pagos atribuidos y estatus en una transacción.
/// </summary>
public sealed class OperationalProcessingService(IOperationalProcessingRepository repository)
{
    // El worker y una carga manual comparten este caso de uso. Sin esta puerta
    // ambos podían materializar el corte completo a la vez y duplicar el pico
    // de memoria de una instancia pequeña.
    private readonly SemaphoreSlim _processingGate = new(1, 1);

    public Task<OperationalProcessingRun?> GetCurrentAsync(CancellationToken cancellationToken = default) =>
        repository.ReadCurrentAsync(cancellationToken);

    public async Task<OperationalProcessingRun> ProcessAsync(DateOnly cutoff, CancellationToken cancellationToken = default)
    {
        await _processingGate.WaitAsync(cancellationToken);
        try
        {
            // El corte cambia Vigente/Incumplida aun cuando no llegue un archivo.
            // Incorporar la fecha operativa evita que una promesa venza sólo al
            // siguiente pago o carga de cartera.
            var current = await repository.ReadCurrentMetadataAsync(cancellationToken);
            var fingerprint = $"{await repository.ReadSourceFingerprintAsync(cancellationToken)}:{OperationalProcessingRules.Version}:{cutoff:yyyyMMdd}";
            if (current is not null && current.SourceFingerprint == fingerprint)
                return await repository.ReadCurrentAsync(cancellationToken)
                    ?? throw new InvalidOperationException("El corte actual ya no está disponible.");

            var input = await repository.ReadInputAsync(cancellationToken);
            // La carga de fuentes es atómica, pero si un lote se publicó justo al
            // leerlo, su propia huella conserva el corte coherente y el siguiente
            // ciclo publicará el lote recién llegado.
            fingerprint = $"{input.SourceFingerprint}:{OperationalProcessingRules.Version}:{cutoff:yyyyMMdd}";
            var result = OperationalProcessingRules.Process(input.Payments, input.Promises, input.Portfolio,
                input.References, input.ContactSeeds, input.Geography, input.Agents, cutoff, input.ClientHistory);
            return await repository.SaveAsync(fingerprint, result, cancellationToken);
        }
        finally { _processingGate.Release(); }
    }
}
