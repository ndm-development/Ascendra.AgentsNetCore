using System.Security.Claims;
using System.Globalization;
using Ascendra.Agents.Web.Auth;
using Ascendra.Agents.Web.Domain;

namespace Ascendra.Agents.Web.Services;

/// <summary>Estado mínimo por circuito; los datos operativos nunca se guardan en el navegador.</summary>
public sealed class DashboardSession
{
    public AgentUser? User { get; private set; }
    public bool IsAgent => User?.IsAgent == true;
    public bool HasFullAccess => User?.HasFullAccess == true;
    public bool IsManager => User?.IsManager == true;
    public bool IsSupervisor => User?.IsSupervisor == true;
    public bool IsFloorSupport => User?.IsFloorSupport == true;
    public bool IsGestorSenior => User?.IsGestorSenior == true;
    public bool IsSupportRole => User?.IsSupportRole == true;
    public bool IsSupervisorView => User?.IsSupervisorView == true;
    public bool IsDirector => User?.IsDirector == true;
    public bool CanManagePromises => User?.CanManagePromises == true;
    public bool CanManageDirectory => User?.CanManageDirectory == true;

    public string AccountTypeLabel => User?.Role switch
    {
        "Agente" => "Gestor",
        "Floor Support" => "Floor support",
        "Gestor Senior" => "Gestor Senior",
        var role when !string.IsNullOrWhiteSpace(role) => role,
        _ => "Cuenta",
    } ?? "Cuenta";

    public string Greeting
    {
        get
        {
            var name = ShortName;
            return string.IsNullOrWhiteSpace(name) ? "Buen ritmo. Sigue así." : $"Buen ritmo, {name}. Sigue asi!.";
        }
    }

    public string ShortName
    {
        get
        {
            if (User is null) return string.Empty;
            var firstName = User.DisplayName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? User.DisplayName;
            return DisplayNameCase(firstName);
        }
    }

    private static string DisplayNameCase(string value)
    {
        var culture = CultureInfo.GetCultureInfo("es-MX");
        return culture.TextInfo.ToTitleCase(value.Trim().ToLower(culture));
    }

    public void Apply(ClaimsPrincipal principal)
    {
        var username = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        var displayName = principal.FindFirstValue(ClaimTypes.Name) ?? string.Empty;
        var role = principal.FindFirstValue(ClaimTypes.Role) ?? "Agente";
        var agentId = principal.FindFirstValue(AgentClaimTypes.AgentId) ?? string.Empty;
        User = new AgentUser(agentId, username, displayName, role, true);
    }
}
