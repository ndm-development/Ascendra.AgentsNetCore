using Microsoft.Extensions.Options;

namespace Ascendra.Agents.Infrastructure;

/// <summary>Interruptor explícito: no cambia la fuente del CRM al desplegar código.</summary>
public sealed class OperationalProcessingOptions
{
    public const string SectionName = "OperationalProcessing";
    public bool UsePostgres { get; init; }
    /// <summary>
    /// Hora de Ciudad de México para la conciliación preventiva diaria. Las
    /// cargas de cartera, pagos y referencias se procesan de inmediato; las
    /// promesas se muestran en cuanto se guardan.
    /// </summary>
    public int NightlyReconciliationHourMexicoCity { get; init; } = 3;
}

/// <summary>
/// Ejecuta una conciliación preventiva nocturna. Los cambios de fuentes se
/// procesan desde la carga para no repetir el corte completo durante el día.
/// </summary>
public sealed class OperationalProcessingWorker(
    IOptionsMonitor<OperationalProcessingOptions> options,
    OperationalProcessingService processing,
    ILogger<OperationalProcessingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var recoveryPending = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (recoveryPending)
            {
                recoveryPending = false;
                if (options.CurrentValue.UsePostgres)
                {
                    try
                    {
                        var recovered = await processing.ProcessAsync(
                            OperationalProcessingSchedule.MexicoDate(DateTimeOffset.UtcNow), stoppingToken);
                        logger.LogInformation("Recuperación posterior al arranque disponible: {Run}; contactos {Contacts}; pagos {Payments}; promesas {Promises}.",
                            recovered.Id, recovered.Result.Contacts.Count, recovered.Result.Payments.Count, recovered.Result.Promises.Count);
                    }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning("La recuperación posterior al arranque se canceló porque el servicio está deteniéndose; se reintentará al volver a iniciar.");
                        recoveryPending = true;
                    }
                    catch (Exception exception)
                    {
                        logger.LogError(exception, "No se pudo completar la recuperación posterior al arranque; se conserva el corte anterior.");
                        recoveryPending = true;
                    }
                }
            }

            if (recoveryPending)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                continue;
            }

            try
            {
                var scheduledAt = OperationalProcessingSchedule.NextNightlyRunUtc(
                    DateTimeOffset.UtcNow, options.CurrentValue.NightlyReconciliationHourMexicoCity);
                logger.LogInformation("Próxima conciliación nocturna programada para {ScheduledAt} UTC.", scheduledAt);
                await Task.Delay(scheduledAt - DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                logger.LogError(exception, "No se pudo programar la conciliación nocturna de PostgreSQL.");
                try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                continue;
            }

            try
            {
                if (!options.CurrentValue.UsePostgres) continue;
                var run = await processing.ProcessAsync(OperationalProcessingSchedule.MexicoDate(DateTimeOffset.UtcNow), stoppingToken);
                logger.LogInformation("Conciliación nocturna disponible: {Run}; contactos {Contacts}; pagos {Payments}; promesas {Promises}.",
                    run.Id, run.Result.Contacts.Count, run.Result.Payments.Count, run.Result.Promises.Count);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                // No borra el corte previo ni detiene el CRM si una carga llegó incompleta.
                logger.LogError(exception, "No se pudo ejecutar la conciliación nocturna de PostgreSQL.");
            }
        }
    }
}

public static class OperationalProcessingSchedule
{
    private static readonly TimeZoneInfo MexicoCityTimeZone = ResolveMexicoCityTimeZone();

    public static DateTimeOffset NextNightlyRunUtc(DateTimeOffset instant, int hourMexicoCity)
    {
        var localNow = TimeZoneInfo.ConvertTime(instant, MexicoCityTimeZone);
        var hour = Math.Clamp(hourMexicoCity, 0, 23);
        var localRun = DateTime.SpecifyKind(localNow.Date.AddHours(hour), DateTimeKind.Unspecified);
        if (localRun <= localNow.DateTime) localRun = localRun.AddDays(1);
        return new DateTimeOffset(localRun, MexicoCityTimeZone.GetUtcOffset(localRun)).ToUniversalTime();
    }

    public static DateOnly MexicoDate(DateTimeOffset instant) => DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTime(instant, MexicoCityTimeZone).DateTime);

    private static TimeZoneInfo ResolveMexicoCityTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("America/Mexico_City"); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Local; }
        catch (InvalidTimeZoneException) { return TimeZoneInfo.Local; }
    }
}
