using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Payments;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Concurrency;
using SportRental.Admin.Services.Rentals;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Sales;

/// <summary>
/// Dokańcza zwroty pieniędzy za anulowane zamówienia, gdy operator nie odpowiedział od razu, dosyła zaległe maile o rezerwacjach
/// i usuwa stare wpisy historii asystenta. Bez tego klient czekałby na pieniądze, aż ktoś ze sklepu kliknie „Ponów zwrot”.
/// </summary>
public sealed class SaleUpkeep(IServiceScopeFactory scopes, ILogger<SaleUpkeep> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AfterRefusal = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await RunOnceAsync(DateTime.UtcNow, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Nie udało się dokończyć zwrotów za towary");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal async Task RunOnceAsync(DateTime now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await using var held = await scope.ServiceProvider.GetRequiredService<IPostgresJobLock>().TryAcquireAsync("sale-upkeep", ct);
        if (held is null)
            return;

        List<SaleOrder> waiting;
        await using (var db = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateSystemDbContext())
        {
            await db.AiChanges.Where(c => c.AtUtc < now - AiChanges.Kept).ExecuteDeleteAsync(ct);
            waiting = await db.SaleOrders.AsNoTracking().Where(o => o.Status == SaleOrderStatus.Cancelled && o.PaymentIntentId != null)
                .OrderBy(o => o.UpdatedAtUtc).Take(50).ToListAsync(ct);
        }

        var orders = scope.ServiceProvider.GetRequiredService<SaleOrders>();
        foreach (var order in waiting)
        {
            // Zwrot w toku tylko sprawdzamy. Odrzucony wymaga zwykle pieniędzy na koncie sklepu, więc nie ponawiamy go co chwilę.
            var wait = order.PendingRefund is { } pending && !RentalRefunds.NeedsReconciliation(pending) ? Interval : AfterRefusal;
            if (now - order.UpdatedAtUtc < wait)
                continue;
            try
            {
                await orders.ResumeRefundAsync(order.TenantId, order.Id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Nie udało się ponowić zwrotu za zamówienie {OrderId}", order.Id);
            }
        }

        await scope.ServiceProvider.GetRequiredService<CheckoutFinalizationService>().SendMissedAsync(now, ct);
    }
}
