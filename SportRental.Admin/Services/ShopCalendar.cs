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

        if (!schedules.TryGetValue(tenantId, out var schedule) || schedule.Days.Count == 0)
            return time >= new TimeOnly(8, 0) && time < new TimeOnly(20, 0);

        var day = schedule.Days.FirstOrDefault(d => d.DayOfWeek == local.DayOfWeek);
        return day is { IsClosed: false, OpenFrom: { } from, OpenTo: { } to } && time >= from && time < to;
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
