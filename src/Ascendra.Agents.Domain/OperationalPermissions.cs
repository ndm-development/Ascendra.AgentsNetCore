namespace Ascendra.Agents.Domain;

/// <summary>
/// Reglas de acceso centralizadas para evitar que una misma autorización se
/// replique de forma distinta entre páginas, servicios y acciones.
/// </summary>
public static class OperationalPermissions
{
    public const string PersonalDashboardRoles = "Agente,Floor Support,Gestor Senior";
    public const string AssignmentRoles = "Agente,Gestor Senior";
    public const string TeamConsoleRoles = "Gerente,Supervisor,Floor Support,Gestor Senior,Director";
    public const string PromiseManagementRoles = "Gerente,Supervisor,Director";

    public const string DirectoryManagementRoles = "Gerente,Director";
    public const string PaymentPromiseValidationRoles = "Gerente,Director";
    public static bool CanManageDirectory(string? role) =>
        role?.Equals("Gerente", StringComparison.OrdinalIgnoreCase) == true
        || role?.Equals("Director", StringComparison.OrdinalIgnoreCase) == true;

    public static bool CanReviewPaymentPromiseValidation(string? role) =>
        role?.Equals("Gerente", StringComparison.OrdinalIgnoreCase) == true
        || role?.Equals("Director", StringComparison.OrdinalIgnoreCase) == true;

    public static bool CanManagePromises(string? role) =>
        role?.Equals("Gerente", StringComparison.OrdinalIgnoreCase) == true
        || role?.Equals("Supervisor", StringComparison.OrdinalIgnoreCase) == true
        || role?.Equals("Director", StringComparison.OrdinalIgnoreCase) == true;
}
