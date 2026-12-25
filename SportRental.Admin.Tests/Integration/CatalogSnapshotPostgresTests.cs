using System.Data;
using System.Data.Common;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SportRental.Admin.Api;
using SportRental.Admin.Services;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class CatalogSnapshotPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task Detail_WhenTheShopRestocksMidRead_AdvertisesOneConsistentSnapshot()
    {
        await pg.ResetDataAsync();
        var shopId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var pickup = PolishRentalTime.TodayLocal.AddDays(10).AddHours(9);
        var dropoff = pickup.AddHours(5);
        await using (var seed = pg.CreateDbContext().EnableSystemCrossTenantAccess())
        {
            seed.Tenants.Add(new Tenant { Id = shopId, Name = "Sklep" });
            seed.Products.Add(new Product
            {
                TenantId = shopId, Id = itemId, Name = "Narty sportowe", Sku = "SKI-1",
                Category = "Narty", DailyPrice = 80m, AvailableQuantity = 1
            });
            seed.ReservationHolds.Add(new ReservationHold
            {
                Id = Guid.NewGuid(), TenantId = shopId, ProductId = itemId, Quantity = 1,
                StartDateUtc = PolishRentalTime.ToUtc(pickup), EndDateUtc = PolishRentalTime.ToUtc(dropoff),
                SessionId = Guid.NewGuid().ToString("N"), ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
            });
            await seed.SaveChangesAsync();
        }

        // Commit another transaction after the first SELECT, before the stock query.
        var observer = new AfterFirstRead(async ct =>
        {
            await using var edit = pg.CreateDbContext();
            edit.RequireTenant(shopId);
            var product = await edit.Products.SingleAsync(p => p.Id == itemId, ct);
            product.AvailableQuantity = 3;
            product.DailyPrice = 95m;
            await edit.SaveChangesAsync(ct);
        });
        var factory = new Factory(pg.ConnectionString, observer);

        async Task<ProductDto> ReadAsync()
        {
            var result = await Endpoints.GetProductByIdResultAsync(new DefaultHttpContext().Request, factory, itemId,
                pickup: RentalPeriod.Format(pickup), returnAt: RentalPeriod.Format(dropoff), alternatives: true);
            return Assert.IsAssignableFrom<ProductDto>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        }

        var started = DateTime.UtcNow;
        var first = await ReadAsync();
        first.StockCheckedAtUtc.Should().NotBeNull().And.BeOnOrAfter(started).And.BeOnOrBefore(DateTime.UtcNow);
        first.StockCheckedAtUtc!.Value.Kind.Should().Be(DateTimeKind.Utc);
        observer.FirstIsolation.Should().Be(IsolationLevel.RepeatableRead);
        first.AvailableQuantity.Should().Be(0);
        first.FullyBooked.Should().BeTrue();
        first.IsAvailable.Should().BeFalse();
        first.AvailabilityMessage.Should().NotBeNullOrWhiteSpace();
        first.DailyPrice.Should().Be(80m);
        first.PeriodPrice.Should().BeNull();

        var next = await ReadAsync();
        next.AvailableQuantity.Should().Be(2);
        next.FullyBooked.Should().BeFalse();
        next.IsAvailable.Should().BeTrue();
        next.AvailabilityMessage.Should().BeNull();
        next.PeriodPrice.Should().Be(95m);
    }

    [Fact]
    public async Task FiltersAndShopCards_AggregateBeforeReadingAndWeightPricesByProductCount()
    {
        await pg.ResetDataAsync();
        var mountains = Guid.NewGuid();
        var seaside = Guid.NewGuid();
        var demo = Guid.NewGuid();
        var empty = Guid.NewGuid();
        await using (var seed = pg.CreateDbContext().EnableSystemCrossTenantAccess())
        {
            seed.Tenants.AddRange(
                new Tenant { Id = mountains, Name = "Góry" }, new Tenant { Id = seaside, Name = "Wybrzeże" },
                new Tenant { Id = demo, Name = "Próba", IsDemo = true }, new Tenant { Id = empty, Name = "Pusto" });
            seed.CompanyInfos.Add(new CompanyInfo
            {
                Id = Guid.NewGuid(), TenantId = mountains, Name = "Pod stokiem", City = "Szczyrk", Voivodeship = "śląskie"
            });
            seed.Products.AddRange(Enumerable.Range(1, 400).Select(n => new Product
            {
                Id = Guid.NewGuid(), TenantId = mountains, Sku = $"P-{n}", Name = $"Produkt {n}",
                Category = n == 400 ? "Kaski" : "Narty", DailyPrice = n == 400 ? 125m : 75m,
                AvailableQuantity = n % 2, City = n % 2 == 0 ? " " : null, Voivodeship = n % 2 == 0 ? "" : null
            }));
            seed.Products.AddRange(
                new Product { Id = Guid.NewGuid(), TenantId = seaside, Name = "A", Sku = "A", Category = "Rowery",
                    City = "Gdynia", DailyPrice = 400m },
                new Product { Id = Guid.NewGuid(), TenantId = seaside, Name = "B", Sku = "B", Category = "Rower",
                    City = "Gdańsk", DailyPrice = 200m, Available = false },
                new Product { Id = Guid.NewGuid(), TenantId = demo, Name = "Demo", Sku = "C", DailyPrice = 9999m },
                new Product { Id = Guid.NewGuid(), TenantId = empty, Name = "Ukryty", Sku = "D", Disabled = true },
                new Product { Id = Guid.NewGuid(), TenantId = seaside, Name = "Usunięty", Sku = "E", IsDeleted = true },
                new Product { Id = Guid.NewGuid(), TenantId = mountains, Name = "Nieaktywny", Sku = "F", IsActive = false });
            await seed.SaveChangesAsync();
        }

        var reads = new CatalogReads();
        var factory = new Factory(pg.ConnectionString, reads);
        var response = await Endpoints.GetProductFacetsResultAsync(factory);
        var facets = Assert.IsType<ProductCatalogFacetsDto>(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
        facets.Categories.Should().BeEquivalentTo(["Narty", "Kask", "Rower"]);
        facets.Locations.Select(p => p.City).Should().Equal("Gdańsk", "Gdynia", "Szczyrk");
        facets.Locations.Single(l => l.City == "Szczyrk").Voivodeship.Should().Be("śląskie");
        facets.Tenants.Single(t => t.TenantId == mountains).Name.Should().Be("Pod stokiem");
        facets.Tenants.Select(t => t.TenantId).Should().BeEquivalentTo([mountains, seaside]);
        facets.TotalCount.Should().Be(402);
        facets.AvailableCount.Should().Be(201);
        facets.MinimumPrice.Should().Be(75m);
        facets.MaximumPrice.Should().Be(400m);
        facets.AveragePrice.Should().Be(76.24m);
        reads.Rows.Should().Equal(4);

        var result = await Endpoints.GetTenantsResultAsync(factory);
        var cards = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        cards.GetArrayLength().Should().Be(2);
        var highlands = cards.EnumerateArray().Single(t => t.GetProperty("Id").GetGuid() == mountains);
        highlands.GetProperty("Name").GetString().Should().Be("Pod stokiem");
        highlands.GetProperty("City").GetString().Should().Be("Szczyrk");
        highlands.GetProperty("ProductCount").GetInt32().Should().Be(400);
        var coast = cards.EnumerateArray().Single(t => t.GetProperty("Id").GetGuid() == seaside);
        coast.GetProperty("City").GetString().Should().Be("Gdańsk");
        coast.GetProperty("ProductCount").GetInt32().Should().Be(2);
        reads.Rows.Should().Equal(4, 2);
    }

    [Fact]
    public async Task NextWindow_SkipsEarlyClosingAndAnOccupiedDayThenPricesTheFirstRealOpening()
    {
        await pg.ResetDataAsync();
        var shop = Guid.NewGuid();
        var id = Guid.NewGuid();
        var pickup = PolishRentalTime.TodayLocal.AddDays(6).AddHours(9);
        var dropoff = pickup.AddHours(8);
        var firstDate = DateOnly.FromDateTime(pickup);
        var now = DateTime.UtcNow;
        ReservationHold Hold(int day, int fromHour, int toHour, int qty, bool expired = false) => new()
        {
            Id = Guid.NewGuid(), ProductId = id, TenantId = shop, SessionId = Guid.NewGuid().ToString("N"),
            StartDateUtc = PolishRentalTime.ToUtc(pickup.Date.AddDays(day).AddHours(fromHour)),
            EndDateUtc = PolishRentalTime.ToUtc(pickup.Date.AddDays(day).AddHours(toHour)), Quantity = qty,
            CreatedAtUtc = now.AddMinutes(-5), ExpiresAtUtc = expired ? now.AddMinutes(-1) : now.AddMinutes(10)
        };
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        db.Tenants.Add(new Tenant { Id = shop, Name = "Nad zatoką" });
        db.Products.Add(new Product
        {
            Id = id, TenantId = shop, Name = "Deska", Sku = "SUP", AvailableQuantity = 3,
            DailyPrice = 80m, HourlyPrice = 15m
        });
        db.BusinessHoursExceptions.Add(new BusinessHoursException
        {
            Id = Guid.NewGuid(), TenantId = shop, Date = firstDate.AddDays(1),
            CustomOpen = new TimeOnly(8, 0), CustomClose = new TimeOnly(17, 0)
        });
        db.ReservationHolds.AddRange(
            Hold(0, 8, 19, 3), Hold(2, 8, 10, 3),
            Hold(3, 8, 12, 2), Hold(3, 12, 18, 2), Hold(3, 9, 17, 3, expired: true));
        db.PriceRules.Add(new PriceRule
        {
            Id = Guid.NewGuid(), TenantId = shop, ProductId = id, Name = "Sezon",
            FromDate = firstDate.AddDays(3), ToDate = firstDate.AddDays(3),
            Type = PriceRuleType.FixedReplace, Value = 91.25m
        });
        await db.SaveChangesAsync();

        async Task<ProductDto> ReadAsync(bool hourly = false, bool alternatives = true)
        {
            var reads = new CatalogReads();
            var response = await Endpoints.GetProductByIdResultAsync(new DefaultHttpContext().Request,
                new Factory(pg.ConnectionString, reads), id, pickup: RentalPeriod.Format(pickup),
                returnAt: RentalPeriod.Format(dropoff), hourly: hourly, alternatives: alternatives);
            reads.Rows.Count.Should().BeLessThanOrEqualTo(11, "dates are checked in batches");
            return Assert.IsAssignableFrom<ProductDto>(Assert.IsAssignableFrom<IValueHttpResult>(response).Value);
        }

        var daily = await ReadAsync();
        daily.FullyBooked.Should().BeTrue();
        var expected = new NextRentalOffer(PolishRentalTime.ToUtc(pickup.AddDays(3)),
            PolishRentalTime.ToUtc(dropoff.AddDays(3)), 1, 91.25m);
        daily.NextAvailable.Should().Be(expected);
        (await ReadAsync(hourly: true)).NextAvailable.Should().Be(expected with { Amount = 120m });
        (await ReadAsync(alternatives: false)).NextAvailable.Should().BeNull();
        (await db.ReservationHolds.CountAsync()).Should().Be(5);

        var busy = Hold(1, 0, 23, 3);
        busy.EndDateUtc = PolishRentalTime.ToUtc(dropoff.AddDays(14));
        db.ReservationHolds.Add(busy);
        await db.SaveChangesAsync();
        (await ReadAsync()).NextAvailable.Should().BeNull();
        (await db.ReservationHolds.CountAsync()).Should().Be(6);
    }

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

    private sealed class CatalogReads : DbCommandInterceptor
    {
        public List<int> Rows { get; } = [];

        public override ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            // ToListAsync reads once past the final row.
            Rows.Add(eventData.ReadCount - 1);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Factory(string connection, DbCommandInterceptor observer) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(connection).AddInterceptors(observer).Options);
    }

    private sealed class AfterFirstRead(Func<CancellationToken, Task> edit) : DbCommandInterceptor
    {
        private bool _executed;
        public IsolationLevel? FirstIsolation { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (!_executed)
            {
                _executed = true;
                FirstIsolation = command.Transaction?.IsolationLevel;
                await edit(cancellationToken);
            }
            return result;
        }
    }
}
