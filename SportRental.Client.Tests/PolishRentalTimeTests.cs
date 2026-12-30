using AwesomeAssertions;
using SportRental.Shared.Time;

namespace SportRental.Client.Tests;

public class PolishRentalTimeTests
{
    [Fact]
    public void Period_UsesElapsedHoursAcrossMidnightAndBothWarsawClockChanges()
    {
        var overnight = RentalPeriod.FromLocal(new DateTime(2026, 8, 1, 23, 45, 0),
            new DateTime(2026, 8, 2, 1, 15, 0), hourly: true);
        Assert.True(overnight is RentalPeriod { Hours: 2, Days: 1 });
        var spring = RentalPeriod.ByHours(new DateTime(2026, 3, 29, 1, 30, 0), 2);
        Assert.True(spring is RentalPeriod { Hours: 2, ReturnLocal: { Hour: 4, Minute: 30 } });
        var autumn = RentalPeriod.ByHours(new DateTime(2026, 10, 25, 1, 30, 0), 3);
        Assert.True(autumn is RentalPeriod { Hours: 3, ReturnLocal: { Hour: 3, Minute: 30 } });
        var day = RentalPeriod.FromLocal(new DateTime(2026, 10, 24, 10, 0, 0),
            new DateTime(2026, 10, 25, 10, 0, 0));
        Assert.True(day is RentalPeriod { Hours: 25, Days: 1 });
    }

    [Fact]
    public void Period_RejectsInvalidAndUnrepresentableReturnTimes()
    {
        var pickup = new DateTime(2026, 10, 25, 1, 30, 0);
        Assert.True(RentalPeriod.ByHours(pickup, 1) is RentalPeriodError);
        Assert.True(RentalPeriod.ByHours(pickup, 2) is RentalPeriod { Hours: 2 });
        Assert.True(RentalPeriod.ByHours(pickup, 0) is RentalPeriodError);
        Assert.True(RentalPeriod.ByHours(pickup, 25) is RentalPeriodError);
        Assert.True(RentalPeriod.FromLocal(pickup, pickup) is RentalPeriodError);
        Assert.True(RentalPeriod.FromLocal(pickup, pickup.AddDays(1), hourly: true) is RentalPeriodError);
        Assert.True(RentalPeriod.FromLocal(null, pickup) is RentalPeriodError);
        Assert.True(RentalPeriod.FromLocal(new DateTime(2026, 3, 29, 2, 30, 0), pickup) is RentalPeriodError);
    }

    [Fact]
    public void Period_BookingAcceptsOnlyPlannableLocalDatesAndRoundTripsLinks()
    {
        var now = new DateTime(2026, 7, 1, 7, 0, 0, DateTimeKind.Utc);
        var pickup = new DateTime(2026, 7, 1, 9, 2, 0);
        RentalPeriod.Format(pickup).Should().Be("2026-07-01T09:02");
        RentalPeriod.Parse(RentalPeriod.Format(pickup)).Should().Be(pickup);
        RentalPeriod.ParseInput("2026-07-01T09:02:00").Should().Be(pickup);
        RentalPeriod.ParseInput("2026-07-01T09:02:15").Should().BeNull();
        RentalPeriod.Parse("2026-07-01T09:02:00").Should().BeNull();
        RentalPeriod.Parse("2026-07-01T09:02Z").Should().BeNull();
        RentalPeriod.Parse("2026-02-29T09:02").Should().BeNull();
        Assert.True(RentalPeriod.ForBooking(pickup, pickup.AddDays(365), now) is RentalPeriod);
        Assert.True(RentalPeriod.ForBooking(pickup, pickup.AddDays(366), now) is RentalPeriodError);
        Assert.True(RentalPeriod.ForBooking(pickup.AddMinutes(-1), pickup.AddDays(1), now) is RentalPeriodError);
    }

    [Theory]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Utc)]
    public void ToUtc_TreatsDatetimeLocalFieldsAsWarsawTime_RegardlessOfKind(DateTimeKind kind)
    {
        var selectedWallClock = new DateTime(2026, 8, 1, 12, 0, 0, kind);

        var utc = PolishRentalTime.ToUtc(selectedWallClock);

        utc.Should().Be(new DateTime(2026, 8, 1, 10, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void ToUtc_UsesWinterOffset()
    {
        var selectedWallClock = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Unspecified);

        PolishRentalTime.ToUtc(selectedWallClock)
            .Should().Be(new DateTime(2026, 1, 15, 11, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void TryToUtc_RejectsNonexistentSpringDstHour()
    {
        var selectedWallClock = new DateTime(2026, 3, 29, 2, 30, 0, DateTimeKind.Unspecified);

        PolishRentalTime.TryToUtc(selectedWallClock, out _).Should().BeFalse();
    }

    [Fact]
    public void ToUtc_AmbiguousAutumnHour_UsesLaterStandardTimeOccurrence()
    {
        var selectedWallClock = new DateTime(2026, 10, 25, 2, 30, 0, DateTimeKind.Unspecified);

        PolishRentalTime.ToUtc(selectedWallClock)
            .Should().Be(new DateTime(2026, 10, 25, 1, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void IsStartSafelyInFuture_RequiresFullLeadTime()
    {
        var now = new DateTime(2026, 7, 10, 10, 0, 0, DateTimeKind.Utc);

        PolishRentalTime.IsStartSafelyInFuture(now.AddMinutes(1).AddSeconds(59), now)
            .Should().BeFalse();
        PolishRentalTime.IsStartSafelyInFuture(now.AddMinutes(2), now)
            .Should().BeTrue();
    }

    [Fact]
    public void EarliestStartLocal_RoundsUpToMinuteAfterLeadTime()
    {
        var now = new DateTime(2026, 7, 10, 10, 0, 45, DateTimeKind.Utc);

        PolishRentalTime.EarliestStartLocal(now)
            .Should().Be(new DateTime(2026, 7, 10, 12, 3, 0, DateTimeKind.Unspecified));
    }

    [Fact]
    public void CalculateBillableDays_AutumnDstFallback_CountsOnePolishDayInsteadOfTwo()
    {
        // Sobota 2026-10-24 10:00 CEST (08:00 UTC) -> Niedziela 2026-10-25 10:00 CET (09:00 UTC) = 25h w UTC, ale dokładnie 1 doba w Polsce
        var startUtc = new DateTime(2026, 10, 24, 8, 0, 0, DateTimeKind.Utc);
        var endUtc = new DateTime(2026, 10, 25, 9, 0, 0, DateTimeKind.Utc);

        (endUtc - startUtc).TotalHours.Should().Be(25.0);
        PolishRentalTime.CalculateBillableDays(startUtc, endUtc).Should().Be(1);
    }
}
