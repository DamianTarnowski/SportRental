using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SportRental.Admin.Services.Chat;
using SportRental.Admin.Services.Dashboard;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Services.Search;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class CurrentStockPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task CurrentStock_CountsIssuedUnitsOnceAndKeepsLateEquipmentOutUntilReturned()
    {
        await pg.ResetDataAsync();
        var now = DateTime.UtcNow;
        var tenant = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var bike = Equipment(tenant, "BIKE", now);
        bike.AvailableQuantity = 5;
        bike.HowManyRented = 2;
        var kayak = Equipment(tenant, "KAYAK", now);
        var board = Equipment(tenant, "SUP", now);
        var down = Equipment(tenant, "SERVICE", now);
        down.IsActive = false;
        var foreign = Equipment(Guid.NewGuid(), "BIKE", now);

        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            seed.Tenants.AddRange(new Tenant { Id = tenant, Name = "Sklep" }, new Tenant { Id = foreign.TenantId, Name = "Drugi sklep" });
            seed.Customers.Add(new Customer { Id = customer, TenantId = tenant, FullName = "Klient testowy" });
            seed.Products.AddRange(bike, kayak, board, down, foreign);
            Rental Booking(Product product, int qty, bool issued, DateTime end) => new()
            {
                Id = Guid.NewGuid(), TenantId = tenant, CustomerId = customer,
                StartDateUtc = now.AddDays(-2), EndDateUtc = end,
                Status = issued ? RentalStatus.Active : RentalStatus.Pending,
                IssuedAtUtc = issued ? now.AddDays(-2) : null,
                Items = [new RentalItem { Id = Guid.NewGuid(), ProductId = product.Id, Quantity = qty }]
            };
            seed.Rentals.AddRange(
                Booking(bike, 2, true, now.AddMinutes(-45)),
                Booking(bike, 1, false, now.AddHours(1)),
                Booking(kayak, 1, true, now.AddMinutes(-10)),
                Booking(board, 1, false, now));
            ReservationHold Hold(Product product, DateTime start, DateTime expires) => new()
            {
                Id = Guid.NewGuid(), TenantId = tenant, ProductId = product.Id, Quantity = 1,
                StartDateUtc = start, EndDateUtc = now.AddHours(2), ExpiresAtUtc = expires
            };
            seed.ReservationHolds.AddRange(
                Hold(bike, now.AddMinutes(-1), now.AddMinutes(10)),
                Hold(bike, now.AddMinutes(-1), now),
                Hold(board, now.AddHours(1), now.AddMinutes(10)));
            await seed.SaveChangesAsync();
        }

        await using var db = pg.CreateDbContext();
        db.RequireTenant(tenant);
        var available = await new PartnerProductQuery { AvailableOnly = true }.ReadAsync(db, tenant, 1, now);
        available.Products.Select(p => p.Id).Should().BeEquivalentTo([bike.Id, board.Id]);
        available.Stock[bike.Id].Should().Be(new PartnerProductStock(1, 2, 2));
        available.Stock[board.Id].Should().Be(new PartnerProductStock(1, 0, 0));
        var onHire = await new PartnerProductQuery { ShowAvailable = false }.ReadAsync(db, tenant, 1, now);
        onHire.Products.Select(p => p.Id).Should().BeEquivalentTo([bike.Id, kayak.Id]);
        onHire.Stock[kayak.Id].Free.Should().Be(0);
        var service = await new PartnerProductQuery { ServiceOnly = true }.ReadAsync(db, tenant, 1, now);
        service.Products.Should().ContainSingle().Which.Id.Should().Be(down.Id);
        service.Stock[down.Id].Free.Should().Be(0);

        var metrics = await new DashboardMetricsService(new Factory(pg)).GetAsync(tenant);
        metrics.AvailableProducts.Should().Be(available.Total);
        metrics.OverdueReturns.Should().Be(2);
        var tools = new ReadToolService(new Factory(pg), NullLogger<ReadToolService>.Instance);
        using var status = JsonDocument.Parse(await tools.GetProductStatusAsync(tenant, "bike"));
        var answer = status.RootElement.GetProperty("products")[0];
        answer.GetProperty("availableQuantity").GetInt32().Should().Be(1);
        answer.GetProperty("totalQuantity").GetInt32().Should().Be(5);
        answer.GetProperty("issuedQuantity").GetInt32().Should().Be(2);
        answer.GetProperty("reservedQuantity").GetInt32().Should().Be(2);
        answer.GetProperty("inPeriod").ValueKind.Should().Be(JsonValueKind.Null, "bez terminu asystent nie zgaduje, na kiedy jest pytanie");

        // Za tydzień nikt nie ma roweru, a dziś większość sztuk jest zajęta. Właściciel pyta o termin, nie o teraz.
        var day = PolishRentalTime.TodayLocal.AddDays(7);
        using var later = JsonDocument.Parse(await tools.GetProductStatusAsync(
            tenant, "bike", pickup: RentalPeriod.Format(day.AddHours(9)), returnAt: RentalPeriod.Format(day.AddHours(13))));
        var free = later.RootElement.GetProperty("products")[0].GetProperty("inPeriod");
        free.GetProperty("freeUnits").GetInt32().Should().Be(5);
        free.GetProperty("priceByDay").GetDecimal().Should().Be(bike.DailyPrice);
        later.RootElement.GetProperty("period").GetProperty("hours").GetInt32().Should().Be(4);
        later.RootElement.GetProperty("period").GetProperty("shopClosed").ValueKind.Should().Be(JsonValueKind.Null);
        using var wrong = JsonDocument.Parse(await tools.GetProductStatusAsync(tenant, "bike", pickup: "jutro", returnAt: "pojutrze"));
        wrong.RootElement.GetProperty("error").GetString().Should().Contain("RRRR-MM-DDTGG:MM");
        using var past = JsonDocument.Parse(await tools.GetProductStatusAsync(tenant, "bike", pickup: "2020-01-01T09:00", returnAt: "2020-01-01T13:00"));
        past.RootElement.GetProperty("error").GetString().Should().Contain("już minął");
    }

    [Fact]
    public async Task PartnerSearch_FindsTheOldestProductAcrossTheWholeCatalogAndPaginatesAfterFiltering()
    {
        await pg.ResetDataAsync();
        var tenant = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var oldest = Equipment(tenant, "OLD%_SKI", now.AddYears(-1));
        oldest.Category = " Narty ";
        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            seed.Tenants.Add(new Tenant { Id = tenant, Name = "Wypożyczalnia" });
            seed.Products.Add(oldest);
            seed.Products.AddRange(Enumerable.Range(1, 502).Select(i => Equipment(tenant, $"SKU{i}", now)));
            await seed.SaveChangesAsync();
        }

        await using var db = pg.CreateDbContext();
        db.RequireTenant(tenant);
        var query = new PartnerProductQuery();
        var first = await query.ReadAsync(db, tenant, 1, now);
        first.Total.Should().Be(503);
        first.Products.Should().HaveCount(PartnerProductPage.Size).And.NotContain(p => p.Id == oldest.Id);
        first.Categories.Should().BeEquivalentTo(["Narty", "Rowery"]);
        var matching = await (query with { Search = "%_", Categories = ["narty"] }).ReadAsync(db, tenant, 100, now);
        matching.Page.Should().Be(1);
        matching.Total.Should().Be(1);
        matching.Products.Single().Id.Should().Be(oldest.Id);
        var highlighted = await (query with { Highlight = oldest.Id }).ReadAsync(db, tenant, 1, now);
        highlighted.Products[0].Id.Should().Be(oldest.Id);
        var last = await query.ReadAsync(db, tenant, first.Pages, now);
        last.Products[^1].Id.Should().Be(oldest.Id);
    }

    [Fact]
    public async Task DashboardActivity_UsesOneWarsawDayAndNeverListsReturnedEquipmentAsUpcomingOrActive()
    {
        await pg.ResetDataAsync();
        var tenant = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var now = new DateTime(2026, 3, 29, 10, 0, 0, DateTimeKind.Utc);
        var localToday = new DateTime(2026, 3, 29);
        var startUtc = PolishTimeZone.ToUtc(localToday);
        var endUtc = PolishTimeZone.ToUtc(localToday.AddDays(1));
        (endUtc - startUtc).TotalHours.Should().Be(23);

        Rental Booking(DateTime start, DateTime end, RentalStatus status) => new()
        {
            Id = Guid.NewGuid(), TenantId = tenant, CustomerId = customer, TotalAmount = 100m,
            StartDateUtc = start, EndDateUtc = end, Status = status, CreatedAtUtc = start.AddDays(-1)
        };
        var active = Booking(startUtc, endUtc.AddMinutes(-1), RentalStatus.Active);
        active.IssuedAtUtc = startUtc;
        var completed = Booking(startUtc.AddMinutes(30), endUtc.AddMinutes(-2), RentalStatus.Completed);
        completed.IssuedAtUtc = startUtc.AddMinutes(30);
        completed.ReturnedAtUtc = now.AddHours(-1);
        var later = Booking(endUtc, endUtc.AddDays(1), RentalStatus.Confirmed);
        var overdue = Booking(startUtc.AddDays(-1), now.AddMinutes(-1), RentalStatus.Active);
        overdue.IssuedAtUtc = overdue.StartDateUtc;

        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            seed.Tenants.Add(new Tenant { Id = tenant, Name = "Sklep" });
            seed.Customers.Add(new Customer { Id = customer, TenantId = tenant, FullName = "Jan Testowy" });
            seed.Rentals.AddRange(active, completed, later, overdue,
                Booking(startUtc, endUtc, RentalStatus.Cancelled), Booking(startUtc, endUtc, RentalStatus.Draft));
            await seed.SaveChangesAsync();
        }

        await using var db = pg.CreateDbContext();
        db.RequireTenant(tenant);
        var data = await DashboardActivity.ReadAsync(db, now);
        data.ActiveNow.Should().ContainSingle().Which.Id.Should().Be(active.Id);
        data.UpcomingReturns.Select(r => r.Id).Should().Equal(active.Id, later.Id);
        data.Week.Should().HaveCount(7);
        data.Week[^1].Should().Be(new DailyBookings(localToday, 2));
        data.Week[^2].Count.Should().Be(1);

        var clock = new FixedClock(now);
        var service = new DashboardMetricsService(new Factory(pg), clock);
        var metrics = await service.GetAtAsync(tenant, now);
        (await service.GetAsync(tenant)).Should().Be(metrics);
        (await service.GetTodayTimelineAsync(tenant)).Should().Equal(await service.GetTimelineAtAsync(tenant, now));
        new FixedClock(startUtc.AddTicks(-1)).WarsawToday.Should().Be(localToday.AddDays(-1));
        new FixedClock(startUtc).WarsawToday.Should().Be(localToday);
        new FixedClock(endUtc).WarsawToday.Should().Be(localToday.AddDays(1));
        metrics.ActiveRentals.Should().Be(1);
        metrics.PendingReturns.Should().Be(2);
        metrics.OverdueReturns.Should().Be(1);
        var view = new RentalListQuery(RentalView.Parse(null, "active"));
        var result = await view.ReadAsync(db, 1, now);
        result.MeasuredAtUtc.Should().Be(now);
        result.Rows.Select(r => r.Id).Should().Equal(data.ActiveNow.Select(r => r.Id));
    }

    private static Product Equipment(Guid tenant, string sku, DateTime createdUtc) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenant, Name = $"Sprzęt {sku}", Sku = sku, DailyPrice = 80m,
        Category = "Rowery", AvailableQuantity = 1, CreatedAtUtc = createdUtc
    };

    private sealed class FixedClock(DateTime nowUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(nowUtc);
    }

    private sealed class Factory(PostgresFixture fixture) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => fixture.CreateUnscopedDbContext();
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
