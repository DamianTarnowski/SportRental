using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Dashboard;

public sealed record DashboardRental(
    Guid Id, string CustomerName, CustomerTrustLevel TrustLevel,
    DateTime StartDateUtc, DateTime EndDateUtc, long Units, decimal Amount);
public sealed record DailyBookings(DateTime LocalDate, int Count);

public sealed record DashboardActivity(
    List<DashboardRental> UpcomingReturns, List<DashboardRental> ActiveNow, List<DailyBookings> Week)
{
    internal static async Task<DashboardActivity> ReadAsync(
        ApplicationDbContext db, DateTime nowUtc, CancellationToken ct = default)
    {
        var today = PolishTimeZone.FromUtc(nowUtc).Date;
        var weekAhead = PolishTimeZone.ToUtc(today.AddDays(7));

        // Never show returned or cancelled orders among work still to be done.
        var open = db.Rentals.AsNoTracking().Where(r => r.ReturnedAtUtc == null
            && (r.Status == RentalStatus.Active || r.Status == RentalStatus.Confirmed || r.Status == RentalStatus.Pending));
        var upcoming = await FirstByReturnAsync(open.Where(r => r.EndDateUtc >= nowUtc && r.EndDateUtc < weekAhead), ct);
        var active = await FirstByReturnAsync(open.Where(r =>
            r.Status == RentalStatus.Active && r.StartDateUtc <= nowUtc && r.EndDateUtc > nowUtc), ct);

        var weekStart = PolishTimeZone.ToUtc(today.AddDays(-6));
        var tomorrow = PolishTimeZone.ToUtc(today.AddDays(1));
        var starts = await db.Rentals.AsNoTracking()
            .Where(r => r.Status != RentalStatus.Cancelled && r.Status != RentalStatus.Draft
                && r.StartDateUtc >= weekStart && r.StartDateUtc < tomorrow)
            .Select(r => r.StartDateUtc)
            .ToListAsync(ct);
        var counts = starts.CountBy(start => start.ToPolishTime().Date).ToDictionary();
        var week = Enumerable.Range(-6, 7).Select(offset => today.AddDays(offset))
            .Select(day => new DailyBookings(day, counts.GetValueOrDefault(day))).ToList();

        return new DashboardActivity(upcoming, active, week);
    }

    private static Task<List<DashboardRental>> FirstByReturnAsync(IQueryable<Rental> query, CancellationToken ct) =>
        query.OrderBy(r => r.EndDateUtc).ThenBy(r => r.Id).Take(6)
            .Select(r => new DashboardRental(
                r.Id, r.Customer != null ? r.Customer.FullName : "Klient bez nazwy",
                r.Customer != null ? r.Customer.TrustLevel : CustomerTrustLevel.Unverified,
                r.StartDateUtc, r.EndDateUtc, r.Items.Sum(i => (long)i.Quantity), r.TotalAmount))
            .ToListAsync(ct);
}
