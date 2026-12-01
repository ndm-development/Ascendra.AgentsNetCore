using Microsoft.Extensions.Options;

namespace Ascendra.Agents.Web.Services;

/// <summary>
/// Registra que una promesa cambió sin lanzar un corte completo desde la
/// petición del usuario. El worker detecta ese cambio y lo concilia en su
/// siguiente ciclo programado.
/// </summary>
public sealed class PromiseOperationalRecalculationScheduler(
    IOptions<OperationalProcessingOptions> processingOptions,
    ILogger<PromiseOperationalRecalculationScheduler> logger)
{
    /// <summary>
    /// No crea tareas ni materializa pagos/contactos. La huella de promesas
    /// hará que el worker ejecute un único corte en el siguiente ciclo.
    /// </summary>
    public void Request(string action, int idPromise)
    {
        if (!processingOptions.Value.UsePostgres) return;
        logger.LogInformation(
            "Promesa {PromiseId} {Action}; se conciliará en el próximo ciclo operativo programado.",
            idPromise, action);
    }
}
