using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Rentals;

/// <summary>
/// Pricing state for one open counter rental. A negotiated daily rate belongs to
/// a line, not a product. Editing its hourly rate must not disable seasonal pricing.
/// </summary>
internal sealed class RentalDraftPricing(IEnumerable<PriceRule> rules)
{
    private readonly ILookup<Guid, PriceRule> _rules = rules.ToLookup(rule => rule.ProductId);
    private readonly HashSet<Guid> _manualDailyRates = [];

    public static decimal Rate(RentalItem item, RentalType type) =>
        type == RentalType.Hourly ? item.PricePerHour ?? 0m : item.PricePerDay;

    public void SetRate(RentalItem item, RentalType type, decimal rate)
    {
        rate = Math.Round(Math.Max(0m, rate), 2, MidpointRounding.AwayFromZero);
        if (rate == Rate(item, type))
            return;

        if (type == RentalType.Hourly)
        {
            item.PricePerHour = rate;
            return;
        }

        item.PricePerDay = rate;
        _manualDailyRates.Add(item.Id);
    }

    /// <summary>
    /// Restore the agreed total, including a zero-price rental. Daily lines whose
    /// stored amount differs from today's rules keep their original daily rate.
    /// </summary>
    public decimal? Restore(
        Rental rental,
        IReadOnlyList<RentalItem> items,
        IReadOnlyDictionary<Guid, Product> products)
    {
        _manualDailyRates.Clear();
        var firstDay = DateOnly.FromDateTime(PolishRentalTime.FromUtc(rental.StartDateUtc));
        var days = PolishRentalTime.CalculateBillableDays(rental.StartDateUtc, rental.EndDateUtc);
        foreach (var item in items)
        {
            var product = products.GetValueOrDefault(item.ProductId);
            if (rental.RentalType == RentalType.Hourly)
            {
                item.PricePerHour ??= product?.HourlyPrice;
                continue;
            }

            // A daily booking may have a stale, unused hourly quote from an older catalog.
            item.PricePerHour = product?.HourlyPrice;
            if (product is null || item.Subtotal != DailyUnitTotal(product, firstDay, days) * item.Quantity)
                _manualDailyRates.Add(item.Id);
        }

        return items.Sum(item => item.Subtotal) == rental.TotalAmount ? null : rental.TotalAmount;
    }

    public void Recalculate(RentalItem item, Product? product, RentalType type, RentalPeriod period)
    {
        if (type == RentalType.Hourly)
        {
            item.PricePerHour ??= product?.HourlyPrice;
            item.Subtotal = Math.Round(Rate(item, type) * item.Quantity * period.Hours,
                2, MidpointRounding.AwayFromZero);
            return;
        }

        var days = period.Days;
        if (product is null || _manualDailyRates.Contains(item.Id))
        {
            item.Subtotal = Math.Round(item.PricePerDay * item.Quantity * days, 2, MidpointRounding.AwayFromZero);
            return;
        }

        var unitTotal = DailyUnitTotal(product, DateOnly.FromDateTime(period.PickupLocal), days);
        // Keep the exact sum. A rounded average multiplied back by days can lose grosze.
        item.PricePerDay = Math.Round(unitTotal / days, 2, MidpointRounding.AwayFromZero);
        item.Subtotal = unitTotal * item.Quantity;
    }

    private decimal DailyUnitTotal(Product product, DateOnly firstDay, int days) =>
        PriceCalculator.CalculateDailySubtotal(product.DailyPrice, 1, firstDay, days, _rules[product.Id]);
}
