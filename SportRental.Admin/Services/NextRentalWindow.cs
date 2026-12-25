using SportRental.Admin.Services.Guards;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services;

/// <summary>A read-only fallback for one unavailable listing, within the original quote snapshot.</summary>
internal static class NextRentalWindow
{
    internal const int Horizon = 14;

    internal static IEnumerable<RentalPeriod> Candidates(RentalPeriod requested, bool hourly, DateTime nowUtc)
    {
        var pickup = requested.PickupLocal;
        var dropoff = requested.ReturnLocal;
        for (var days = 1; days <= Horizon; days++)
        {
            if (dropoff > DateTime.MaxValue.AddDays(-days) || pickup > DateTime.MaxValue.AddDays(-days))
                yield break;
            var shifted = RentalPeriod.ForBooking(pickup.AddDays(days), dropoff.AddDays(days), nowUtc);
            if (shifted is not RentalPeriod period)
                continue;
            // Keep the advertised Polish wall times. Do not silently add or
            // subtract a billed hour on a daylight-saving transition.
            if (hourly && period.EndUtc - period.StartUtc != requested.EndUtc - requested.StartUtc)
                continue;
            yield return period;
        }
    }

    internal static async Task<NextRentalOffer?> FindAsync(
        ApplicationDbContext db, ProductDto listing, int capacity, RentalPeriod requested,
        bool hourly, DateTime asOfUtc, CancellationToken ct)
    {
        if (capacity <= 0 || hourly && listing.HourlyPrice is not > 0m)
            return null;

        var candidates = Candidates(requested, hourly, asOfUtc).ToArray();
        if (candidates.Length == 0) return null;
        var dates = candidates.Select(p => DateOnly.FromDateTime(p.PickupLocal))
            .Union(candidates.Select(p => DateOnly.FromDateTime(p.ReturnLocal))).ToArray();
        var calendar = await ShopCalendar.LoadDatesAsync(db, [listing.TenantId], dates, ct);
        var open = candidates.Where(p => calendar.IsOpen(listing.TenantId, p.StartUtc) &&
                                         calendar.IsOpen(listing.TenantId, p.EndUtc)).ToArray();
        if (open.Length == 0) return null;

        var peaks = await InventoryAvailability.PeaksAsync(db, listing.TenantId, listing.Id, open, asOfUtc, ct);
        for (var i = 0; i < open.Length; i++)
        {
            var free = capacity - peaks[i];
            if (free <= 0) continue;
            var period = open[i];
            var amount = hourly
                ? PriceCalculator.HourlySubtotal(listing.HourlyPrice!.Value, period.Hours)
                : await PriceCalculator.DailySubtotalAsync(db, listing.TenantId, listing.Id, listing.DailyPrice,
                    1, DateOnly.FromDateTime(period.PickupLocal), period.Days, ct);
            return new NextRentalOffer(period.StartUtc, period.EndUtc, free, amount);
        }
        return null;
    }
}
