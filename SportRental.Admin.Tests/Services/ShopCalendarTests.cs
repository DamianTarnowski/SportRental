using AwesomeAssertions;
using SportRental.Admin.Services;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Tests.Services;

public sealed class ShopCalendarTests
{
    [Fact]
    public void NextWindow_PreservesLocalTimesAndDoesNotChangeHourlyDurationAtDst()
    {
        var before = new DateTime(2027, 3, 25, 0, 0, 0, DateTimeKind.Utc);
        static RentalPeriod Shift(int from, int to) => RentalPeriod.FromLocal(
            new DateTime(2027, 3, 27, from, 0, 0), new DateTime(2027, 3, 27, to, 0, 0)) is RentalPeriod p
            ? p : throw new InvalidOperationException();
        var crossing = Shift(1, 4);
        var daily = NextRentalWindow.Candidates(crossing, false, before).First();
        daily.PickupLocal.Should().Be(new DateTime(2027, 3, 28, 1, 0, 0));
        daily.ReturnLocal.Should().Be(new DateTime(2027, 3, 28, 4, 0, 0));
        var hourly = NextRentalWindow.Candidates(crossing, true, before).ToList();
        hourly.Should().HaveCount(13);
        hourly.First().PickupLocal.Should().Be(new DateTime(2027, 3, 29, 1, 0, 0));
        hourly.Should().OnlyContain(p => p.Hours == 3 && p.PickupLocal.Hour == 1 && p.ReturnLocal.Hour == 4);
        NextRentalWindow.Candidates(Shift(2, 5), false, before).First().PickupLocal.Day.Should().Be(29);

        var autumn = RentalPeriod.FromLocal(new DateTime(2027, 10, 30, 1, 0, 0),
            new DateTime(2027, 10, 30, 4, 0, 0)) is RentalPeriod fall ? fall : throw new InvalidOperationException();
        NextRentalWindow.Candidates(autumn, false, before).First().Hours.Should().Be(4);
        var firstHourly = NextRentalWindow.Candidates(autumn, true, before).First();
        firstHourly.PickupLocal.Should().Be(new DateTime(2027, 11, 1, 1, 0, 0));
        firstHourly.Hours.Should().Be(3);
    }

    [Theory]
    [InlineData(null, "2027-01-02T09:00", "2027-01-03T17:00")]                              // bez godzin sklepu termin jak dotąd
    [InlineData("1-6 08:00-20:00", "2027-01-02T09:00", "2027-01-02T17:00")]                 // niedziela zamknięta: zwrot w sobotę
    [InlineData("1-5 09:00-17:00;6-6 09:00-11:00", "2027-01-02T09:00", "2027-01-04T16:00")] // krótka sobota: zwrot w poniedziałek
    [InlineData("1-5 10:00-18:00", "2027-01-04T10:00", "2027-01-05T17:00")]                 // weekend zamknięty
    [InlineData("3-3 09:00-17:00", "2027-01-13T09:00", "2027-01-13T16:00")]                 // święto w jedyny dzień otwarcia
    [InlineData("6-6 15:00-21:00", "2027-01-02T15:00", "2027-01-02T20:00")]                 // tylko sobotnie popołudnia
    [InlineData("3-3 10:00-12:30", "2027-01-13T10:00", "2027-01-13T11:30")]                 // jeden krótki dzień w całym oknie
    public void FirstPeriodFallsWhenTheShopCanHandOverAndTakeBack(string? hours, string pickup, string dropoff)
    {
        var shop = Guid.NewGuid();
        var schedule = new BusinessHoursSchedule { TenantId = shop };
        foreach (var part in hours?.Split(';') ?? [])
        {
            for (var day = part[0] - '0'; day <= part[2] - '0'; day++)
                schedule.Days.Add(new() { DayOfWeek = (DayOfWeek)(day % 7), OpenFrom = TimeOnly.Parse(part[4..9]), OpenTo = TimeOnly.Parse(part[10..15]) });
        }
        var holiday = new DateOnly(2027, 1, 6);
        var calendar = new ShopCalendar(hours is null ? [] : new() { [shop] = schedule },
            new() { [(shop, holiday)] = new BusinessHoursException { TenantId = shop, Date = holiday, IsClosed = true } });

        var first = calendar.FirstPeriod(shop, new DateTime(2027, 1, 1))!;

        RentalPeriod.Format(first.PickupLocal).Should().Be(pickup);
        RentalPeriod.Format(first.ReturnLocal).Should().Be(dropoff);
        calendar.ClosedReason(shop, first.StartUtc, first.EndUtc).Should().BeNull();
    }

    [Fact]
    public void ClosedShopGetsNoSuggestion()
    {
        var shop = Guid.NewGuid();
        var schedule = new BusinessHoursSchedule { TenantId = shop, Days = [new() { DayOfWeek = DayOfWeek.Monday, IsClosed = true }] };

        new ShopCalendar(new() { [shop] = schedule }, []).FirstPeriod(shop, new DateTime(2027, 1, 1)).Should().BeNull();
    }

    [Fact]
    public void DescribeWeek_CombinesMatchingNeighborsAndKeepsClosedDaysAndBreaks()
    {
        ShopCalendar.DescribeWeek(null).Should().Be("Codziennie 08:00–20:00");
        var schedule = new BusinessHoursSchedule();
        ShopCalendar.DescribeWeek(schedule).Should().Be("Codziennie 08:00–20:00");
        foreach (var weekday in Enum.GetValues<DayOfWeek>())
        {
            schedule.Days.Add(new BusinessHoursDay
            {
                DayOfWeek = weekday, OpenFrom = new TimeOnly(9, 15), OpenTo = new TimeOnly(18, 30)
            });
        }
        ShopCalendar.DescribeWeek(schedule).Should().Be("Codziennie 09:15–18:30");
        schedule.Days.Single(d => d.DayOfWeek == DayOfWeek.Wednesday).IsClosed = true;
        schedule.Days.Single(d => d.DayOfWeek == DayOfWeek.Saturday).OpenTo = new TimeOnly(14, 0);
        schedule.Days.Remove(schedule.Days.Single(d => d.DayOfWeek == DayOfWeek.Sunday));
        ShopCalendar.DescribeWeek(schedule).Should().Be(
            "Pn–Wt 09:15–18:30 · Śr zamknięte · Cz–Pt 09:15–18:30 · Sb 09:15–14:00 · Nd zamknięte");
    }
}
