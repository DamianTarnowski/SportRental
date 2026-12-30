using System.Data;
using System.Data.Common;
using System.Text.Json;
using AwesomeAssertions;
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
    public async Task PeriodOrder_MergesSeasonalPricesAcrossPagesBeforeAddingUnavailableOffers()
    {
        await pg.ResetDataAsync();
        var shop = Guid.NewGuid();
        var start = PolishRentalTime.TodayLocal.AddDays(12).AddHours(9);
        var end = start.AddDays(1).AddHours(3);
        var day = DateOnly.FromDateTime(start);
        var products = Enumerable.Range(0, 18).Select(index => new Product
        {
            Id = Guid.NewGuid(), TenantId = shop, Sku = $"P-{index}", Name = $"Deska {index:D2}",
            DailyPrice = 10m * (index + 1), AvailableQuantity = 1, Available = index != 16
        }).ToArray();
        // Place the 120 PLN tie on either side of the signed high-bit boundary.
        products[5].Id = new Guid("7fffffff-ffff-ffff-ffff-ffffffffffff");
        products[9].Id = new Guid("80000000-0000-0000-0000-000000000000");
        PriceRule Rate(int index, int days, decimal amount, int priority = 1) => new()
        {
            Id = Guid.NewGuid(), TenantId = shop, ProductId = products[index].Id, Name = "Cennik",
            FromDate = day.AddDays(days), ToDate = day.AddDays(days), Type = PriceRuleType.FixedReplace,
            Value = amount, Priority = priority
        };
        await using (var seed = pg.CreateDbContext().EnableSystemCrossTenantAccess())
        {
            seed.Tenants.Add(new Tenant { Id = shop, Name = "Nad morzem" });
            seed.Products.AddRange(products);
            seed.PriceRules.AddRange(
                Rate(0, 1, 490m), Rate(14, 0, 10m), Rate(14, 1, 99m), Rate(14, 1, 5m, 4),
                Rate(9, 0, 20m), Rate(16, 1, 1m), Rate(17, 0, 900m), Rate(10, 2, 1m));
            seed.ReservationHolds.Add(new ReservationHold
            {
                Id = Guid.NewGuid(), ProductId = products[17].Id, TenantId = shop, Quantity = 1,
                StartDateUtc = PolishRentalTime.ToUtc(start), EndDateUtc = PolishRentalTime.ToUtc(end),
                SessionId = Guid.NewGuid().ToString("N"), ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
            });
            await seed.SaveChangesAsync();
        }

        // Two days. The cheapest base rate becomes the most expensive total,
        // two different products tie at 120 and the last two have no quote.
        var expected = products.Take(16).Select((product, index) => (product.Id, Amount: index switch
        {
            0 => 500m, 9 => 120m, 14 => 15m, _ => 2 * product.DailyPrice
        })).ToArray();
        // The last page is mixed at 5, a tie straddles the boundary at 6,
        // and the last page contains no priced items at 8.
        foreach (var (descending, size) in new[] { (false, 5), (true, 5), (false, 6), (true, 8) })
        {
            var order = descending ? "period-desc" : "period-asc";
            var ranked = descending ? expected.OrderByDescending(p => p.Amount) : expected.OrderBy(p => p.Amount);
            var sorted = ranked.ThenBy(p => p.Id).ToArray();
            List<ProductDto> all = [];
            var pages = (18 + size - 1) / size;
            for (var page = 1; page <= pages; page++)
            {
                var reads = new CatalogReads();
                var result = await Endpoints.GetProductsResultAsync(new DefaultHttpContext().Request,
                    new Factory(pg.ConnectionString, reads), page, size, "Deska", null, null, null, null, shop,
                    null, null, null, order, null, null, RentalPeriod.Format(start), RentalPeriod.Format(end));
                var json = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
                var data = json.Deserialize<ProductsPagedResponse>()!;
                data.Page.Should().Be(page);
                data.TotalPages.Should().Be(pages);
                data.AvailableCount.Should().Be(16);
                data.TotalCount.Should().Be(18);
                reads.Rows.Last().Should().Be(data.Items.Count, "only this page needs full listing data");
                all.AddRange(data.Items);
            }
            all.Take(16).Select(p => p.Id).Should().Equal(sorted.Select(p => p.Id));
            all.Take(16).Select(p => p.PeriodPrice!.Value).Should().Equal(sorted.Select(p => p.Amount));
            all.Skip(16).Select(p => p.Id).Should().Equal(products[16].Id, products[17].Id);
            all.Skip(16).Should().OnlyContain(p => !p.IsAvailable && p.PeriodPrice == null);
        }
    }

    [Fact]
    public async Task PickupPoints_AggregateEveryPageAndKeepShopsWithoutCoordinates()
    {
        await pg.ResetDataAsync();
        var north = Guid.NewGuid();
        var south = Guid.NewGuid();
        var demo = Guid.NewGuid();
        await using (var seed = pg.CreateDbContext().EnableSystemCrossTenantAccess())
        {
            seed.Tenants.AddRange(
                new Tenant { Id = north, Name = "Wybrzeże" },
                new Tenant { Id = south, Name = "Góry" },
                new Tenant { Id = demo, Name = "Próba", IsDemo = true });
            seed.CompanyInfos.Add(new CompanyInfo
            {
                Id = Guid.NewGuid(), TenantId = north, Name = "Port północny", Lat = 54.41, Lon = 18.62,
                Address = "Przy plaży 9", City = "Gdańsk", Voivodeship = "pomorskie"
            });
            seed.Products.AddRange(Enumerable.Range(1, 150).Select(n => new Product
            {
                Id = Guid.NewGuid(), TenantId = north, Sku = $"P-{n}", Name = $"Sprzęt {n:D3}",
                Category = n % 2 == 0 ? "Rowery" : "Rower", Description = "Trasa leśna",
                DailyPrice = 160m - n, AvailableQuantity = n % 5 == 0 ? 0 : 3
            }));
            seed.Products.AddRange(
                new Product { Id = Guid.NewGuid(), TenantId = north, Name = "Ukryty", Sku = "X", Disabled = true },
                new Product { Id = Guid.NewGuid(), TenantId = north, Name = "Usunięty", Sku = "Y", IsDeleted = true },
                new Product { Id = Guid.NewGuid(), TenantId = north, Name = "Szkic", Sku = "Z", IsActive = false },
                new Product { Id = Guid.NewGuid(), TenantId = south, Name = "Kask", Sku = "S", Available = false },
                new Product { Id = Guid.NewGuid(), TenantId = demo, Name = "Deska", Sku = "D", DailyPrice = 5m });
            await seed.SaveChangesAsync();
        }

        var reads = new CatalogReads();
        var factory = new Factory(pg.ConnectionString, reads);
        var request = new DefaultHttpContext().Request;
        async Task<List<CatalogShopDto>> ReadAsync(Endpoints.CatalogFilters filters)
        {
            var result = await Endpoints.GetCatalogMapResultAsync(request, factory, filters);
            return Assert.IsType<CatalogMapResponse>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value).Shops;
        }

        var all = await ReadAsync(new());
        reads.Rows.Should().Equal([2], "one SQL row per public shop, even for a catalog with over 100 products");
        all.Select(s => s.TenantId).Should().BeEquivalentTo([north, south]);
        var coast = all.Single(s => s.TenantId == north);
        coast.TenantName.Should().Be("Port północny");
        (coast.Lat, coast.Lon).Should().Be((54.41, 18.62));
        coast.ProductCount.Should().Be(150);
        coast.AvailableCount.Should().Be(120);
        coast.MinimumPrice.Should().Be(11m);
        var unpinned = all.Single(s => s.TenantId == south);
        unpinned.Lat.Should().BeNull();
        unpinned.AvailableCount.Should().Be(0);
        unpinned.MinimumPrice.Should().BeNull();

        var query = new Endpoints.CatalogFilters("leśna", "Rowery", "Gdańsk", "pomorskie",
            MinPrice: 75m, MaxPrice: 80m, Available: true);
        var narrowed = (await ReadAsync(query)).Should().ContainSingle().Which;
        narrowed.TenantId.Should().Be(north);
        narrowed.ProductCount.Should().Be(4);
        narrowed.AvailableCount.Should().Be(4);
        narrowed.MinimumPrice.Should().Be(76m);
        (await ReadAsync(query with { City = "Malbork" })).Should().BeEmpty();
        (await ReadAsync(query with { Search = "kajak" })).Should().BeEmpty();
        (await ReadAsync(query with { TenantId = south })).Should().BeEmpty();
        (await ReadAsync(query with { Category = "Kaski" })).Should().BeEmpty();
        (await ReadAsync(new(Tenant: "Wybrzeże"))).Should().ContainSingle().Which.TenantId.Should().Be(north);
        request.Headers["X-Tenant-Id"] = south.ToString("D");
        (await ReadAsync(new())).Should().ContainSingle().Which.TenantId.Should().Be(south);
        (await ReadAsync(query with { TenantId = north })).Should().ContainSingle().Which.TenantId.Should().Be(north);
    }

    [Fact]
    public async Task PickupPoints_PriceOnlyBookableOffersAfterHoldsClosuresAndSeasonalChanges()
    {
        await pg.ResetDataAsync();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        var fourth = Guid.NewGuid();
        var pickup = PolishRentalTime.TodayLocal.AddDays(9).AddHours(9);
        var dropoff = pickup.AddDays(1).AddHours(1);
        var day = DateOnly.FromDateTime(pickup);
        var start = RentalPeriod.Format(pickup);
        var end = RentalPeriod.Format(dropoff);
        Product Item(Guid shop, string sku, decimal daily) => new()
        {
            Id = Guid.NewGuid(), TenantId = shop, Sku = sku, Name = $"Deska {sku}",
            DailyPrice = daily, AvailableQuantity = 1
        };
        var surcharge = Item(first, "A", 9);
        var plain = Item(first, "B", 25);
        var reserved = Item(first, "C", 5);
        var promotion = Item(second, "D", 120);
        var closed = Item(third, "E", 12);
        var unmodified = Item(fourth, "F", 35);
        PriceRule Rate(Product product, decimal fixedRate, int priority = 1) => new()
        {
            Id = Guid.NewGuid(), TenantId = product.TenantId, ProductId = product.Id, Name = "Cennik",
            FromDate = day, ToDate = day.AddDays(1), Type = PriceRuleType.FixedReplace,
            Value = fixedRate, Priority = priority
        };
        await using (var seed = pg.CreateDbContext().EnableSystemCrossTenantAccess())
        {
            seed.Tenants.AddRange(
                new Tenant { Id = first, Name = "Zatoka" }, new Tenant { Id = second, Name = "Promenada" },
                new Tenant { Id = third, Name = "Plaża" }, new Tenant { Id = fourth, Name = "Kemping" });
            seed.Products.AddRange(surcharge, plain, reserved, promotion, closed, unmodified);
            seed.PriceRules.AddRange(Rate(surcharge, 70m), Rate(promotion, 42m), Rate(promotion, 7.75m, 4),
                Rate(reserved, 1m), Rate(closed, 2m));
            seed.ReservationHolds.Add(new ReservationHold
            {
                Id = Guid.NewGuid(), ProductId = reserved.Id, TenantId = reserved.TenantId, Quantity = 1,
                StartDateUtc = PolishRentalTime.ToUtc(pickup), EndDateUtc = PolishRentalTime.ToUtc(dropoff),
                SessionId = Guid.NewGuid().ToString("N"), ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
            });
            seed.BusinessHoursExceptions.Add(new BusinessHoursException
            {
                Id = Guid.NewGuid(), TenantId = third, Date = day.AddDays(1), IsClosed = true
            });
            await seed.SaveChangesAsync();
        }

        var request = new DefaultHttpContext().Request;
        var factory = new Factory(pg.ConnectionString, new CatalogReads());
        var invalid = await Endpoints.GetCatalogMapResultAsync(request, factory, new(), start);
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(invalid).StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        async Task<CatalogMapResponse> MapAsync(Endpoints.CatalogFilters filters)
        {
            var result = await Endpoints.GetCatalogMapResultAsync(request, factory, filters, start, end);
            return Assert.IsType<CatalogMapResponse>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        }

        var before = DateTime.UtcNow;
        var map = await MapAsync(new());
        map.StockCheckedAtUtc.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTime.UtcNow);
        map.Shops.Count.Should().Be(4);
        var bay = map.Shops.Single(s => s.TenantId == first);
        bay.ProductCount.Should().Be(3);
        bay.AvailableCount.Should().Be(2);
        bay.MinimumPrice.Should().Be(50m, "the cheaper base rate carries a surcharge");
        map.Shops.Single(s => s.TenantId == second).MinimumPrice.Should().Be(15.50m);
        map.Shops.Single(s => s.TenantId == third).MinimumPrice.Should().BeNull();
        map.Shops.Single(s => s.TenantId == fourth).MinimumPrice.Should().Be(70m);
        var bookable = await MapAsync(new(Available: true));
        bookable.Shops.Select(s => s.TenantId).Should().BeEquivalentTo([first, second, fourth]);
        bookable.Shops.Single(s => s.TenantId == first).ProductCount.Should().Be(2);
        (await MapAsync(new(MaxPrice: 10m, Available: true))).Shops.Should().ContainSingle()
            .Which.MinimumPrice.Should().Be(140m, "daily price filters apply to the base rate");

        foreach (var shop in map.Shops)
        {
            var page = await Endpoints.GetProductsResultAsync(request, factory, 1, 1, null, null, null, null,
                null, shop.TenantId, null, null, null, "period-asc", null, null, start, end);
            var result = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(page).Value)
                .Deserialize<ProductsPagedResponse>()!;
            result.TotalCount.Should().Be(shop.ProductCount);
            result.AvailableCount.Should().Be(shop.AvailableCount);
            result.Items.Single().PeriodPrice.Should().Be(shop.MinimumPrice);
        }
    }

    [Fact]
    public async Task PickupPoints_ConcurrentEditCannotMixAnOldProductWithANewRateOrAddress()
    {
        await pg.ResetDataAsync();
        var tenant = Guid.NewGuid();
        var product = Guid.NewGuid();
        var pickup = PolishRentalTime.TodayLocal.AddDays(7).AddHours(9);
        var day = DateOnly.FromDateTime(pickup);
        await using (var seed = pg.CreateDbContext().EnableSystemCrossTenantAccess())
        {
            seed.Tenants.Add(new Tenant { Id = tenant, Name = "Przystań" });
            seed.CompanyInfos.Add(new CompanyInfo
            {
                Id = Guid.NewGuid(), TenantId = tenant, Name = "Przystań", Address = "Molo 1"
            });
            seed.Products.Add(new Product
            {
                Id = product, TenantId = tenant, Sku = "K-1", Name = "Kajak", AvailableQuantity = 2, DailyPrice = 60m
            });
            await seed.SaveChangesAsync();
        }

        var observer = new AfterFirstRead(async ct =>
        {
            await using var edit = pg.CreateDbContext();
            edit.RequireTenant(tenant);
            (await edit.CompanyInfos.SingleAsync(ct)).Address = "Molo 3";
            edit.PriceRules.Add(new PriceRule
            {
                Id = Guid.NewGuid(), TenantId = tenant, ProductId = product, Name = "Wyprzedaż",
                FromDate = day, ToDate = day, Type = PriceRuleType.FixedReplace, Value = 15m
            });
            await edit.SaveChangesAsync(ct);
        });
        var factory = new Factory(pg.ConnectionString, observer);
        async Task<CatalogShopDto> ReadAsync()
        {
            var result = await Endpoints.GetCatalogMapResultAsync(new DefaultHttpContext().Request, factory, new(),
                RentalPeriod.Format(pickup), RentalPeriod.Format(pickup.AddHours(6)));
            return Assert.IsType<CatalogMapResponse>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value).Shops.Single();
        }

        var before = await ReadAsync();
        observer.FirstIsolation.Should().Be(IsolationLevel.RepeatableRead);
        before.Address.Should().Be("Molo 1");
        before.MinimumPrice.Should().Be(60m);
        var after = await ReadAsync();
        after.Address.Should().Be("Molo 3");
        after.MinimumPrice.Should().Be(15m);
    }

    [Fact]
    public async Task DatedTextSearch_VisitsDescriptionsOnceWithinBudgetAndNeverTruncatesLargerResults()
    {
        await pg.ResetDataAsync();
        const int budget = 16_384;
        var tenant = Guid.NewGuid();
        var pickup = PolishRentalTime.TodayLocal.AddDays(10).AddHours(9);
        var dropoff = pickup.AddHours(5);
        var start = RentalPeriod.Format(pickup);
        var end = RentalPeriod.Format(dropoff);
        await using (var seed = pg.CreateDbContext().EnableSystemCrossTenantAccess())
        {
            seed.Tenants.Add(new Tenant { Id = tenant, Name = "Port" });
            await seed.SaveChangesAsync();

            // Build a deterministic boundary case in one round trip. The item
            // just beyond the optimization budget is the cheapest free offer.
            await seed.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Products" ("Id", "TenantId", "Name", "Sku", "Description",
                        "Type", "DailyPrice", "IsActive", "Available", "Disabled", "Rented",
                        "AvailableQuantity", "HowManyRented", "IsDeleted", "CreatedAtUtc")
                SELECT ('00000000-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid,
                        {tenant}, 'Kajak ' || n, 'K-' || n,
                        CASE WHEN n <= {budget} THEN 'Seria letnia' ELSE 'Dodatkowa sztuka' END,
                        11, CASE WHEN n > {budget} THEN 7 WHEN n = 1 THEN 10 ELSE 30 END,
                        true, n <> 2, false, false, 1, 0, false, now()
                FROM generate_series(1, {budget + 1}) AS n
                """);
            seed.ReservationHolds.Add(new ReservationHold
            {
                Id = Guid.NewGuid(), ProductId = new Guid("00000000-0000-0000-0000-000000000001"),
                TenantId = tenant, Quantity = 1, SessionId = Guid.NewGuid().ToString("N"),
                StartDateUtc = PolishRentalTime.ToUtc(pickup), EndDateUtc = PolishRentalTime.ToUtc(dropoff),
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
            });
            await seed.SaveChangesAsync();
        }

        foreach (var (search, count, minimum) in new[] { ("letnia", budget, 30m), ("kajak", budget + 1, 7m) })
        {
            var reads = new CatalogReads();
            var factory = new Factory(pg.ConnectionString, reads);
            var request = new DefaultHttpContext().Request;
            var map = await Endpoints.GetCatalogMapResultAsync(request, factory, new(Search: search), start, end);
            var shop = Assert.IsType<CatalogMapResponse>(Assert.IsAssignableFrom<IValueHttpResult>(map).Value).Shops.Single();
            shop.ProductCount.Should().Be(count);
            shop.AvailableCount.Should().Be(count - 2);
            shop.MinimumPrice.Should().Be(minimum);
            if (count == budget)
                reads.TextQueries.Should().Be(1, "stock and price reads reuse the bounded public search");

            var listing = await Endpoints.GetProductsResultAsync(request, factory, 1, 1, search, null, null, null,
                null, null, null, null, true, "period-asc", null, null, start, end);
            var page = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(listing).Value)
                .Deserialize<ProductsPagedResponse>()!;
            page.TotalCount.Should().Be(shop.AvailableCount);
            page.Items.Single().PeriodPrice.Should().Be(minimum);
            if (count == budget)
                reads.TextQueries.Should().Be(2, "one text query per endpoint");
        }
    }

    private sealed class CatalogReads : DbCommandInterceptor
    {
        public List<int> Rows { get; } = [];
        public int TextQueries { get; private set; }

        public override ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            if (command.CommandText.Contains("lower(", StringComparison.OrdinalIgnoreCase))
                TextQueries++;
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
