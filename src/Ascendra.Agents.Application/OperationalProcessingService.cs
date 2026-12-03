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
    IReadOnlyList<OperationalClientHistory>? ClientHistory = null,
    string? NonPaymentFingerprint = null);

public sealed record OperationalProcessingCounts(int Portfolio, int Contacts, int Payments, int Promises);

public sealed record OperationalProcessingRun(
    Guid Id, string SourceFingerprint, DateTimeOffset CompletedAt,
    OperationalProcessingResult Result, OperationalProcessingCounts? StoredCounts = null)
{
    public OperationalProcessingCounts Counts => StoredCounts ?? new(
        Result.Portfolio.Count, Result.Contacts.Count, Result.Payments.Count, Result.Promises.Count);
}

public sealed record OperationalProcessingCurrent(
    Guid Id, string SourceFingerprint, DateTimeOffset CompletedAt, string? NonPaymentFingerprint = null);

/// <summary>
/// La infraestructura detectó que apareció o desapareció un pago fuera del
/// alcance recibido. Es una señal de concurrencia, no un error de negocio:
/// el servicio repite entonces el corte completo antes de publicar.
/// </summary>
public sealed class OperationalProcessingFullRebuildRequiredException(string message) : InvalidOperationException(message);

public interface IOperationalProcessingRepository
{
    /// <summary>Huella ligera de lotes vigentes y promesas, sin leer sus filas.</summary>
    Task<string> ReadSourceFingerprintAsync(CancellationToken cancellationToken = default);
    Task<OperationalProcessingInput> ReadInputAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// Lee sólo las filas históricas de los clientes afectados por una carga
    /// nueva de pagos. La cartera y el padrón se usan sólo para enriquecerlos.
    /// </summary>
    Task<OperationalProcessingInput> ReadPaymentIncrementalInputAsync(IReadOnlyCollection<string> clientIds,
        CancellationToken cancellationToken = default);
    /// <summary>Metadatos del corte actual sin reconstruir sus colecciones.</summary>
    Task<OperationalProcessingCurrent?> ReadCurrentMetadataAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// Aprovecha un corte heredado como base dirigida sólo cuando la auditoría
    /// confirma que sus fuentes ajenas a pagos no cambiaron desde su publicación.
    /// </summary>
    Task<bool> TryEstablishPaymentIncrementalBaselineAsync(OperationalProcessingCurrent current,
        string nonPaymentFingerprint, DateOnly cutoff, CancellationToken cancellationToken = default);
    Task<OperationalProcessingRun?> ReadCurrentAsync(CancellationToken cancellationToken = default);
    Task<OperationalProcessingRun> SaveAsync(string sourceFingerprint, string nonPaymentFingerprint,
        OperationalProcessingResult result,
        CancellationToken cancellationToken = default);
    /// <summary>
    /// Publica un corte nuevo clonando del anterior sólo las filas que no
    /// pertenecen a los clientes recalculados. Conserva el corte completo y
    /// su auditoría sin reconstruirlo en la aplicación.
    /// </summary>
    Task<OperationalProcessingRun> SavePaymentIncrementalAsync(string sourceFingerprint, string nonPaymentFingerprint,
        IReadOnlyCollection<string> clientIds, OperationalProcessingResult result,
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
            return await repository.SaveAsync(fingerprint, NonPaymentFingerprint(input, cutoff), result, cancellationToken);
        }
        finally { _processingGate.Release(); }
    }

    /// <summary>
    /// Una semana de pagos nueva sólo puede cambiar las atribuciones y los
    /// estatus de los clientes que aparecen en ella. Reprocesamos toda la
    /// historia de esos clientes, no una ventana arbitraria de semanas: así
    /// se respetan las ventanas de promesa, tardías y duplicadas/robadas.
    /// Si cambió cualquier otra fuente, la ruta segura sigue siendo completa.
    /// </summary>
    public async Task<OperationalProcessingRun> ProcessPaymentsIncrementallyAsync(DateOnly cutoff,
        IReadOnlyCollection<string> clientIds, CancellationToken cancellationToken = default)
    {
        var scope = clientIds.Where(clientId => clientId is not null)
            .Select(clientId => clientId.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal).ToArray();
        if (scope.Length == 0) return await ProcessAsync(cutoff, cancellationToken);

        await _processingGate.WaitAsync(cancellationToken);
        try
        {
            var current = await repository.ReadCurrentMetadataAsync(cancellationToken);
            var fingerprint = $"{await repository.ReadSourceFingerprintAsync(cancellationToken)}:{OperationalProcessingRules.Version}:{cutoff:yyyyMMdd}";
            if (current is not null && current.SourceFingerprint == fingerprint)
                return await repository.ReadCurrentAsync(cancellationToken)
                    ?? throw new InvalidOperationException("El corte actual ya no está disponible.");

            var input = await repository.ReadPaymentIncrementalInputAsync(scope, cancellationToken);
            fingerprint = $"{input.SourceFingerprint}:{OperationalProcessingRules.Version}:{cutoff:yyyyMMdd}";
            var nonPaymentFingerprint = NonPaymentFingerprint(input, cutoff);
            // Las versiones previas ya tienen un corte completo válido, sólo
            // carecen de la huella separada. Se establece sin reprocesar todos
            // los pagos únicamente si la base confirma que cartera, promesas
            // y padrón no cambiaron desde ese corte. De lo contrario la ruta
            // completa sigue siendo obligatoria.
            if (current?.NonPaymentFingerprint is null)
            {
                if (current is null || !await repository.TryEstablishPaymentIncrementalBaselineAsync(
                        current, nonPaymentFingerprint, cutoff, cancellationToken))
                    return await ProcessFullWithinGateAsync(cutoff, cancellationToken);
            }
            else if (!string.Equals(current.NonPaymentFingerprint, nonPaymentFingerprint, StringComparison.Ordinal))
                return await ProcessFullWithinGateAsync(cutoff, cancellationToken);

            var result = OperationalProcessingRules.Process(input.Payments, input.Promises, input.Portfolio,
                input.References, input.ContactSeeds, input.Geography, input.Agents, cutoff, input.ClientHistory);
            try
            {
                return await repository.SavePaymentIncrementalAsync(fingerprint, nonPaymentFingerprint, scope, result, cancellationToken);
            }
            catch (OperationalProcessingFullRebuildRequiredException)
            {
                return await ProcessFullWithinGateAsync(cutoff, cancellationToken);
            }
        }
        finally { _processingGate.Release(); }
    }

    private async Task<OperationalProcessingRun> ProcessFullWithinGateAsync(DateOnly cutoff,
        CancellationToken cancellationToken)
    {
        var input = await repository.ReadInputAsync(cancellationToken);
        var fingerprint = $"{input.SourceFingerprint}:{OperationalProcessingRules.Version}:{cutoff:yyyyMMdd}";
        var result = OperationalProcessingRules.Process(input.Payments, input.Promises, input.Portfolio,
            input.References, input.ContactSeeds, input.Geography, input.Agents, cutoff, input.ClientHistory);
        return await repository.SaveAsync(fingerprint, NonPaymentFingerprint(input, cutoff), result, cancellationToken);
    }

    private static string NonPaymentFingerprint(OperationalProcessingInput input, DateOnly cutoff) =>
        $"{input.NonPaymentFingerprint ?? input.SourceFingerprint}:{OperationalProcessingRules.Version}:{cutoff:yyyyMMdd}";
}
