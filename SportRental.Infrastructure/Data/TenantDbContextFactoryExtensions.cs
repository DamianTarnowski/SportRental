using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Tenancy;

namespace SportRental.Infrastructure.Data;

public static class TenantDbContextFactoryExtensions
{
    public static ApplicationDbContext CreateTenantDbContext(
        this IDbContextFactory<ApplicationDbContext> factory,
        Guid? tenantId)
    {
        var db = factory.CreateDbContext();
        try
        {
            return db.RequireTenant(tenantId);
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public static ApplicationDbContext CreateTenantDbContext(
        this IDbContextFactory<ApplicationDbContext> factory,
        ITenantProvider tenantProvider)
        => factory.CreateTenantDbContext(tenantProvider.GetCurrentTenantId());

    public static async Task<ApplicationDbContext> CreateTenantDbContextAsync(
        this IDbContextFactory<ApplicationDbContext> factory,
        Guid? tenantId,
        CancellationToken cancellationToken = default)
    {
        var db = await factory.CreateDbContextAsync(cancellationToken);
        try
        {
            return db.RequireTenant(tenantId);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    public static Task<ApplicationDbContext> CreateTenantDbContextAsync(
        this IDbContextFactory<ApplicationDbContext> factory,
        ITenantProvider tenantProvider,
        CancellationToken cancellationToken = default)
        => factory.CreateTenantDbContextAsync(tenantProvider.GetCurrentTenantId(), cancellationToken);

    /// <inheritdoc cref="ApplicationDbContext.EnableSystemCrossTenantAccess"/>
    public static ApplicationDbContext CreateSystemDbContext(this IDbContextFactory<ApplicationDbContext> factory)
        => factory.CreateDbContext().EnableSystemCrossTenantAccess();

    /// <inheritdoc cref="ApplicationDbContext.EnableSystemCrossTenantAccess"/>
    public static async Task<ApplicationDbContext> CreateSystemDbContextAsync(
        this IDbContextFactory<ApplicationDbContext> factory,
        CancellationToken cancellationToken = default)
        => (await factory.CreateDbContextAsync(cancellationToken)).EnableSystemCrossTenantAccess();
}
