using System.Text;
using SportRental.Shared.Formatting;
using SportRental.Shared.Time;

namespace SportRental.Shared.Models;

public sealed record RentalCalendarFile(string FileName, byte[] Content);
public sealed record CalendarUnavailable(string Reason);
public union RentalCalendarResult(RentalCalendarFile, CalendarUnavailable);

/// <summary>One local copy of a booking, with no subscription, personal details or payment data.</summary>
public static class RentalCalendar
{
    private static readonly TimeSpan Lead = TimeSpan.FromMinutes(30);

    public static bool CanDownload(MyRentalDto rental, DateTime nowUtc) =>
        rental.Id != Guid.Empty && !rental.ReturnedAtUtc.HasValue &&
        rental.EndDateUtc > nowUtc && rental.EndDateUtc > rental.StartDateUtc &&
        rental.Status.Trim().ToLowerInvariant() is "confirmed" or "reserved" or "active" or "onrent";

    public static RentalCalendarResult Export(MyRentalDto rental, DateTime nowUtc)
    {
        if (!CanDownload(rental, nowUtc))
            return new CalendarUnavailable("Ten wynajem nie ma już aktywnego terminu do pobrania.");

        var title = string.IsNullOrWhiteSpace(rental.TenantName) ? "RentSpot" : rental.TenantName.Trim();
        var address = rental.PickupAddress?.Trim() ?? "";
        var city = rental.PickupCity?.Trim() ?? "";
        if (city.Length > 0 && !address.Contains(city, StringComparison.OrdinalIgnoreCase))
            address = address.Length > 0 ? $"{address}, {city}" : city;

        var pickup = PolishRentalTime.FromUtc(rental.StartDateUtc);
        var dropoff = PolishRentalTime.FromUtc(rental.EndDateUtc);
        var description = $"Odbiór {pickup:dd.MM.yyyy, HH:mm}\nZwrot {dropoff:dd.MM.yyyy, HH:mm}\nCzas polski";
        if (rental.Items.Count > 0)
            description += "\n" + string.Join(", ", rental.Items.Select(item => $"{item.ProductName} × {item.Quantity}"));

        var calendar = new StringBuilder();
        void Line(string line) => CalendarText.AppendLine(calendar, line);
        void Reminder(string trigger, string name)
        {
            Line("BEGIN:VALARM");
            Line("ACTION:DISPLAY");
            Line(trigger);
            Line($"DESCRIPTION:{CalendarText.Escape($"{name} sprzętu · {title}")}");
            Line("END:VALARM");
        }

        Line("BEGIN:VCALENDAR");
        Line("PRODID:-//RentSpot//Rental//PL");
        Line("VERSION:2.0");
        Line("CALSCALE:GREGORIAN");
        Line("BEGIN:VEVENT");
        Line($"UID:booking-{rental.Id:D}@rentspot.pl");
        Line($"DTSTAMP:{CalendarText.Timestamp(nowUtc)}");
        Line($"DTSTART:{CalendarText.Timestamp(rental.StartDateUtc)}");
        Line($"DTEND:{CalendarText.Timestamp(rental.EndDateUtc)}");
        Line($"SUMMARY:{CalendarText.Escape($"Wynajem sprzętu · {title}")}");
        if (address.Length > 0)
            Line($"LOCATION:{CalendarText.Escape(address)}");
        Line($"DESCRIPTION:{CalendarText.Escape(description)}");
        Line("STATUS:CONFIRMED");
        Line("CLASS:PRIVATE");
        Line("TRANSP:TRANSPARENT");
        if (!rental.IssuedAtUtc.HasValue && rental.Status.Trim().ToLowerInvariant() is "confirmed" or "reserved" &&
            rental.StartDateUtc - nowUtc > Lead)
            Reminder("TRIGGER:-PT30M", "Odbiór");
        if (rental.EndDateUtc - nowUtc > Lead)
            Reminder("TRIGGER;RELATED=END:-PT30M", "Zwrot");
        Line("END:VEVENT");
        Line("END:VCALENDAR");

        return new RentalCalendarFile($"RentSpot-{pickup:yyyyMMdd}-{rental.Id:N}.ics",
            Encoding.UTF8.GetBytes(calendar.ToString()));
    }
}
