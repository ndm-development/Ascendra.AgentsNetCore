using System.Security.Claims;
using Ascendra.Agents.Web.Auth;
using Ascendra.Agents.Web.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace Ascendra.Agents.Web.Services;

public sealed record AppearanceOption(AppearanceMode Mode, string Label, string Description)
{
    public string Key => Mode.ToString().ToLowerInvariant();

    public static readonly IReadOnlyList<AppearanceOption> All =
    [
        new(AppearanceMode.Light, "Claro", "Vidrio luminoso"),
        new(AppearanceMode.Dark, "Oscuro", "Vidrio nocturno"),
        new(AppearanceMode.Pink, "Pink", "Vidrio editorial"),
        new(AppearanceMode.Sierra, "Sierra", "Vidrio mineral"),
        new(AppearanceMode.Aurora, "Aurora", "Vidrio polar"),
        new(AppearanceMode.Oceano, "Océano", "Vidrio abisal"),
        new(AppearanceMode.Ambar, "Ámbar", "Vidrio dorado"),
        new(AppearanceMode.Kintsugi, "Kintsugi", "Oro reparado")
    ];

    public static AppearanceOption For(AppearanceMode mode) => All.Single(option => option.Mode == mode);
}

// Estado por circuito. El ID de escritura se obtiene exclusivamente de la sesión autenticada.
public sealed class AppearancePreferences(IAgentAppearanceRepository repository, IOptions<AgentDirectoryOptions> options,
    IJSRuntime js, ILogger<AppearancePreferences> logger)
{
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromSeconds(5);
    private string _actorId = "";
    private string _username = "";
    private bool SyncEnabled => options.Value.UsePostgres && _actorId.Length > 0;

    public AppearanceMode Mode { get; private set; } = AppearanceMode.Light;
    public AgentAppearance? Saved { get; private set; }
    public string? Warning { get; private set; }
    public bool Busy { get; private set; }
    public event Action? Changed;

    public async Task LoadAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true) return;
        _actorId = principal.FindFirstValue(AgentClaimTypes.AgentId) ?? "";
        _username = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
        if (!SyncEnabled) return;
        try
        {
            using var timeout = new CancellationTokenSource(SyncTimeout);
            Saved = await repository.ReadOwnAsync(_actorId, timeout.Token);
            Mode = Saved?.Mode ?? AppearanceMode.Light;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            logger.LogWarning(ex, "No se pudo cargar la apariencia de la cuenta.");
            Warning = "No se pudo consultar la apariencia guardada. Se usará la de este navegador.";
        }
    }

    public async Task RestoreBrowserAsync()
    {
        if (Busy || _username.Length == 0) return;
        Busy = true;
        try
        {
            if (Saved is null)
            {
                var local = await js.InvokeAsync<string?>("ascendraAppearance.load", _username);
                var match = AppearanceOption.All.FirstOrDefault(option =>
                    option.Mode.ToString().Equals(local, StringComparison.OrdinalIgnoreCase));
                if (match is null) return;
                Mode = match.Mode;
                if (SyncEnabled && Warning is null) await PersistAsync(onlyIfMissing: true);
            }
            await CacheAsync();
        }
        catch (Exception ex) when (IsBrowserError(ex)) { logger.LogDebug(ex, "Apariencia local no disponible."); }
        finally
        {
            Busy = false;
            Changed?.Invoke();
        }
    }

    public async Task SelectAsync(AppearanceMode mode)
    {
        if (Busy || !Enum.IsDefined(mode)) return;
        Busy = true;
        Mode = mode;
        try
        {
            if (SyncEnabled) await PersistAsync(onlyIfMissing: false);
            await CacheAsync();
        }
        finally
        {
            Busy = false;
            Changed?.Invoke();
        }
    }

    public async Task ApplyManagementChangeAsync(string agentId, AgentAppearance saved)
    {
        if (!agentId.Equals(_actorId, StringComparison.OrdinalIgnoreCase)) return;
        Saved = saved;
        Mode = saved.Mode;
        Warning = null;
        Changed?.Invoke();
        await CacheAsync();
    }

    private async Task PersistAsync(bool onlyIfMissing)
    {
        try
        {
            using var timeout = new CancellationTokenSource(SyncTimeout);
            Saved = await repository.SaveOwnAsync(_actorId, Mode, onlyIfMissing, timeout.Token);
            Mode = Saved.Mode;
            Warning = null;
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            logger.LogWarning(ex, "No se pudo guardar la apariencia de la cuenta.");
            Warning = "La apariencia se aplicó solo en este equipo. Vuelve a seleccionarla para sincronizarla.";
        }
    }

    private async Task CacheAsync()
    {
        if (_username.Length == 0) return;
        try { await js.InvokeVoidAsync("ascendraAppearance.save", _username, Mode.ToString()); }
        catch (Exception ex) when (IsBrowserError(ex)) { logger.LogDebug(ex, "No se pudo actualizar la copia local de la apariencia."); }
    }

    private static bool IsBrowserError(Exception ex) =>
        ex is JSException or JSDisconnectedException or OperationCanceledException;

    private static bool IsStorageError(Exception ex) =>
        ex is Npgsql.NpgsqlException or TimeoutException or OperationCanceledException or InvalidOperationException;
}
