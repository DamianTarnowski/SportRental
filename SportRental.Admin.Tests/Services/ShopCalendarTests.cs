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
