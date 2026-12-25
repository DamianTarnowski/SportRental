using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Rentals;

/// <summary>
/// Pricing state for one open counter rental. A negotiated daily rate belongs to
/// a line, not a product. Editing its hourly rate must not disable seasonal pricing.
/// </summary>
internal sealed class RentalDraftPricing(IEnumerable<PriceRule> rules)
{
    private readonly Dictionary<Guid, PriceRule[]> _rules =
        rules.GroupBy(rule => rule.ProductId).ToDictionary(group => group.Key, group => group.ToArray());
    private readonly HashSet<Guid> _manualDailyRates = [];
    private readonly HashSet<Guid> _storedHourlyRates = [];
    private readonly Dictionary<Guid, (int Days, int Quantity, decimal Amount)> _originalDailyTotals = [];
    private readonly HashSet<Guid> _useCurrentHourlyPrice = [];

    public void AddProduct(Guid productId, PriceRule[] productRules) => _rules.TryAdd(productId, productRules);

    public bool CanEditHourlyRate(RentalItem item, Product? product) =>
        product?.HourlyPrice is > 0m || _storedHourlyRates.Contains(item.Id);

    public static decimal Rate(RentalItem item, RentalType type) =>
        type == RentalType.Hourly ? item.PricePerHour ?? 0m : item.PricePerDay;

    public void SetRate(RentalItem item, RentalType type, decimal rate)
    {
        rate = Math.Round(Math.Max(0m, rate), 2, MidpointRounding.AwayFromZero);
        if (rate == Rate(item, type))
            return;

        if (type == RentalType.Hourly)
        {
            _useCurrentHourlyPrice.Remove(item.Id);
            item.PricePerHour = rate;
            return;
        }

        _originalDailyTotals.Remove(item.Id);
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
        _storedHourlyRates.Clear();
        _originalDailyTotals.Clear();
        _useCurrentHourlyPrice.Clear();
        var firstDay = DateOnly.FromDateTime(PolishRentalTime.FromUtc(rental.StartDateUtc));
        var days = PolishRentalTime.CalculateBillableDays(rental.StartDateUtc, rental.EndDateUtc);
        foreach (var item in items)
        {
            var product = products.GetValueOrDefault(item.ProductId);
            if (rental.RentalType == RentalType.Hourly)
            {
                var hours = rental.HoursRented is > 0
                    ? rental.HoursRented.Value
                    : (int)Math.Ceiling((rental.EndDateUtc - rental.StartDateUtc).TotalHours);
                if (item.PricePerHour is null && hours > 0 && item.Quantity > 0 && item.Subtotal > 0m)
                    item.PricePerHour = Math.Round(item.Subtotal / ((decimal)item.Quantity * hours), 2, MidpointRounding.AwayFromZero);
                item.PricePerHour ??= product?.HourlyPrice;
                if (item.PricePerHour is > 0m)
                    _storedHourlyRates.Add(item.Id);
                continue;
            }

            // Refresh the unused hourly quote only if the operator switches to hourly.
            _useCurrentHourlyPrice.Add(item.Id);
            if (product is null || item.Subtotal != DailyUnitTotal(product, firstDay, days) * item.Quantity)
            {
                _manualDailyRates.Add(item.Id);
                if (item.Quantity > 0)
                    _originalDailyTotals[item.Id] = (days, item.Quantity, item.Subtotal);
            }
        }

        return items.Sum(item => item.Subtotal) == rental.TotalAmount ? null : rental.TotalAmount;
    }

    public void Recalculate(RentalItem item, Product? product, RentalType type, RentalPeriod period)
    {
        if (type == RentalType.Hourly)
        {
            if (_useCurrentHourlyPrice.Remove(item.Id) || item.PricePerHour is null)
                item.PricePerHour = product?.HourlyPrice;
            item.Subtotal = Math.Round(Rate(item, type) * item.Quantity * period.Hours,
                2, MidpointRounding.AwayFromZero);
            return;
        }

        var days = period.Days;
        if (product is null || _manualDailyRates.Contains(item.Id))
        {
            // The old tariff may no longer exist. Reuse its exact amount for the same
            // duration rather than multiplying a rounded historical average.
            item.Subtotal = _originalDailyTotals.TryGetValue(item.Id, out var saved) && days == saved.Days
                ? Math.Round(saved.Amount * item.Quantity / saved.Quantity, 2, MidpointRounding.AwayFromZero)
                : Math.Round(item.PricePerDay * item.Quantity * days, 2, MidpointRounding.AwayFromZero);
            return;
        }

        var unitTotal = DailyUnitTotal(product, DateOnly.FromDateTime(period.PickupLocal), days);
        // Keep the exact sum. A rounded average multiplied back by days can lose grosze.
        item.PricePerDay = Math.Round(unitTotal / days, 2, MidpointRounding.AwayFromZero);
        item.Subtotal = unitTotal * item.Quantity;
    }

    private decimal DailyUnitTotal(Product product, DateOnly firstDay, int days) =>
        PriceCalculator.CalculateDailySubtotal(product.DailyPrice, 1, firstDay, days, _rules.GetValueOrDefault(product.Id) ?? []);
}
