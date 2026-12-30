using AwesomeAssertions;
using SportRental.Admin.Services.Rentals;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Tests.Services.Rentals;

public sealed class RentalDraftPricingTests
{
    private static readonly DateTime Pickup = new(2027, 1, 2, 9, 0, 0);

    [Fact]
    public void HourlyEdit_RoundsTheRateAndBillsEveryStartedHourForEveryUnit()
    {
        var product = Bike();
        var item = Line(product);
        var pricing = new RentalDraftPricing([]);
        var period = Period(Pickup.AddMinutes(121), true);

        pricing.Recalculate(item, product, RentalType.Hourly, period);
        item.Subtotal.Should().Be(120m);

        pricing.SetRate(item, RentalType.Hourly, 17.455m);
        pricing.Recalculate(item, product, RentalType.Hourly, period);

        RentalDraftPricing.Rate(item, RentalType.Hourly).Should().Be(17.46m);
        RentalDraftPricing.Rate(item, RentalType.Daily).Should().Be(80m);
        item.Subtotal.Should().Be(104.76m);
    }

    [Fact]
    public void HourlyEdit_DoesNotFreezeSeasonalDailyPricingOrRoundAwayAGrosz()
    {
        var product = Bike();
        var item = Line(product);
        var pricing = new RentalDraftPricing([OneDayRule(product, 81m)]);
        var period = Period(Pickup.AddDays(3));

        pricing.SetRate(item, RentalType.Hourly, 25m);
        pricing.Recalculate(item, product, RentalType.Daily, period);
        item.PricePerDay.Should().Be(80.33m);
        item.Subtotal.Should().Be(482m);

        pricing.SetRate(item, RentalType.Daily, item.PricePerDay);
        pricing.Recalculate(item, product, RentalType.Daily, period);
        item.Subtotal.Should().Be(482m, "tabbing through a rounded average is not an override");
        pricing.Recalculate(item, product, RentalType.Hourly, Period(Pickup.AddHours(3), true));
        item.Subtotal.Should().Be(150m);
    }

    [Fact]
    public void ManualDailyRate_AppliesToOneLineAndSurvivesTwoTypeChanges()
    {
        var product = Bike();
        var first = Line(product);
        var second = Line(product);
        var pricing = new RentalDraftPricing([OneDayRule(product, 81m)]);
        var period = Period(Pickup.AddDays(3));

        pricing.SetRate(first, RentalType.Daily, 60m);
        pricing.Recalculate(first, product, RentalType.Hourly, Period(Pickup.AddHours(2), true));
        first.Subtotal.Should().Be(80m);
        pricing.Recalculate(first, product, RentalType.Daily, period);
        pricing.Recalculate(second, product, RentalType.Daily, period);

        first.Subtotal.Should().Be(360m);
        second.Subtotal.Should().Be(482m);
    }

    [Fact]
    public void Restore_KeepsNegotiatedLineAndTotalWhileAnUnchangedLineStillUsesSeasonalPrices()
    {
        var product = Bike();
        var first = Line(product);
        first.PricePerDay = 60m;
        first.Subtotal = 120m;
        var second = Line(product);
        second.Subtotal = 160m;
        var rental = Booking(Period(Pickup.AddDays(1)), 0m);
        var pricing = new RentalDraftPricing([OneDayRule(product, 81m)]);

        pricing.Restore(rental, [first, second], new Dictionary<Guid, Product> { [product.Id] = product })
            .Should().Be(0m);
        var longer = Period(Pickup.AddDays(2));
        pricing.Recalculate(first, product, RentalType.Daily, longer);
        pricing.Recalculate(second, product, RentalType.Daily, longer);

        first.Subtotal.Should().Be(240m);
        second.Subtotal.Should().Be(322m);
    }

    [Fact]
    public void Restore_HourlyBookingPreservesAgreedRateAfterCatalogChangeWithoutLockingDailyRates()
    {
        var product = Bike();
        var item = Line(product);
        item.PricePerHour = 35m;
        item.Subtotal = 210m;
        var hourly = Period(Pickup.AddHours(3), true);
        var rental = Booking(hourly, 210m);
        rental.RentalType = RentalType.Hourly;
        var pricing = new RentalDraftPricing([OneDayRule(product, 81m)]);

        pricing.Restore(rental, [item], new Dictionary<Guid, Product> { [product.Id] = product })
            .Should().BeNull();
        pricing.Recalculate(item, product, RentalType.Hourly, hourly);
        item.Subtotal.Should().Be(210m);
        pricing.Recalculate(item, product, RentalType.Daily, Period(Pickup.AddDays(2)));
        item.Subtotal.Should().Be(322m);
    }

    [Fact]
    public void Restore_ChangedCatalogStillUsesTheExactOriginalSeasonalSumUntilManuallyRepriced()
    {
        var product = Bike();
        var item = Line(product);
        item.Quantity = 5;
        item.PricePerDay = 106.67m;
        item.Subtotal = 1600m;
        var period = Period(Pickup.AddDays(3));
        var pricing = new RentalDraftPricing([]);
        var rental = Booking(period, 1600m);
        pricing.Restore(rental, [item], new Dictionary<Guid, Product> { [product.Id] = product })
            .Should().BeNull();

        pricing.Recalculate(item, product, RentalType.Daily, period);
        item.Subtotal.Should().Be(1600m);
        item.Quantity = 2;
        pricing.Recalculate(item, product, RentalType.Daily, period);
        item.Subtotal.Should().Be(640m);
        pricing.SetRate(item, RentalType.Daily, 100m);
        pricing.Recalculate(item, product, RentalType.Daily, period);
        item.Subtotal.Should().Be(600m);
    }

    [Fact]
    public void Restore_LegacyHourlyLineUsesItsOriginalCostAndRemainsEditableAfterClearingTheRate()
    {
        var product = Bike();
        product.HourlyPrice = null;
        var item = Line(product);
        item.Quantity = 1;
        item.PricePerHour = null;
        item.Subtotal = 30m;
        var period = Period(Pickup.AddHours(2), true);
        var rental = Booking(period, 30m);
        rental.RentalType = RentalType.Hourly;
        rental.HoursRented = 2;
        var pricing = new RentalDraftPricing([]);
        pricing.Restore(rental, [item], new Dictionary<Guid, Product> { [product.Id] = product });
        item.PricePerHour.Should().Be(15m);

        pricing.SetRate(item, RentalType.Hourly, 0m);
        pricing.CanEditHourlyRate(item, product).Should().BeTrue();
        pricing.SetRate(item, RentalType.Hourly, 12m);
        pricing.Recalculate(item, product, RentalType.Hourly, period);
        item.Subtotal.Should().Be(24m);
    }

    private static Product Bike() => new() { Id = Guid.NewGuid(), DailyPrice = 80m, HourlyPrice = 20m };

    private static RentalItem Line(Product product) => new()
    {
        Id = Guid.NewGuid(), ProductId = product.Id, Quantity = 2, PricePerDay = product.DailyPrice
    };

    private static PriceRule OneDayRule(Product product, decimal price) => new()
    {
        ProductId = product.Id,
        FromDate = DateOnly.FromDateTime(Pickup.AddDays(1)),
        ToDate = DateOnly.FromDateTime(Pickup.AddDays(1)),
        Type = PriceRuleType.FixedReplace,
        Value = price
    };

    private static RentalPeriod Period(DateTime end, bool hourly = false) =>
        RentalPeriod.FromLocal(Pickup, end, hourly) is RentalPeriod period
            ? period
            : throw new InvalidOperationException("The test interval must be valid.");

    private static Rental Booking(RentalPeriod period, decimal amount) => new()
    {
        StartDateUtc = period.StartUtc, EndDateUtc = period.EndUtc, TotalAmount = amount
    };
}
