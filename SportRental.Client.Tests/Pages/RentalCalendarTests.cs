using System.Text;
using Bunit;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using SportRental.Client.Components;
using SportRental.Shared.Formatting;
using SportRental.Shared.Models;

namespace SportRental.Client.Tests.Pages;

public sealed class RentalCalendarTests : AsyncBunitContext
{
    private static readonly DateTime Now = new(2027, 3, 26, 13, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void ConfirmedBooking_ExportsTheOriginalInstantsAndTwoRemindersAcrossTheClockChange()
    {
        var rental = Booking();
        var result = RentalCalendar.Export(rental, Now);
        var file = result is RentalCalendarFile ready ? ready : throw new InvalidOperationException();
        file.FileName.Should().Be($"RentSpot-20270327-{rental.Id:N}.ics");
        var raw = new UTF8Encoding(false, true).GetString(file.Content);
        raw.Should().StartWith("BEGIN:VCALENDAR\r\n").And.EndWith("END:VCALENDAR\r\n");
        raw.Split("\r\n").Should().OnlyContain(line => Encoding.UTF8.GetByteCount(line) <= 75);
        var ics = raw.Replace("\r\n ", "");
        ics.Should().Contain("UID:booking-" + rental.Id.ToString("D") + "@rentspot.pl");
        ics.Should().Contain("DTSTART:20270327T080000Z").And.Contain("DTEND:20270328T070000Z");
        ics.Should().Contain("Odbiór 27.03.2027\\, 09:00\\nZwrot 28.03.2027\\, 09:00");
        ics.Should().Contain("LOCATION:Górska 8\\, Łódź");
        ics.Should().Contain("TRIGGER:-PT30M").And.Contain("TRIGGER;RELATED=END:-PT30M");
        ics.Should().Contain("Narty\\; Pro\\, 165 × 2");
        ics.Should().NotContain(rental.CustomerName).And.NotContain(rental.IssueNotes!)
            .And.NotContain(rental.PublicContractUrl!).And.NotContain(rental.AppliedVoucherCode!);
    }

    [Fact]
    public void FoldedLines_RoundTripAtRuneBoundariesAndAfterEscapingNewlines()
    {
        var original = "SUMMARY:" + new string('x', 65) + "🏔️" + string.Concat(Enumerable.Repeat("Wyciąg Łężyca ", 20));
        var sb = new StringBuilder();
        CalendarText.AppendLine(sb, original);
        var text = sb.ToString();
        text.Split("\r\n").Should().OnlyContain(line => Encoding.UTF8.GetByteCount(line) <= 75);
        text.Replace("\r\n ", "").Should().Be(original + "\r\n");
        CalendarText.Escape("A\r\nB\nC\rD\\;").Should().Be("A\\nB\\nC\\nD\\\\\\;");
    }

    [Fact]
    public void IssuedEquipment_OnlyIncludesFutureReturnNotifications()
    {
        var rental = Booking();
        rental.IssuedAtUtc = Now;
        var issued = RentalCalendar.Export(rental, Now);
        var file = issued is RentalCalendarFile ready ? ready : throw new InvalidOperationException();
        Encoding.UTF8.GetString(file.Content).Should().NotContain("TRIGGER:-PT30M")
            .And.Contain("TRIGGER;RELATED=END:-PT30M");
        var almostDue = RentalCalendar.Export(rental, rental.EndDateUtc.AddMinutes(-20));
        var late = almostDue is RentalCalendarFile last ? last : throw new InvalidOperationException();
        Encoding.UTF8.GetString(late.Content).Should().NotContain("BEGIN:VALARM");
    }

    [Fact]
    public void InactiveOrInvalidBookings_DoNotOfferAnOutdatedCalendarEvent()
    {
        var rental = Booking();
        foreach (var status in new[] { "Pending", "Draft", "Completed", "Cancelled", "Returned", "Unknown" })
        {
            rental.Status = status;
            Assert.True(RentalCalendar.Export(rental, Now) is CalendarUnavailable);
        }
        rental.Status = "Active";
        Assert.True(RentalCalendar.Export(rental, rental.EndDateUtc) is CalendarUnavailable);
        rental.ReturnedAtUtc = Now;
        Assert.True(RentalCalendar.Export(rental, Now) is CalendarUnavailable);
        rental.ReturnedAtUtc = null;
        rental.EndDateUtc = rental.StartDateUtc;
        Assert.True(RentalCalendar.Export(rental, Now) is CalendarUnavailable);
    }

    [Fact]
    public async Task CalendarButton_RequestsOneDownloadWithTheCorrectMediaType()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        var rental = Booking();
        rental.StartDateUtc = DateTime.UtcNow.AddDays(1);
        rental.EndDateUtc = rental.StartDateUtc.AddHours(4);
        var component = Render<RentalCalendarButton>(p => p.Add(x => x.Rental, rental));
        await component.Find("button").ClickAsync();

        var call = JSInterop.Invocations.Single(i => i.Identifier == "downloadFileFromStream");
        call.Arguments[0].Should().BeOfType<string>().Which.Should().EndWith(".ics");
        call.Arguments[1].Should().Be("text/calendar;charset=utf-8");
        component.FindAll("[role=alert]").Should().BeEmpty();
        component.Find("button").HasAttribute("disabled").Should().BeFalse();
    }

    private static MyRentalDto Booking() => new()
    {
        Id = Guid.NewGuid(), TenantName = "Przystań pod Tatrami", PickupAddress = "Górska 8", PickupCity = "Łódź",
        CustomerName = "Jan Testowy", IssueNotes = "Notatka wewnętrzna", AppliedVoucherCode = "VCH-000-TEST",
        PublicContractUrl = "/c/example", Status = "Confirmed",
        StartDateUtc = new DateTime(2027, 3, 27, 8, 0, 0, DateTimeKind.Utc),
        EndDateUtc = new DateTime(2027, 3, 28, 7, 0, 0, DateTimeKind.Utc),
        Items = [new MyRentalItemDto { ProductName = "Narty; Pro, 165", Quantity = 2 }]
    };
}
