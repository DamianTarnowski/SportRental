using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SportRental.Admin.Services;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class BusinessHoursPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task OwnerCanSaveTheWeekRepeatedlyAndOnlyOwnHoursChange()
    {
        await pg.ResetDataAsync();
        Guid shop = Guid.NewGuid(), other = Guid.NewGuid();
        await using (var db = pg.CreateDbContext())
        {
            db.Tenants.AddRange(new Tenant { Id = shop, Name = "Narty" }, new Tenant { Id = other, Name = "Rowery" });
            await db.SaveChangesAsync();
        }
        var service = new BusinessHoursService(new Factory(pg), NullLogger<BusinessHoursService>.Instance);
        await service.SaveScheduleAsync(other, Week(new(8, 0), new(20, 0)));

        await service.SaveScheduleAsync(shop, Week(new(9, 0), new(17, 0)));
        await service.SaveScheduleAsync(shop, Week(new(10, 0), new(18, 30)));

        await using var check = pg.CreateDbContext();
        var days = await check.BusinessHoursDays.Where(d => d.Schedule!.TenantId == shop).ToListAsync();
        days.Should().HaveCount(7);
        days.Single(d => d.DayOfWeek == DayOfWeek.Sunday).Should().Match<BusinessHoursDay>(d => d.IsClosed && d.OpenFrom == null && d.OpenTo == null);
        days.Where(d => d.DayOfWeek != DayOfWeek.Sunday).Should().OnlyContain(d => d.OpenFrom == new TimeOnly(10, 0) && d.OpenTo == new TimeOnly(18, 30));
        (await check.BusinessHoursDays.Where(d => d.Schedule!.TenantId == other).ToListAsync())
            .Should().HaveCount(7).And.OnlyContain(d => d.IsClosed || d.OpenFrom == new TimeOnly(8, 0));
    }

    [Fact]
    public async Task OpeningTheHoursPageSuggestsAWeekButPublishesNothing()
    {
        await pg.ResetDataAsync();
        var shop = Guid.NewGuid();
        await using (var db = pg.CreateDbContext())
        {
            db.Tenants.Add(new Tenant { Id = shop, Name = "Narty" });
            await db.SaveChangesAsync();
        }

        var suggested = await new BusinessHoursService(new Factory(pg), NullLogger<BusinessHoursService>.Instance).ReadScheduleAsync(shop);

        suggested.Days.Should().HaveCount(7).And.OnlyContain(d => d.OpenFrom == new TimeOnly(8, 0) && d.OpenTo == new TimeOnly(20, 0));
        await using var check = pg.CreateDbContext();
        (await check.BusinessHoursSchedules.AnyAsync()).Should().BeFalse("strona sklepu podałaby te godziny klientom i Google jako fakt");
    }

    [Fact]
    public async Task FirstSaveWorksWithoutDefaultHours()
    {
        await pg.ResetDataAsync();
        var shop = Guid.NewGuid();
        await using (var db = pg.CreateDbContext())
        {
            db.Tenants.Add(new Tenant { Id = shop, Name = "Narty" });
            await db.SaveChangesAsync();
        }

        await new BusinessHoursService(new Factory(pg), NullLogger<BusinessHoursService>.Instance).SaveScheduleAsync(shop, Week(new(9, 0), new(17, 0)));

        await using var check = pg.CreateDbContext();
        (await check.BusinessHoursDays.CountAsync(d => d.Schedule!.TenantId == shop)).Should().Be(7);
    }

    private static IEnumerable<BusinessHoursDay> Week(TimeOnly from, TimeOnly to) => Enum.GetValues<DayOfWeek>()
        .Select(day => new BusinessHoursDay { DayOfWeek = day, IsClosed = day == DayOfWeek.Sunday, OpenFrom = from, OpenTo = to });

    private sealed class Factory(PostgresFixture pg) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => pg.CreateDbContext();
    }
}
