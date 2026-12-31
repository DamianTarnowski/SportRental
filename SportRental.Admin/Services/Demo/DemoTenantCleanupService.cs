using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Concurrency;
using SportRental.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Demo;

/// <summary>
/// Background service — co <c>Interval</c> (domyślnie 6h) usuwa demo tenanty, którym wygasło <c>DemoExpiresAtUtc</c>.
/// Usuwa wszystkie powiązane encje w ścisłym porządku topologicznym kluczy obcych (bez naruszania wspólnych
/// klientów marketplace <c>TenantId == Guid.Empty</c> ani innych tenantów).
/// </summary>
public class DemoTenantCleanupService : BackgroundService
{
    public const string JobLockName = "demo-tenant-cleanup";

    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    private readonly IServiceProvider _services;
    private readonly ILogger<DemoTenantCleanupService> _logger;

    public DemoTenantCleanupService(IServiceProvider services, ILogger<DemoTenantCleanupService> logger)
    {
        _services = services;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Pierwsze sprawdzenie po 5 min od startu — żeby nie blokować bootu.
            await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await CleanupExpiredDemosAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "DemoCleanup failed");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normalne zamknięcie hosta
        }
    }

    internal async Task CleanupExpiredDemosAsync(CancellationToken ct)
    {
        var jobLock = _services.GetService<IPostgresJobLock>();
        await using var distributedLock = jobLock is not null
            ? await jobLock.TryAcquireAsync(JobLockName, ct)
            : null;
        if (jobLock is not null && distributedLock is null)
        {
            return;
        }

        List<Guid> expired;
        using (var listScope = _services.CreateScope())
        {
            var dbFactory = listScope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
            await using var listDb = await dbFactory.CreateDbContextAsync(ct);
            listDb.EnableSystemCrossTenantAccess();
            var now = DateTime.UtcNow;

            expired = await listDb.Tenants
                .IgnoreQueryFilters()
                .Where(t => t.IsDemo && t.DemoExpiresAtUtc != null && t.DemoExpiresAtUtc < now)
                .Select(t => t.Id)
                .Take(100)
                .ToListAsync(ct);
        }

        if (expired.Count == 0)
        {
            _logger.LogDebug("DemoCleanup: nothing expired");
            return;
        }

        _logger.LogInformation("DemoCleanup: deleting {Count} expired demo tenants", expired.Count);

        foreach (var tenantId in expired)
        {
            try
            {
                using var tenantScope = _services.CreateScope();
                var db = tenantScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var userManager = tenantScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                db.EnableSystemCrossTenantAccess();

                await DeleteTenantCascadeAsync(db, userManager, tenantId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to delete demo tenant {TenantId}", tenantId);
            }
        }
    }

    private async Task DeleteTenantCascadeAsync(
        ApplicationDbContext db,
        UserManager<ApplicationUser> userManager,
        Guid tenantId,
        CancellationToken ct)
    {
        await using var tx = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        var demoCustomerIds = await db.Customers
            .IgnoreQueryFilters()
            .Where(c => c.TenantId == tenantId)
            .Select(c => c.Id)
            .ToListAsync(ct);

        var demoRentalIds = await db.Rentals
            .IgnoreQueryFilters()
            .Where(r => r.TenantId == tenantId)
            .Select(r => r.Id)
            .ToListAsync(ct);

        var demoProductIds = await db.Products
            .IgnoreQueryFilters()
            .Where(p => p.TenantId == tenantId)
            .Select(p => p.Id)
            .ToListAsync(ct);

        var demoReviewIds = await db.RentalReviews
            .IgnoreQueryFilters()
            .Where(rr => rr.TenantId == tenantId || (demoRentalIds.Count > 0 && demoRentalIds.Contains(rr.RentalId)))
            .Select(rr => rr.Id)
            .ToListAsync(ct);

        var demoRentalItemIds = demoRentalIds.Count == 0 && demoProductIds.Count == 0
            ? new List<Guid>()
            : await db.RentalItems
                .IgnoreQueryFilters()
                .Where(ri => demoRentalIds.Contains(ri.RentalId) || demoProductIds.Contains(ri.ProductId))
                .Select(ri => ri.Id)
                .ToListAsync(ct);

        var demoOrderIds = demoCustomerIds.Count == 0
            ? new List<Guid>()
            : await db.MarketplaceOrders
                .IgnoreQueryFilters()
                .Where(o => demoCustomerIds.Contains(o.CustomerId))
                .Select(o => o.Id)
                .ToListAsync(ct);

        var demoSessionIds = demoCustomerIds.Count == 0
            ? new List<Guid>()
            : await db.MarketplaceOrders
                .IgnoreQueryFilters()
                .Where(o => demoCustomerIds.Contains(o.CustomerId) && o.CheckoutSessionId != Guid.Empty)
                .Select(o => o.CheckoutSessionId)
                .Distinct()
                .ToListAsync(ct);

        // 1. Opinie o pozycjach, opinie o najmie i klientach
        if (demoReviewIds.Count > 0 || demoRentalItemIds.Count > 0 || demoProductIds.Count > 0)
        {
            await db.RentalItemReviews
                .IgnoreQueryFilters()
                .Where(rir => demoReviewIds.Contains(rir.RentalReviewId)
                           || demoRentalItemIds.Contains(rir.RentalItemId)
                           || demoProductIds.Contains(rir.ProductId))
                .ExecuteDeleteAsync(ct);
        }

        await db.RentalReviews
            .IgnoreQueryFilters()
            .Where(r => r.TenantId == tenantId || (demoRentalIds.Count > 0 && demoRentalIds.Contains(r.RentalId)))
            .ExecuteDeleteAsync(ct);

        await db.CustomerReviews
            .IgnoreQueryFilters()
            .Where(cr => cr.TenantId == tenantId
                      || (demoCustomerIds.Count > 0 && demoCustomerIds.Contains(cr.CustomerId))
                      || (demoRentalIds.Count > 0 && demoRentalIds.Contains(cr.RentalId)))
            .ExecuteDeleteAsync(ct);

        // 2. Powiadomienia, potwierdzenia, kalendarz, rabaty, vouchery i faktury
        await db.RentalReminderDeliveries
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId || (demoRentalIds.Count > 0 && demoRentalIds.Contains(x.RentalId)))
            .ExecuteDeleteAsync(ct);

        await db.RentalConfirmations
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId || (demoRentalIds.Count > 0 && demoRentalIds.Contains(x.RentalId)))
            .ExecuteDeleteAsync(ct);

        await db.SmsConfirmations
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId || (demoRentalIds.Count > 0 && demoRentalIds.Contains(x.RentalId)))
            .ExecuteDeleteAsync(ct);

        await db.GoogleCalendarEvents
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId || (demoRentalIds.Count > 0 && demoRentalIds.Contains(x.RentalId)))
            .ExecuteDeleteAsync(ct);

        await db.GoogleCalendarConfigs
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.DiscountRedemptions
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId || (demoRentalIds.Count > 0 && demoRentalIds.Contains(x.RentalId)))
            .ExecuteDeleteAsync(ct);

        await db.DiscountCodes
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.VoucherRedemptions
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId || (demoRentalIds.Count > 0 && demoRentalIds.Contains(x.RentalId)))
            .ExecuteDeleteAsync(ct);

        await db.Vouchers
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.Invoices
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId ||
                (demoRentalIds.Count > 0 && x.RentalId != null && demoRentalIds.Contains(x.RentalId.Value)))
            .ExecuteDeleteAsync(ct);

        // Pozycje zamówień znikają kaskadowo, a towar dopiero po nich.
        await db.SaleOrders
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.AiChanges
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.SaleProducts
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.InvoiceCounters
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.KsefConfigs
            .IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        // 3. Pozycje najmu i najmy (przed zamówieniami marketplace i produktami)
        if (demoRentalItemIds.Count > 0)
        {
            await db.RentalItems
                .IgnoreQueryFilters()
                .Where(i => demoRentalItemIds.Contains(i.Id))
                .ExecuteDeleteAsync(ct);
        }

        await db.Rentals
            .IgnoreQueryFilters()
            .Where(r => r.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        // 4. Zamówienia marketplace należące wyłącznie do klientów tego demo tenanta (nigdy wspólnych Guid.Empty)
        if (demoCustomerIds.Count > 0 || demoOrderIds.Count > 0)
        {
            await db.GuestOrderAccessTokens
                .IgnoreQueryFilters()
                .Where(g => demoCustomerIds.Contains(g.CustomerId) || (g.MarketplaceOrderId != null && demoOrderIds.Contains(g.MarketplaceOrderId.Value)))
                .ExecuteDeleteAsync(ct);
        }

        if (demoOrderIds.Count > 0)
        {
            await db.MarketplaceOrders
                .IgnoreQueryFilters()
                .Where(o => demoOrderIds.Contains(o.Id))
                .ExecuteDeleteAsync(ct);
        }

        if (demoSessionIds.Count > 0)
        {
            await db.CheckoutSessions
                .IgnoreQueryFilters()
                .Where(cs => demoSessionIds.Contains(cs.Id)
                          && !db.MarketplaceOrders.IgnoreQueryFilters().Any(o => o.CheckoutSessionId == cs.Id))
                .ExecuteDeleteAsync(ct);
        }

        // 5. Blokady, reguły cenowe, produkty, kategorie i klienci tenanta
        await db.ReservationHolds
            .IgnoreQueryFilters()
            .Where(h => h.TenantId == tenantId || (demoProductIds.Count > 0 && demoProductIds.Contains(h.ProductId)))
            .ExecuteDeleteAsync(ct);

        await db.PriceRules
            .IgnoreQueryFilters()
            .Where(pr => pr.TenantId == tenantId || (demoProductIds.Count > 0 && demoProductIds.Contains(pr.ProductId)))
            .ExecuteDeleteAsync(ct);

        await db.Products
            .IgnoreQueryFilters()
            .Where(p => p.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.ProductCategories
            .IgnoreQueryFilters()
            .Where(pc => pc.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.Customers
            .IgnoreQueryFilters()
            .Where(c => c.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        // 6. Szablony umów, godziny otwarcia, pracownicy, logi, czat i członkostwa
        await db.ContractTemplates
            .IgnoreQueryFilters()
            .Where(t => t.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        var scheduleIds = await db.BusinessHoursSchedules
            .IgnoreQueryFilters()
            .Where(s => s.TenantId == tenantId)
            .Select(s => s.Id)
            .ToListAsync(ct);

        if (scheduleIds.Count > 0)
        {
            await db.BusinessHoursDays
                .IgnoreQueryFilters()
                .Where(d => scheduleIds.Contains(d.ScheduleId))
                .ExecuteDeleteAsync(ct);
        }

        await db.BusinessHoursSchedules
            .IgnoreQueryFilters()
            .Where(s => s.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.BusinessHoursExceptions
            .IgnoreQueryFilters()
            .Where(e => e.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.EmployeePermissions
            .IgnoreQueryFilters()
            .Where(ep => ep.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.Employees
            .IgnoreQueryFilters()
            .Where(e => e.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.EmployeeInvitations
            .IgnoreQueryFilters()
            .Where(ei => ei.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        var conversationIds = await db.ChatConversations
            .IgnoreQueryFilters()
            .Where(c => c.TenantId == tenantId)
            .Select(c => c.Id)
            .ToListAsync(ct);

        await db.ChatMessages
            .IgnoreQueryFilters()
            .Where(m => m.TenantId == tenantId || (conversationIds.Count > 0 && conversationIds.Contains(m.ConversationId)))
            .ExecuteDeleteAsync(ct);

        await db.ChatConversations
            .IgnoreQueryFilters()
            .Where(c => c.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.UserFeedbacks
            .IgnoreQueryFilters()
            .Where(f => f.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.AuditLogs
            .IgnoreQueryFilters()
            .Where(a => a.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.ErrorLogs
            .IgnoreQueryFilters()
            .Where(e => e.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.TenantUsers
            .IgnoreQueryFilters()
            .Where(tu => tu.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        // 7. Konta Identity użytkowników demo + ich tokeny odświeżania
        var users = await db.Users
            .Where(u => u.TenantId == tenantId && u.IsDemoUser)
            .ToListAsync(ct);

        if (users.Count > 0)
        {
            var userIds = users.Select(u => u.Id).ToList();
            await db.RefreshTokens
                .IgnoreQueryFilters()
                .Where(rt => userIds.Contains(rt.UserId))
                .ExecuteDeleteAsync(ct);

            foreach (var u in users)
            {
                var delRes = await userManager.DeleteAsync(u);
                if (!delRes.Succeeded)
                {
                    var errors = string.Join("; ", delRes.Errors.Select(e => e.Description));
                    throw new InvalidOperationException($"Nie udało się usunąć konta demo {u.Id}: {errors}");
                }
            }
        }

        // 8. Dane firmy oraz sam rekord Tenant
        await db.CompanyInfos
            .IgnoreQueryFilters()
            .Where(c => c.TenantId == tenantId)
            .ExecuteDeleteAsync(ct);

        await db.Tenants
            .IgnoreQueryFilters()
            .Where(t => t.Id == tenantId)
            .ExecuteDeleteAsync(ct);

        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }

        if (users.Count > 0)
        {
            var ziarnoStore = _services.GetService<SportRental.Admin.Services.Ai.SportRentalZiarnoStoreHolder>();
            if (ziarnoStore is not null)
            {
                foreach (var u in users)
                {
                    try
                    {
                        await ziarnoStore.AnonymizeUserAsync(tenantId.ToString("D"), u.Id.ToString("D"), ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogDebug(ex, "DemoCleanup: Ziarno RODO anonymization skipped for demo user {UserId}", u.Id);
                    }
                }
            }
        }

        _logger.LogInformation("Deleted demo tenant {TenantId} + {Users} users", tenantId, users.Count);
    }
}
