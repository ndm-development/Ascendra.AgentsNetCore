using Microsoft.Extensions.Options;

namespace Ascendra.Agents.Web.Services;

/// <summary>
/// Registra que una promesa cambió sin lanzar un corte completo desde la
/// petición del usuario. Se concilia al publicar la siguiente carga operativa
/// o en el ciclo nocturno.
/// </summary>
public sealed class PromiseOperationalRecalculationScheduler(
    IOptions<OperationalProcessingOptions> processingOptions,
    ILogger<PromiseOperationalRecalculationScheduler> logger)
{
    /// <summary>
    /// No crea tareas ni materializa pagos/contactos. La huella de promesas
    /// se incorporará a la siguiente carga o a la conciliación nocturna.
    /// </summary>
    public void Request(string action, int idPromise)
    {
        if (!processingOptions.Value.UsePostgres) return;
        logger.LogInformation(
            "Promesa {PromiseId} {Action}; se conciliará al publicar la siguiente carga o durante el ciclo nocturno.",
            idPromise, action);
    }
}
