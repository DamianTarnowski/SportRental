using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Rentals;

internal sealed record DayBooking(
    Guid Id, string Customer, string? FirstProduct, long Quantity, DateTime StartUtc, DateTime EndUtc,
    DateTime CreatedAtUtc, RentalStatus Status, bool HasContract, decimal Price, decimal Due);

/// <summary>
/// A calendar date includes all bookings touching the day, even a return
/// exactly at midnight. Inventory separately uses half-open time intervals.
/// Read all sections from one SQL snapshot with a narrow projection.
/// </summary>
internal sealed record ScheduleDay(
    List<DayBooking> Bookings, List<DayBooking> Pickups, List<DayBooking> Returns,
    List<DayBooking> Contracts, List<DayBooking> Payments)
{
    internal static async Task<ScheduleDay> ReadAsync(
        ApplicationDbContext db, Guid shop, DateTime day, CancellationToken ct = default)
    {
        db.RequireTenant(shop);
        var start = PolishTimeZone.ToUtc(day.Date);
        var end = day.Date == DateTime.MaxValue.Date
            ? DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)
            : PolishTimeZone.ToUtc(day.Date.AddDays(1));

        var candidates = await db.Rentals.AsNoTracking()
            .Where(r => r.TenantId == shop &&
                ((r.Status != RentalStatus.Cancelled && r.EndDateUtc >= start && r.StartDateUtc < end)
                 || (r.ContractUrl != null && r.ContractUrl != "" && r.CreatedAtUtc >= start && r.CreatedAtUtc < end)))
            .Select(RentalCredit.Projection)
            .OrderBy(x => x.Booking.StartDateUtc).ThenBy(x => x.Booking.Id)
            .Select(x => new DayBooking(
                x.Booking.Id,
                x.Booking.Customer == null ? "Klient bez nazwy" : x.Booking.Customer.FullName,
                x.Booking.Items.Where(i => i.Product != null && i.Product.TenantId == shop)
                    .OrderBy(i => i.Product!.Name).ThenBy(i => i.Id)
                    .Select(i => i.Product!.Name).FirstOrDefault(),
                x.Booking.Items.Sum(i => (long)i.Quantity),
                x.Booking.StartDateUtc, x.Booking.EndDateUtc, x.Booking.CreatedAtUtc, x.Booking.Status,
                x.Booking.ContractUrl != null && x.Booking.ContractUrl != "",
                x.Booking.TotalAmount, Math.Max(0m, x.Booking.TotalAmount - x.Amount) + x.UncoveredDamage))
            .ToListAsync(ct);

        List<DayBooking> bookings = [], pickups = [], returns = [], contracts = [], payments = [];
        foreach (var booking in candidates)
        {
            if (booking.HasContract && booking.CreatedAtUtc >= start && booking.CreatedAtUtc < end)
                contracts.Add(booking);

            // A contract may have been created today for another rental date.
            if (booking.Status == RentalStatus.Cancelled || booking.EndUtc < start || booking.StartUtc >= end)
                continue;
            bookings.Add(booking);
            if (booking.StartUtc >= start)
            {
                pickups.Add(booking);
                if (booking.Status != RentalStatus.Draft && booking.Due > 0m)
                    payments.Add(booking);
            }
            if (booking.EndUtc < end)
                returns.Add(booking);
        }
        return new ScheduleDay(bookings, pickups,
            [.. returns.OrderBy(r => r.EndUtc).ThenBy(r => r.Id)],
            [.. contracts.OrderBy(r => r.CreatedAtUtc).ThenBy(r => r.Id)], payments);
    }
}
