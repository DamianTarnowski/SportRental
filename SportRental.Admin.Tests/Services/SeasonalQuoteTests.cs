using FluentAssertions;
using SportRental.Admin.Services;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Services;

public sealed class SeasonalQuoteTests
{
    private static readonly DateOnly Start = new(2026, 12, 27);
    private static readonly DateTime Imported = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Quote_MatchesAnIndependentDailyCalculationForOverlappingRatesAndGaps()
    {
        var random = new Random(7431);
        for (var sample = 0; sample < 250; sample++)
        {
            var days = random.Next(1, 366);
            var units = random.Next(1, 12);
            var price = random.Next(1, 50_000) / 100m;
            var rules = Enumerable.Range(1, random.Next(0, 28)).Select(i =>
            {
                var from = Start.AddDays(random.Next(-31, days + 31));
                return new PriceRule
                {
                    Id = new Guid(i, 0, 0, new byte[8]),
                    FromDate = from,
                    ToDate = from.AddDays(random.Next(-2, 72)),
                    Priority = random.Next(-3, 5),
                    CreatedAtUtc = Imported.AddMinutes(random.Next(0, 4)),
                    IsActive = random.Next(5) != 0,
                    Type = (PriceRuleType)random.Next(3),
                    Value = random.Next(-200, 300) / 100m
                };
            }).ToArray();
            var expected = ReferenceSum(price, days, rules);
            var quote = PriceCalculator.QuoteDaily(price, units, Start, days, rules);
            quote.Subtotal.Should().Be(expected * units, $"sample {sample}");
            quote.EffectivePerDay.Should().Be(Math.Round(expected / days, 2, MidpointRounding.AwayFromZero));
        }
    }

    [Fact]
    public void Quote_RestoresAnOverriddenRuleAndUsesStableTieBreaksForOneOrManyDays()
    {
        var baseRule = Rule(1, 0, 6, 90m, int.MinValue);
        var lowerId = Rule(2, 2, 4, 150m, int.MaxValue);
        var higherId = Rule(3, 2, 4, 125m, int.MaxValue);
        var newest = Rule(4, 3, 3, 180m, int.MaxValue);
        newest.CreatedAtUtc = Imported.AddMinutes(1);
        PriceRule[] rules = [higherId, newest, lowerId, baseRule];
        PriceCalculator.CalculateDailySubtotal(80m, 1, Start, 8, rules)
            .Should().Be(4 * 90m + 2 * 150m + 180m + 80m);
        PriceCalculator.CalculateDailySubtotal(80m, 1, Start.AddDays(2), 1, rules).Should().Be(150m);
        PriceCalculator.CalculateDailySubtotal(80m, 1, Start.AddDays(2), 1, rules.Reverse()).Should().Be(150m);
    }

    [Fact]
    public void Quote_CoversTheFullDateOnlyRangeIncludingItsFinalDayWithoutCalendarOverflow()
    {
        var days = DateOnly.MaxValue.DayNumber + 1;
        var lastDay = Rule(1, 0, 0, 20m, 1);
        lastDay.FromDate = lastDay.ToDate = DateOnly.MaxValue;
        var quote = PriceCalculator.QuoteDaily(10m, 2, DateOnly.MinValue, days, [lastDay]);
        quote.Subtotal.Should().Be((10m * (days - 1) + 20m) * 2);
        PriceCalculator.CalculateDailySubtotal(10m, 2, DateOnly.MinValue, days, []).Should().Be(20m * days);
    }

    [Fact]
    public void Quote_EnumeratesTheTariffOnceWithoutMultiplyingBackTheRoundedAverage()
    {
        var reads = 0;
        IEnumerable<PriceRule> Tariff()
        {
            reads++;
            yield return Rule(1, 0, 0, 80.01m, 1);
        }
        var quote = PriceCalculator.QuoteDaily(80m, 5, Start, 3, Tariff());
        reads.Should().Be(1);
        quote.EffectivePerDay.Should().Be(80m);
        quote.Subtotal.Should().Be(1200.05m);
    }

    private static PriceRule Rule(int key, int from, int to, decimal amount, int priority) => new()
    {
        Id = new Guid(key, 0, 0, new byte[8]),
        FromDate = Start.AddDays(from), ToDate = Start.AddDays(to),
        Type = PriceRuleType.FixedReplace, Value = amount, Priority = priority, CreatedAtUtc = Imported
    };

    private static decimal ReferenceSum(decimal price, int days, IReadOnlyList<PriceRule> rules)
    {
        decimal sum = 0;
        for (int offset = 0; offset < days; offset++)
        {
            var day = Start.AddDays(offset);
            var winner = rules.Where(r => r.IsActive && r.FromDate <= day && day <= r.ToDate)
                .OrderByDescending(r => r.Priority).ThenByDescending(r => r.CreatedAtUtc)
                .ThenBy(r => r.Id).FirstOrDefault();
            var rate = winner?.Type switch
            {
                PriceRuleType.FixedAdd => price + winner.Value,
                PriceRuleType.FixedReplace => winner.Value,
                PriceRuleType.Multiplier => price * winner.Value,
                _ => price
            };
            sum += Math.Max(0m, Math.Round(rate, 2, MidpointRounding.AwayFromZero));
        }
        return sum;
    }
}
