using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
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
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;

    public DashboardMetricsService(IDbContextFactory<ApplicationDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public Task<DashboardMetrics> GetAsync(Guid tenantId, CancellationToken ct = default) =>
        GetAtAsync(tenantId, DateTime.UtcNow, ct);

    internal async Task<DashboardMetrics> GetAtAsync(Guid tenantId, DateTime nowUtc, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);

        var todayLocal = PolishTimeZone.FromUtc(nowUtc).Date;
        var todayStartUtc = PolishTimeZone.ToUtc(todayLocal);
        var tomorrowStartUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(1));
        var monthStartLocal = new DateTime(todayLocal.Year, todayLocal.Month, 1);
        var monthStartUtc = PolishTimeZone.ToUtc(monthStartLocal);
        var nextMonthStartUtc = PolishTimeZone.ToUtc(monthStartLocal.AddMonths(1));

        var availableProducts = await CurrentInventory.Query(db, tenantId, nowUtc)
            .CountAsync(row => row.Free > 0, ct);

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
                    && r.ReturnedAtUtc == null
                    && r.StartDateUtc <= nowUtc
                    && r.EndDateUtc > nowUtc),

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
                    && r.ReturnedAtUtc == null)
            })
            .SingleOrDefaultAsync(ct);

        if (agg == null)
        {
            return new DashboardMetrics(
                0, 0, 0, availableProducts,
                0m, 0, 0, 0,
                0, 0,
                0m, 0m, 0m, 0m);
        }

        // Wspólne źródło prawdy z Payments.razor (RentalGuards):
        // zapytanie ograniczone do bieżącego miesiąca, dzisiejszych odbiorów oraz otwartych (nieukończonych) nieopłaconych wynajmów,
        // dzięki czemu historyczne ukończone rekordy spoza miesiąca nie są wczytywane.
        var financialCandidates = await db.Rentals
            .AsNoTracking()
            .Where(r => r.Status != RentalStatus.Cancelled
                        && r.Status != RentalStatus.Draft
                        && ((r.PaidAtUtc != null && r.PaidAtUtc >= monthStartUtc && r.PaidAtUtc < nextMonthStartUtc)
                            || (r.DepositPaidAtUtc != null && r.DepositPaidAtUtc >= monthStartUtc && r.DepositPaidAtUtc < nextMonthStartUtc)
                            || (r.StartDateUtc >= todayStartUtc && r.StartDateUtc < tomorrowStartUtc)
                            || (r.Status != RentalStatus.Completed
                                && (r.PaidAmount < r.TotalAmount
                                    || (r.PaymentStatus != null
                                        && (r.PaymentStatus.Trim().ToLower() == "refunded"
                                            || r.PaymentStatus.Trim().ToLower() == "depositrefunded"))
                                    || (r.DamageCharge != null && r.DamageCharge > 0m)))))
            .Select(r => new Rental
            {
                Status = r.Status,
                PaymentStatus = r.PaymentStatus,
                TotalAmount = r.TotalAmount,
                DepositAmount = r.DepositAmount,
                PaidAmount = r.PaidAmount,
                StartDateUtc = r.StartDateUtc,
                DepositPaidAtUtc = r.DepositPaidAtUtc,
                PaidAtUtc = r.PaidAtUtc,
                ReturnDepositRefund = r.ReturnDepositRefund,
                DamageCharge = r.DamageCharge
            })
            .ToListAsync(ct);

        var unpaidRentals = 0;
        var dueTodayAmount = 0m;
        var overdueAmount = 0m;
        var paidTodayAmount = 0m;
        var monthRevenue = 0m;

        foreach (var r in financialCandidates)
        {
            var fullyPaid = Guards.RentalGuards.IsRentalPaid(r);
            var outstanding = Guards.RentalGuards.GetOutstandingAmount(r);

            if (!fullyPaid && r.Status is RentalStatus.Pending or RentalStatus.Confirmed or RentalStatus.Active)
            {
                unpaidRentals++;
            }

            if (outstanding > 0m)
            {
                if (r.StartDateUtc >= todayStartUtc && r.StartDateUtc < tomorrowStartUtc)
                {
                    dueTodayAmount += outstanding;
                }

                if (r.Status != RentalStatus.Completed && r.StartDateUtc < nowUtc)
                {
                    overdueAmount += outstanding;
                }
            }

            paidTodayAmount += Guards.RentalGuards.GetCollectedInUtcWindow(r, todayStartUtc, tomorrowStartUtc);
            monthRevenue += Guards.RentalGuards.GetCollectedInUtcWindow(r, monthStartUtc, nextMonthStartUtc);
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
            unpaidRentals,
            dueTodayAmount,
            overdueAmount,
            paidTodayAmount,
            monthRevenue);
    }

    public Task<List<TimelineEvent>> GetTodayTimelineAsync(Guid tenantId, CancellationToken ct = default) =>
        GetTimelineAtAsync(tenantId, DateTime.UtcNow, ct);

    internal async Task<List<TimelineEvent>> GetTimelineAtAsync(Guid tenantId, DateTime nowUtc, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);

        var todayLocal = PolishTimeZone.FromUtc(nowUtc).Date;
        var todayStartUtc = PolishTimeZone.ToUtc(todayLocal);
        var tomorrowStartUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(1));

        // Jedno skonsolidowane zapytanie zamiast 3 sekwencyjnych rund SQL (wydania dziś + zwroty dziś + spóźnione aktywne)
        var candidates = await db.Rentals.AsNoTracking()
            .Where(r => r.Status != RentalStatus.Cancelled
                && r.Status != RentalStatus.Draft
                && ((r.StartDateUtc >= todayStartUtc && r.StartDateUtc < tomorrowStartUtc && r.IssuedAtUtc == null)
                    || (r.EndDateUtc >= todayStartUtc && r.EndDateUtc < tomorrowStartUtc && r.ReturnedAtUtc == null)
                    || (r.Status == RentalStatus.Active && r.EndDateUtc < todayStartUtc && r.ReturnedAtUtc == null)))
            .Select(r => new
            {
                r.Id,
                r.Status,
                r.StartDateUtc,
                r.EndDateUtc,
                r.IssuedAtUtc,
                r.ReturnedAtUtc,
                CustomerName = r.Customer != null ? r.Customer.FullName : "—",
                ItemQty = r.Items.Sum(i => (long?)i.Quantity) ?? 0L
            })
            .ToListAsync(ct);

        var pickups = candidates
            .Where(r => r.StartDateUtc >= todayStartUtc && r.StartDateUtc < tomorrowStartUtc && r.IssuedAtUtc == null)
            .OrderBy(r => r.StartDateUtc)
            .Take(50)
            .ToList();

        var returns = candidates
            .Where(r => r.EndDateUtc >= todayStartUtc && r.EndDateUtc < tomorrowStartUtc && r.ReturnedAtUtc == null)
            .OrderBy(r => r.EndDateUtc)
            .Take(50)
            .ToList();

        var overdue = candidates
            .Where(r => r.Status == RentalStatus.Active && r.EndDateUtc < todayStartUtc && r.ReturnedAtUtc == null)
            .OrderByDescending(r => r.EndDateUtc)
            .Take(20)
            .ToList();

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
            OverdueSummary(todayLocal, r.EndDateUtc),
            r.Id)));

        return events.OrderBy(e => e.LocalTime).ThenBy(e => e.RentalId).ToList();
    }

    private static string OverdueSummary(DateTime todayLocal, DateTime endUtc)
    {
        var days = (todayLocal - endUtc.ToPolishTime().Date).Days;
        return days == 1 ? "Spóźniony zwrot · 1 dzień" : $"Spóźniony zwrot · {days} dni";
    }
}
