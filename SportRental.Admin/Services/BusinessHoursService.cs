using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services;

/// <summary>
/// Faza 8a — godziny pracy wypożyczalni oraz wyjątki świąteczne/kalendarzowe.
/// Blokuje rezerwacje poza godzinami otwarcia chyba że admin użyje jawnego override.
/// </summary>
public interface IBusinessHoursService
{
    Task<bool> IsOpenAtAsync(Guid tenantId, DateTime utc, CancellationToken ct = default);
    Task<BusinessHoursValidationResult> ValidateRentalWindowAsync(
        Guid tenantId, DateTime startUtc, DateTime endUtc, CancellationToken ct = default);
    Task<BusinessHoursSchedule> GetOrCreateScheduleAsync(Guid tenantId, CancellationToken ct = default);
    Task SaveScheduleAsync(Guid tenantId, IEnumerable<BusinessHoursDay> days, CancellationToken ct = default);
    Task<List<BusinessHoursException>> ListExceptionsAsync(Guid tenantId, CancellationToken ct = default);
    Task<BusinessHoursException> UpsertExceptionAsync(BusinessHoursException exception, CancellationToken ct = default);
    Task DeleteExceptionAsync(Guid tenantId, Guid exceptionId, CancellationToken ct = default);
}

public sealed record BusinessHoursValidationResult(bool IsValid, string? Reason);

public sealed class BusinessHoursService : IBusinessHoursService
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly ILogger<BusinessHoursService> _logger;

    public BusinessHoursService(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        ILogger<BusinessHoursService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task<bool> IsOpenAtAsync(Guid tenantId, DateTime utc, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);
        var calendar = await ShopCalendar.LoadAsync(db, [tenantId], utc, utc, ct);
        return calendar.IsOpen(tenantId, utc);
    }

    public async Task<BusinessHoursValidationResult> ValidateRentalWindowAsync(
        Guid tenantId, DateTime startUtc, DateTime endUtc, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);
        var calendar = await ShopCalendar.LoadAsync(db, [tenantId], startUtc, endUtc, ct);
        var reason = calendar.ClosedReason(tenantId, startUtc, endUtc);
        return new BusinessHoursValidationResult(reason is null, reason);
    }

    public async Task<BusinessHoursSchedule> GetOrCreateScheduleAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var schedule = await db.BusinessHoursSchedules
            .Include(s => s.Days)
            .FirstOrDefaultAsync(s => s.TenantId == tenantId, ct);

        if (schedule != null) return schedule;

        schedule = new BusinessHoursSchedule
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
            Days = Enum.GetValues<DayOfWeek>().Select(dow => new BusinessHoursDay
            {
                Id = Guid.NewGuid(),
                DayOfWeek = dow,
                IsClosed = false,
                OpenFrom = new TimeOnly(8, 0),
                OpenTo = new TimeOnly(20, 0)
            }).ToList()
        };

        db.BusinessHoursSchedules.Add(schedule);
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Created default 8-20 schedule for tenant {TenantId}", tenantId);
        return schedule;
    }

    public async Task SaveScheduleAsync(Guid tenantId, IEnumerable<BusinessHoursDay> days, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var schedule = await db.BusinessHoursSchedules
            .Include(s => s.Days)
            .FirstOrDefaultAsync(s => s.TenantId == tenantId, ct);

        if (schedule == null)
        {
            schedule = new BusinessHoursSchedule
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                CreatedAtUtc = DateTime.UtcNow
            };
            db.BusinessHoursSchedules.Add(schedule);
        }

        foreach (var d in days)
        {
            var day = schedule.Days.FirstOrDefault(existing => existing.DayOfWeek == d.DayOfWeek);
            if (day is null)
            {
                // Dodany przez DbSet, bo dzień z nadanym Id dopisany do kolekcji EF uznałby za istniejący i próbował go zmienić.
                day = new BusinessHoursDay { Id = Guid.NewGuid(), ScheduleId = schedule.Id, DayOfWeek = d.DayOfWeek };
                db.BusinessHoursDays.Add(day);
            }
            (day.IsClosed, day.OpenFrom, day.OpenTo) = (d.IsClosed, d.IsClosed ? null : d.OpenFrom, d.IsClosed ? null : d.OpenTo);
        }
        schedule.UpdatedAtUtc = DateTime.UtcNow;

        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Saved business hours for tenant {TenantId}: {DayCount} days", tenantId, schedule.Days.Count);
    }

    public async Task<List<BusinessHoursException>> ListExceptionsAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        return await db.BusinessHoursExceptions
            .AsNoTracking()
            .Where(e => e.TenantId == tenantId)
            .OrderBy(e => e.Date)
            .ToListAsync(ct);
    }

    public async Task<BusinessHoursException> UpsertExceptionAsync(BusinessHoursException exception, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (!exception.IsClosed)
        {
            if (!exception.CustomOpen.HasValue || !exception.CustomClose.HasValue || exception.CustomOpen.Value >= exception.CustomClose.Value)
            {
                throw new ArgumentException("Dla dnia ze zmienionymi godzinami podaj zakres Od < Do.");
            }
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(exception.TenantId);

        var trimmedReason = string.IsNullOrWhiteSpace(exception.Reason)
            ? null
            : exception.Reason.Trim()[..Math.Min(exception.Reason.Trim().Length, 200)];

        var existing = await db.BusinessHoursExceptions
            .FirstOrDefaultAsync(e => e.TenantId == exception.TenantId && e.Date == exception.Date, ct);

        if (existing is null)
        {
            existing = new BusinessHoursException
            {
                Id = exception.Id == Guid.Empty ? Guid.NewGuid() : exception.Id,
                TenantId = exception.TenantId,
                Date = exception.Date,
                IsClosed = exception.IsClosed,
                CustomOpen = exception.IsClosed ? null : exception.CustomOpen,
                CustomClose = exception.IsClosed ? null : exception.CustomClose,
                Reason = trimmedReason
            };
            db.BusinessHoursExceptions.Add(existing);
        }
        else
        {
            existing.IsClosed = exception.IsClosed;
            existing.CustomOpen = exception.IsClosed ? null : exception.CustomOpen;
            existing.CustomClose = exception.IsClosed ? null : exception.CustomClose;
            existing.Reason = trimmedReason;
            db.BusinessHoursExceptions.Update(existing);
        }

        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Upserted business hours exception {Date} (closed={IsClosed}) for tenant {TenantId}",
            existing.Date, existing.IsClosed, existing.TenantId);
        return existing;
    }

    public async Task DeleteExceptionAsync(Guid tenantId, Guid exceptionId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var existing = await db.BusinessHoursExceptions
            .FirstOrDefaultAsync(e => e.TenantId == tenantId && e.Id == exceptionId, ct);
        if (existing is null)
            return;

        db.BusinessHoursExceptions.Remove(existing);
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Deleted business hours exception {ExceptionId} for tenant {TenantId}", exceptionId, tenantId);
    }

}
