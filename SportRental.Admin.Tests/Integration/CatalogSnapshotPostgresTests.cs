using System.Data;
using System.Data.Common;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SportRental.Admin.Api;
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
                AvailableQuantity = n % 2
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
        facets.Locations.Select(p => p.City).Should().BeEquivalentTo(["Szczyrk", "Gdynia", "Gdańsk"]);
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
