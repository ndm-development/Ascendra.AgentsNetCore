using Microsoft.Extensions.Options;

namespace Ascendra.Agents.Infrastructure;

/// <summary>Interruptor explícito: no cambia la fuente del CRM al desplegar código.</summary>
public sealed class OperationalProcessingOptions
{
    public const string SectionName = "OperationalProcessing";
    public bool UsePostgres { get; init; }
    /// <summary>
    /// Cadencia máxima para conciliar cambios de promesas que no proceden de
    /// una carga. Las cargas de cartera, pagos y referencias se procesan de
    /// inmediato porque publican una fuente nueva.
    /// </summary>
    public int ReconciliationIntervalMinutes { get; init; } = 60;
}

/// <summary>
/// Recalcula sólo cuando cambió una fuente vigente o una promesa. El servicio
/// es seguro frente a varias instancias: el repositorio publica un único corte
/// bajo bloqueo transaccional.
/// </summary>
public sealed class OperationalProcessingWorker(
    IOptionsMonitor<OperationalProcessingOptions> options,
    OperationalProcessingService processing,
    ILogger<OperationalProcessingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (options.CurrentValue.UsePostgres)
                {
                    var run = await processing.ProcessAsync(MexicoDate(DateTimeOffset.UtcNow), stoppingToken);
                    logger.LogInformation("Proceso operativo disponible: {Run}; contactos {Contacts}; pagos {Payments}; promesas {Promises}.",
                        run.Id, run.Result.Contacts.Count, run.Result.Payments.Count, run.Result.Promises.Count);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                // No borra el corte previo ni detiene el CRM si una carga llegó incompleta.
                logger.LogError(exception, "No se pudo ejecutar el proceso operativo de PostgreSQL.");
            }
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(Math.Clamp(
                    options.CurrentValue.ReconciliationIntervalMinutes, 15, 24 * 60)), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private static DateOnly MexicoDate(DateTimeOffset instant) => DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTimeBySystemTimeZoneId(instant, "America/Mexico_City").DateTime);
}
