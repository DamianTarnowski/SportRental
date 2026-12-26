using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Tenancy;

namespace SportRental.Admin.Services.Demo;

/// Sprawdza czy aktualnie zalogowany user/tenant to demo.
/// Używane w SMS/Email senderach: w demo nie wysyłamy realnych wiadomości,
/// tylko logujemy "co by poszło".
public interface IDemoGuard
{
    Task<bool> IsCurrentTenantDemoAsync(CancellationToken ct = default);
}

public class DemoGuard : IDemoGuard
{
    private readonly ITenantProvider _tenantProvider;
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly ILogger<DemoGuard> _logger;

    // Thread-safe cache: tenant ID → IsDemo. Demo flag nie zmienia się w czasie życia tenanta.
    private static readonly ConcurrentDictionary<Guid, bool> _cache = new();

    public DemoGuard(
        ITenantProvider tenantProvider,
        IDbContextFactory<ApplicationDbContext> dbFactory,
        ILogger<DemoGuard> logger)
    {
        _tenantProvider = tenantProvider;
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task<bool> IsCurrentTenantDemoAsync(CancellationToken ct = default)
    {
        var tenantId = _tenantProvider.GetCurrentTenantId();
        if (tenantId is null || tenantId.Value == Guid.Empty) return false;

        if (_cache.TryGetValue(tenantId.Value, out var cached))
            return cached;

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var isDemo = await db.Tenants
                .AsNoTracking()
                .IgnoreQueryFilters()
                .Where(t => t.Id == tenantId.Value)
                .Select(t => (bool?)t.IsDemo)
                .FirstOrDefaultAsync(ct);

            if (!isDemo.HasValue)
            {
                // Fail-closed dla usuniętego lub nieistniejącego tenanta (np. po cleanupie demo),
                // bez zatruwania cache'u stałym wpisem.
                return true;
            }

            _cache[tenantId.Value] = isDemo.Value;
            return isDemo.Value;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DemoGuard lookup failed for tenant {TenantId} — failing closed (suppressing external send).", tenantId);
            return true; // fail-closed: w razie awarii odczytu tenanta nigdy nie wyślij realnego SMS/e-maila dla potencjalnego demo
        }
    }
}
