using Ascendra.Agents.Web.Infrastructure;
using Microsoft.Extensions.Options;

namespace Ascendra.Agents.Web.Services;

/// <summary>
/// Agrupa los cambios consecutivos de promesas en recálculos del corte
/// operativo. Nunca conserva una tarea por cada clic: mientras un corte está
/// en curso, los cambios posteriores se reducen a una sola pasada adicional.
/// </summary>
public sealed class PromiseOperationalRecalculationScheduler(
    IOptions<OperationalProcessingOptions> processingOptions,
    OperationalProcessingService operationalProcessing,
    ExcelSnapshotStore snapshots,
    ILogger<PromiseOperationalRecalculationScheduler> logger)
{
    private readonly object _sync = new();
    private bool _isRunning;
    private bool _isPending;
    private string _lastAction = "actualizada";
    private int _lastPromiseId;

    /// <summary>
    /// Solicita un corte sin esperar a que termine. Varias solicitudes hechas
    /// durante el mismo corte comparten una única ejecución posterior.
    /// </summary>
    public void Request(string action, int idPromise)
    {
        if (!processingOptions.Value.UsePostgres) return;

        lock (_sync)
        {
            _lastAction = action;
            _lastPromiseId = idPromise;
            _isPending = true;
            if (_isRunning) return;

            _isRunning = true;
            // Sólo se crea esta tarea al pasar de inactivo a activo. Task.Run
            // evita que la petición HTTP ejecute siquiera el primer acceso al
            // repositorio antes de devolver la respuesta al usuario.
            _ = Task.Run(ProcessPendingAsync);
        }
    }

    private async Task ProcessPendingAsync()
    {
        while (true)
        {
            string action;
            int idPromise;
            lock (_sync)
            {
                if (!_isPending)
                {
                    _isRunning = false;
                    return;
                }

                _isPending = false;
                action = _lastAction;
                idPromise = _lastPromiseId;
            }

            try
            {
                var run = await operationalProcessing.ProcessAsync(
                    OperationalClock.Date(DateTimeOffset.UtcNow), CancellationToken.None);
                await snapshots.RefreshAsync(CancellationToken.None);
                logger.LogInformation(
                    "Promesa {PromiseId} {Action}; corte {Run} recalculado en segundo plano.",
                    idPromise, action, run.Id);
            }
            catch (Exception exception)
            {
                logger.LogError(exception,
                    "La promesa {PromiseId} se {Action}, pero no se pudo recalcular el corte en segundo plano; el worker lo reintentará.",
                    idPromise, action);
            }
        }
    }
}
