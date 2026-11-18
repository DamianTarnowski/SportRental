using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Dashboard;

public record DashboardMetrics(
    int PendingIssues,
    int PendingReturns,
    int ActiveRentals,
    int AvailableProducts,
    decimal TodayRevenue,
    int TodayPickups,
    int TodayReturns,
    int UnsignedContracts,
    int OverdueReturns,
    int UnpaidRentals,
    decimal DueTodayAmount,
    decimal OverdueAmount,
    decimal PaidTodayAmount,
    decimal MonthRevenue);

public enum TimelineEventType { Pickup, Return, Overdue }

public record TimelineEvent(
    DateTime LocalTime,
    TimelineEventType Type,
    string CustomerName,
    string Summary,
    Guid RentalId);

/// <summary>
/// Centralne metryki Dashboardu i Wydań spójne z <c>RentalGuards</c> oraz polską strefą czasową (<c>Europe/Warsaw</c>).
/// Zamiast otwierania 14 równoległych połączeń Npgsql wykonuje jedno zagregowane zapytanie warunkowe na <c>Rentals</c>
/// oraz jedno zliczenie aktywnych produktów na wspólnym kontekście z <c>RequireTenant</c>.
/// </summary>
public class DashboardMetricsService
{
    private static readonly string[] PaidStatuses =
    [
        "Paid", "paid",
        "Succeeded", "succeeded",
        "DepositPaid", "depositpaid",
        "DepositRefunded", "depositrefunded"
    ];

    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;

    public DashboardMetricsService(IDbContextFactory<ApplicationDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<DashboardMetrics> GetAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);

        var nowUtc = DateTime.UtcNow;
        var todayLocal = PolishTimeZone.Today;
        var todayStartUtc = PolishTimeZone.ToUtc(todayLocal);
        var tomorrowStartUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(1));
        var monthStartLocal = new DateTime(todayLocal.Year, todayLocal.Month, 1);
        var monthStartUtc = PolishTimeZone.ToUtc(monthStartLocal);
        var nextMonthStartUtc = PolishTimeZone.ToUtc(monthStartLocal.AddMonths(1));

        var availableProducts = await db.Products
            .AsNoTracking()
            .CountAsync(p => p.IsActive && p.AvailableQuantity > 0 && !p.IsDeleted, ct);

        var agg = await db.Rentals
            .AsNoTracking()
            .GroupBy(_ => 1)
            .Select(g => new
            {
                PendingIssues = g.Count(r =>
                    (r.Status == RentalStatus.Confirmed || r.Status == RentalStatus.Pending)
                    && r.IssuedAtUtc == null),

                PendingReturns = g.Count(r =>
                    r.Status == RentalStatus.Active
                    && r.IssuedAtUtc != null
                    && r.ReturnedAtUtc == null),

                ActiveRentals = g.Count(r =>
                    r.Status == RentalStatus.Active
                    && r.StartDateUtc <= nowUtc
                    && r.EndDateUtc >= nowUtc),

                TodayRevenue = g
                    .Where(r => r.StartDateUtc >= todayStartUtc
                                && r.StartDateUtc < tomorrowStartUtc
                                && r.Status != RentalStatus.Cancelled
                                && r.Status != RentalStatus.Draft)
                    .Sum(r => (decimal?)r.TotalAmount) ?? 0m,

                TodayPickups = g.Count(r =>
                    r.StartDateUtc >= todayStartUtc
                    && r.StartDateUtc < tomorrowStartUtc
                    && r.IssuedAtUtc == null
                    && r.Status != RentalStatus.Cancelled
                    && r.Status != RentalStatus.Draft),

                TodayReturns = g.Count(r =>
                    r.EndDateUtc >= todayStartUtc
                    && r.EndDateUtc < tomorrowStartUtc
                    && r.ReturnedAtUtc == null
                    && r.Status != RentalStatus.Cancelled
                    && r.Status != RentalStatus.Draft),

                UnsignedContracts = g.Count(r =>
                    (r.Status == RentalStatus.Confirmed
                     || r.Status == RentalStatus.Pending
                     || r.Status == RentalStatus.Active)
                    && (r.ContractUrl == null || r.ContractUrl == "")),

                OverdueReturns = g.Count(r =>
                    r.Status == RentalStatus.Active
                    && r.EndDateUtc < nowUtc
                    && r.ReturnedAtUtc == null),

                UnpaidRentals = g.Count(r =>
                    (r.Status == RentalStatus.Pending
                     || r.Status == RentalStatus.Confirmed
                     || r.Status == RentalStatus.Active)
                    && !PaidStatuses.Contains(r.PaymentStatus)
                    && !(r.TotalAmount > 0m && r.PaidAmount >= r.TotalAmount)),

                DueTodayAmount = g
                    .Where(r => r.StartDateUtc >= todayStartUtc
                                && r.StartDateUtc < tomorrowStartUtc
                                && r.Status != RentalStatus.Cancelled
                                && r.Status != RentalStatus.Draft
                                && !PaidStatuses.Contains(r.PaymentStatus)
                                && !(r.TotalAmount > 0m && r.PaidAmount >= r.TotalAmount))
                    .Sum(r => (decimal?)(r.TotalAmount > r.PaidAmount ? r.TotalAmount - r.PaidAmount : 0m)) ?? 0m,

                OverdueAmount = g
                    .Where(r => r.Status != RentalStatus.Cancelled
                                && r.Status != RentalStatus.Completed
                                && r.Status != RentalStatus.Draft
                                && r.StartDateUtc < nowUtc
                                && !PaidStatuses.Contains(r.PaymentStatus)
                                && !(r.TotalAmount > 0m && r.PaidAmount >= r.TotalAmount))
                    .Sum(r => (decimal?)(r.TotalAmount > r.PaidAmount ? r.TotalAmount - r.PaidAmount : 0m)) ?? 0m,

                PaidTodayAmount = g
                    .Where(r => r.Status != RentalStatus.Cancelled
                                && r.PaymentStatus != "Refunded"
                                && r.PaymentStatus != "refunded"
                                && (r.PaidAmount > 0m
                                    || r.PaymentStatus == "Paid" || r.PaymentStatus == "paid"
                                    || r.PaymentStatus == "Succeeded" || r.PaymentStatus == "succeeded"))
                    .Sum(r => (decimal?)(
                        r.DepositPaidAtUtc == null
                            ? (r.PaidAtUtc != null && r.PaidAtUtc >= todayStartUtc && r.PaidAtUtc < tomorrowStartUtc
                                ? (r.PaidAmount > 0m ? r.PaidAmount : r.TotalAmount)
                                : 0m)
                            : ((r.DepositPaidAtUtc >= todayStartUtc && r.DepositPaidAtUtc < tomorrowStartUtc
                                    ? (r.DepositAmount <= 0m
                                        ? 0m
                                        : ((r.PaidAmount > 0m ? r.PaidAmount : r.TotalAmount) < r.DepositAmount
                                            ? (r.PaidAmount > 0m ? r.PaidAmount : r.TotalAmount)
                                            : r.DepositAmount))
                                    : 0m)
                               + (r.PaidAtUtc != null && r.PaidAtUtc >= todayStartUtc && r.PaidAtUtc < tomorrowStartUtc
                                    ? ((r.PaidAmount > 0m ? r.PaidAmount : r.TotalAmount) > (r.DepositAmount <= 0m ? 0m : r.DepositAmount)
                                        ? (r.PaidAmount > 0m ? r.PaidAmount : r.TotalAmount) - (r.DepositAmount <= 0m ? 0m : r.DepositAmount)
                                        : 0m)
                                    : 0m)))) ?? 0m,

                MonthRevenue = g
                    .Where(r => r.Status != RentalStatus.Cancelled
                                && r.PaymentStatus != "Refunded"
                                && r.PaymentStatus != "refunded"
                                && (r.PaidAmount > 0m
                                    || r.PaymentStatus == "Paid" || r.PaymentStatus == "paid"
                                    || r.PaymentStatus == "Succeeded" || r.PaymentStatus == "succeeded"))
                    .Sum(r => (decimal?)(
                        r.DepositPaidAtUtc == null
                            ? (r.PaidAtUtc != null && r.PaidAtUtc >= monthStartUtc && r.PaidAtUtc < nextMonthStartUtc
                                ? (r.PaidAmount > 0m ? r.PaidAmount : r.TotalAmount)
                                : 0m)
                            : ((r.DepositPaidAtUtc >= monthStartUtc && r.DepositPaidAtUtc < nextMonthStartUtc
                                    ? (r.DepositAmount <= 0m
                                        ? 0m
                                        : ((r.PaidAmount > 0m ? r.PaidAmount : r.TotalAmount) < r.DepositAmount
                                            ? (r.PaidAmount > 0m ? r.PaidAmount : r.TotalAmount)
                                            : r.DepositAmount))
                                    : 0m)
                               + (r.PaidAtUtc != null && r.PaidAtUtc >= monthStartUtc && r.PaidAtUtc < nextMonthStartUtc
                                    ? ((r.PaidAmount > 0m ? r.PaidAmount : r.TotalAmount) > (r.DepositAmount <= 0m ? 0m : r.DepositAmount)
                                        ? (r.PaidAmount > 0m ? r.PaidAmount : r.TotalAmount) - (r.DepositAmount <= 0m ? 0m : r.DepositAmount)
                                        : 0m)
                                    : 0m)))) ?? 0m
            })
            .FirstOrDefaultAsync(ct);

        if (agg == null)
        {
            return new DashboardMetrics(
                0, 0, 0, availableProducts,
                0m, 0, 0, 0,
                0, 0,
                0m, 0m, 0m, 0m);
        }

        return new DashboardMetrics(
            agg.PendingIssues,
            agg.PendingReturns,
            agg.ActiveRentals,
            availableProducts,
            agg.TodayRevenue,
            agg.TodayPickups,
            agg.TodayReturns,
            agg.UnsignedContracts,
            agg.OverdueReturns,
            agg.UnpaidRentals,
            agg.DueTodayAmount,
            agg.OverdueAmount,
            agg.PaidTodayAmount,
            agg.MonthRevenue);
    }

    public async Task<List<TimelineEvent>> GetTodayTimelineAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);

        var nowUtc = DateTime.UtcNow;
        var todayLocal = PolishTimeZone.Today;
        var todayStartUtc = PolishTimeZone.ToUtc(todayLocal);
        var tomorrowStartUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(1));

        var pickups = await db.Rentals.AsNoTracking()
            .Where(r => r.StartDateUtc >= todayStartUtc && r.StartDateUtc < tomorrowStartUtc
                && r.IssuedAtUtc == null
                && r.Status != RentalStatus.Cancelled
                && r.Status != RentalStatus.Draft)
            .OrderBy(r => r.StartDateUtc)
            .Take(50)
            .Select(r => new
            {
                r.Id,
                r.StartDateUtc,
                CustomerName = r.Customer != null ? r.Customer.FullName : "—",
                ItemQty = r.Items.Sum(i => (int?)i.Quantity) ?? 0
            })
            .ToListAsync(ct);

        var returns = await db.Rentals.AsNoTracking()
            .Where(r => r.EndDateUtc >= todayStartUtc && r.EndDateUtc < tomorrowStartUtc
                && r.ReturnedAtUtc == null
                && r.Status != RentalStatus.Cancelled
                && r.Status != RentalStatus.Draft)
            .OrderBy(r => r.EndDateUtc)
            .Take(50)
            .Select(r => new
            {
                r.Id,
                r.EndDateUtc,
                CustomerName = r.Customer != null ? r.Customer.FullName : "—",
                ItemQty = r.Items.Sum(i => (int?)i.Quantity) ?? 0
            })
            .ToListAsync(ct);

        var overdue = await db.Rentals.AsNoTracking()
            .Where(r => r.Status == RentalStatus.Active
                && r.EndDateUtc < todayStartUtc
                && r.ReturnedAtUtc == null)
            .OrderByDescending(r => r.EndDateUtc)
            .Take(20)
            .Select(r => new
            {
                r.Id,
                r.EndDateUtc,
                CustomerName = r.Customer != null ? r.Customer.FullName : "—"
            })
            .ToListAsync(ct);

        var events = new List<TimelineEvent>(pickups.Count + returns.Count + overdue.Count);
        events.AddRange(pickups.Select(r => new TimelineEvent(
            r.StartDateUtc.ToPolishTime(),
            TimelineEventType.Pickup,
            r.CustomerName,
            $"Wydanie · {r.ItemQty} szt.",
            r.Id)));
        events.AddRange(returns.Select(r => new TimelineEvent(
            r.EndDateUtc.ToPolishTime(),
            TimelineEventType.Return,
            r.CustomerName,
            $"Zwrot · {r.ItemQty} szt.",
            r.Id)));
        events.AddRange(overdue.Select(r => new TimelineEvent(
            r.EndDateUtc.ToPolishTime(),
            TimelineEventType.Overdue,
            r.CustomerName,
            $"Spóźniony zwrot · {Math.Max(1, (int)(nowUtc - r.EndDateUtc).TotalDays + 1)} dni",
            r.Id)));

        return events.OrderBy(e => e.LocalTime).ToList();
    }
}
