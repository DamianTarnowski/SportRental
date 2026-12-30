namespace SportRental.Infrastructure.Tenancy;

/// <summary>Tenant data was queried through a context whose scope was never chosen.</summary>
/// <remarks>
/// Deliberately not an <see cref="InvalidOperationException"/>: endpoints translate that type into a
/// business refusal and show its message, while a missing scope is a defect that has to surface as an error.
/// </remarks>
public sealed class MissingTenantScopeException() : Exception(
    "Kontekst bazy nie ma wybranego zakresu wypożyczalni. Wywołaj RequireTenant(tenantId) albo, " +
    "dla świadomej operacji na wszystkich wypożyczalniach, EnableSystemCrossTenantAccess().");
