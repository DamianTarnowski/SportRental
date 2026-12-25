using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services;

/// <summary>One read of weekly schedules and one of all required dates, regardless of shop count.</summary>
internal sealed class ShopCalendar(
    Dictionary<Guid, BusinessHoursSchedule> schedules,
    Dictionary<(Guid TenantId, DateOnly Date), BusinessHoursException> exceptions)
{
    public static Task<ShopCalendar> LoadAsync(
        ApplicationDbContext db, Guid[] tenantIds, DateTime pickupUtc, DateTime returnUtc, CancellationToken ct)
    {
        var pickup = DateOnly.FromDateTime(PolishRentalTime.FromUtc(pickupUtc));
        var dropoff = DateOnly.FromDateTime(PolishRentalTime.FromUtc(returnUtc));
        return LoadDatesAsync(db, tenantIds, [pickup, dropoff], ct);
    }

    internal static async Task<ShopCalendar> LoadDatesAsync(
        ApplicationDbContext db, Guid[] tenantIds, DateOnly[] dates, CancellationToken ct)
    {
        if (db.TenantId is { } scope && tenantIds.Any(id => id != scope))
            throw new InvalidOperationException("Kontekst wypożyczalni nie odpowiada sprawdzanemu grafikowi.");
        var schedules = await db.BusinessHoursSchedules.AsNoTracking()
            .Where(s => tenantIds.Contains(s.TenantId))
            .Include(s => s.Days)
            .ToDictionaryAsync(s => s.TenantId, ct);
        var exceptions = await db.BusinessHoursExceptions.AsNoTracking()
            .Where(e => tenantIds.Contains(e.TenantId) && dates.Contains(e.Date))
            .ToDictionaryAsync(e => (e.TenantId, e.Date), ct);
        return new ShopCalendar(schedules, exceptions);
    }

    private static (TimeOnly Open, TimeOnly Close)? RegularHours(
        BusinessHoursSchedule? schedule, DayOfWeek weekday)
    {
        if (schedule is null || schedule.Days.Count == 0)
            return (new TimeOnly(8, 0), new TimeOnly(20, 0));
        var day = schedule.Days.FirstOrDefault(d => d.DayOfWeek == weekday);
        return day is { IsClosed: false, OpenFrom: { } open, OpenTo: { } close } && open < close
            ? (open, close) : null;
    }

    /// <summary>Compress only adjacent days with identical pickup and return hours.</summary>
    internal static string DescribeWeek(BusinessHoursSchedule? schedule)
    {
        string[] labels = ["Pn", "Wt", "Śr", "Cz", "Pt", "Sb", "Nd"];
        var week = Enumerable.Range(1, 7).Select(day => RegularHours(schedule, (DayOfWeek)(day % 7))).ToArray();
        List<string> ranges = [];
        for (var start = 0; start < week.Length;)
        {
            var end = start;
            while (end + 1 < week.Length && week[end + 1] == week[start])
                end++;

            var days = start == end ? labels[start] :
                start == 0 && end == 6 ? "Codziennie" : $"{labels[start]}–{labels[end]}";
            var hours = week[start] is { } time
                ? $"{time.Open:HH\\:mm}–{time.Close:HH\\:mm}" : "zamknięte";
            ranges.Add($"{days} {hours}");
            start = end + 1;
        }
        return string.Join(" · ", ranges);
    }

    public bool IsOpen(Guid tenantId, DateTime utc)
    {
        var local = PolishRentalTime.FromUtc(utc);
        var time = TimeOnly.FromDateTime(local);
        if (exceptions.TryGetValue((tenantId, DateOnly.FromDateTime(local)), out var exception))
        {
            if (exception.IsClosed)
                return false;
            if (exception.CustomOpen is { } open && exception.CustomClose is { } close)
                return time >= open && time < close;
            return true;
        }

        var hours = RegularHours(schedules.GetValueOrDefault(tenantId), local.DayOfWeek);
        return hours is { } period && time >= period.Open && time < period.Close;
    }

    public string? ClosedReason(Guid tenantId, DateTime pickupUtc, DateTime returnUtc)
    {
        if (!IsOpen(tenantId, pickupUtc))
            return $"Wypożyczalnia jest zamknięta o godzinie odbioru ({PolishRentalTime.FromUtc(pickupUtc):dd.MM.yyyy HH:mm}).";
        if (!IsOpen(tenantId, returnUtc))
            return $"Wypożyczalnia jest zamknięta o godzinie zwrotu ({PolishRentalTime.FromUtc(returnUtc):dd.MM.yyyy HH:mm}).";
        return null;
    }
}
