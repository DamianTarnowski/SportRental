using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Logging;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;

namespace SportRental.Admin.Services.Employees;

public sealed record EmployeeOffboardingResult(bool Found, Guid? UserId, string? EmployeeName);

public interface IEmployeeOffboardingService
{
    Task<EmployeeOffboardingResult> OffboardAsync(
        Guid tenantId,
        Guid employeeId,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default);
}

/// <summary>
/// Jedno źródło prawdy dla usunięcia pracownika (zarówno z panelu <c>/admin/employees</c>,
/// jak i z <c>DELETE /api/employees/{id}</c>): oznacza rekord jako usunięty, odbiera rolę
/// <c>Employee</c>, czyści przypisanie do wypożyczalni (<c>TenantUsers</c>, <c>TenantId</c>,
/// claim <c>tenant-id</c>), unieważnia <c>RefreshTokens</c> i rotuje <c>SecurityStamp</c>
/// (natychmiastowa rewokacja aktywnych sesji i JWT), a następnie uruchamia anonimizację RODO w Ziarno.
/// </summary>
public sealed class EmployeeOffboardingService(
    IDbContextFactory<ApplicationDbContext> dbFactory,
    IServiceScopeFactory scopeFactory,
    IAuditLogger auditLogger,
    ILogger<EmployeeOffboardingService> logger,
    SportRentalZiarnoStoreHolder? ziarnoStore = null) : IEmployeeOffboardingService
{
    public async Task<EmployeeOffboardingResult> OffboardAsync(
        Guid tenantId,
        Guid employeeId,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new UnauthorizedAccessException("Wymagany aktywny kontekst wypożyczalni (TenantId).");

        await using var db = await dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var employee = await db.Employees
            .FirstOrDefaultAsync(e => e.Id == employeeId, ct);

        if (employee is null)
            return new EmployeeOffboardingResult(false, null, null);

        employee.IsDeleted = true;
        employee.UpdatedAtUtc = DateTime.UtcNow;

        var revokedUserId = employee.UserId;
        var canRevokeAccount = false;

        if (revokedUserId.HasValue)
        {
            // Używamy świeżego zakresu DI zamiast UserManager z długowiecznego circuitu Blazor Server,
            // aby uniknąć nieświeżych śledzonych encji i cichych błędów ConcurrencyFailure.
            await using var identityScope = scopeFactory.CreateAsyncScope();
            var userManager = identityScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByIdAsync(revokedUserId.Value.ToString());
            var isOwner = user is not null && await userManager.IsInRoleAsync(user, RoleNames.Owner);
            var isSuperAdmin = user is not null && await userManager.IsInRoleAsync(user, RoleNames.SuperAdmin);
            var userBelongsToTenant = user is not null && user.TenantId == tenantId;
            canRevokeAccount = userBelongsToTenant && !isOwner && !isSuperAdmin;

            if (canRevokeAccount)
            {
                if (await userManager.IsInRoleAsync(user!, RoleNames.Employee))
                {
                    EnsureIdentitySucceeded(
                        await userManager.RemoveFromRoleAsync(user!, RoleNames.Employee),
                        "odebranie roli Employee");
                }

                user!.TenantId = null;
                EnsureIdentitySucceeded(
                    await userManager.UpdateAsync(user),
                    "wyczyszczenie TenantId");

                var existingClaims = await userManager.GetClaimsAsync(user);
                var tenantClaims = existingClaims
                    .Where(c => string.Equals(c.Type, "tenant-id", StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(c.Value, tenantId.ToString(), StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (tenantClaims.Count > 0)
                {
                    EnsureIdentitySucceeded(
                        await userManager.RemoveClaimsAsync(user, tenantClaims),
                        "usunięcie claimu tenant-id");
                }

                EnsureIdentitySucceeded(
                    await userManager.UpdateSecurityStampAsync(user),
                    "rotacja SecurityStamp");
            }

            var tenantUsers = await db.TenantUsers
                .Where(tu => tu.TenantId == tenantId &&
                             tu.UserId == revokedUserId.Value &&
                             (!isOwner || tu.Role != RoleNames.Owner))
                .ToListAsync(ct);
            if (tenantUsers.Count > 0)
            {
                db.TenantUsers.RemoveRange(tenantUsers);
            }

            // Tokeny odświeżania unieważniamy wyłącznie wtedy, gdy konto nadal należy do tej wypożyczalni
            // i nie jest właścicielem/SuperAdminem (zapobiega wylogowaniu użytkownika innego tenanta).
            if (canRevokeAccount)
            {
                var refreshTokens = await db.RefreshTokens
                    .Where(rt => rt.UserId == revokedUserId.Value)
                    .ToListAsync(ct);
                if (refreshTokens.Count > 0)
                {
                    db.RefreshTokens.RemoveRange(refreshTokens);
                }
            }
        }

        // Unieważnij ewentualne niezaakceptowane zaproszenia pracownicze dla tego samego adresu e-mail.
        if (!string.IsNullOrWhiteSpace(employee.Email))
        {
            var normalizedEmail = employee.Email.Trim().ToLowerInvariant();
            var pendingInvitations = await db.EmployeeInvitations
                .Where(ei => !ei.IsUsed && ei.Email.ToLower() == normalizedEmail)
                .ToListAsync(ct);
            if (pendingInvitations.Count > 0)
            {
                db.EmployeeInvitations.RemoveRange(pendingInvitations);
            }
        }

        await db.SaveChangesAsync(ct);

        if (canRevokeAccount && revokedUserId.HasValue && ziarnoStore is not null)
        {
            try
            {
                await ziarnoStore.AnonymizeUserAsync(
                    tenantId.ToString("D"),
                    revokedUserId.Value.ToString("D"),
                    ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Ziarno RODO anonymization warning for removed employee user {UserId}", revokedUserId.Value);
            }
        }

        try
        {
            await auditLogger.LogTenantActionAsync(
                tenantId: tenantId,
                action: "Employee.Deleted",
                entityType: nameof(Employee),
                entityId: employee.Id,
                message: $"Usunięto pracownika {employee.FullName} i odebrano uprawnienia dostępu do wypożyczalni.",
                actorUserId: actorUserId,
                actorName: actorName,
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Audit log warning after offboarding employee {EmployeeId}", employee.Id);
        }

        logger.LogInformation("Offboarded employee {EmployeeName} ({EmployeeId}) from tenant {TenantId}",
            employee.FullName, employee.Id, tenantId);

        return new EmployeeOffboardingResult(true, revokedUserId, employee.FullName);
    }

    private static void EnsureIdentitySucceeded(IdentityResult result, string operation)
    {
        if (result.Succeeded)
            return;

        var details = string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Description}"));
        throw new InvalidOperationException($"Nie powiodła się operacja Identity ({operation}): {details}");
    }
}
