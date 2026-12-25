using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SportRental.Admin.Api;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;
using SportRental.Shared.Time;
using Xunit.Abstractions;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class CatalogSearchProfileTests(PostgresFixture pg, ITestOutputHelper output)
{
    private sealed class Reads : DbCommandInterceptor
    {
        public int TextQueries { get; set; }
        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("lower(", StringComparison.OrdinalIgnoreCase)) TextQueries++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Factory(string connection, Reads observer) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(connection).AddInterceptors(observer).Options);
    }

    private readonly record struct Summary(int Matches, int Available, decimal? Lowest);

    [Fact]
    public async Task SearchAndMap_AgreeOnTotalsAndTheCheapestBookableItem()
    {
        var profile = Environment.GetEnvironmentVariable("SR_PROFILE_CATALOG") == "1";
        var (shops, size) = profile ? (24, 500) : (3, 100);
        var pickup = PolishRentalTime.TodayLocal.AddDays(10).AddHours(9);
        var dropoff = pickup.AddDays(1).AddHours(7);
        await SeedAsync(shops, size, pickup, dropoff);
        string?[] searches = ["Jezioro", "Stok", "rodzinne", null, "Nieistniejący"];
        var start = RentalPeriod.Format(pickup);
        var end = RentalPeriod.Format(dropoff);
        var samples = new Dictionary<(string? Search, bool Map), List<double>>();

        // With profiling disabled each scenario still exercises both endpoints
        // and checks the answers. Timing never determines the test outcome.
        for (var round = profile ? -2 : 0; round < (profile ? 9 : 1); round++)
        {
            foreach (var search in searches)
            {
                var expected = Expected(search, shops, size);
                foreach (var map in new[] { true, false })
                {
                    var reads = new Reads();
                    var factory = new Factory(pg.ConnectionString, reads);
                    var request = new DefaultHttpContext().Request;
                    var watch = Stopwatch.StartNew();
                    var result = map
                        ? await Endpoints.GetCatalogMapResultAsync(request, factory, new(Search: search), start, end)
                        : await Endpoints.GetProductsResultAsync(request, factory, 1, 12, search, null, null, null,
                            null, null, null, null, null, "period-asc", null, null, start, end);
                    watch.Stop();
                    var value = Assert.IsAssignableFrom<IValueHttpResult>(result).Value;
                    Assert.Equal(expected, map ? MapSummary(value) : ListSummary(value));
                    if (!profile || round < 0) continue;

                    var key = (search, map);
                    if (!samples.TryGetValue(key, out var times)) samples[key] = times = [];
                    times.Add(Math.Round(watch.Elapsed.TotalMilliseconds, 2));
                    if (times.Count == 9)
                    {
                        output.WriteLine("CATALOG " + JsonSerializer.Serialize(new
                        {
                            search, view = map ? "map" : "list", shops, size, expected, reads.TextQueries,
                            medianMs = times.Order().ElementAt(4), measurementsMs = times
                        }));
                    }
                }
            }
        }
    }

    private static Summary MapSummary(object? value)
    {
        var points = Assert.IsType<CatalogMapResponse>(value).Shops;
        return new(points.Sum(p => p.ProductCount), points.Sum(p => p.AvailableCount), points.Min(p => p.MinimumPrice));
    }

    private static Summary ListSummary(object? value)
    {
        var page = JsonSerializer.SerializeToElement(value).Deserialize<ProductsPagedResponse>()!;
        return new(page.TotalCount, page.AvailableCount, page.Items.FirstOrDefault()?.PeriodPrice);
    }

    // Independent reference for the fixture. The same 0-based product numbers
    // are used in each shop. All active price rules cover both rental days.
    private static Summary Expected(string? search, int shops, int size)
    {
        var matching = Enumerable.Range(0, size).Where(i => search switch
        {
            "Jezioro" => i % 25 == 0,
            "Stok" => i % 4 == 0 && i % 25 != 0,
            "Nieistniejący" => false,
            "rodzinne" or null => true,
            _ => throw new ArgumentOutOfRangeException(nameof(search))
        }).ToArray();
        var free = matching.Where(i => i % 75 != 0).ToArray();
        var minimum = free.Min(i => (decimal?)(2 * (i % 25 == 0 ? 30 + i % 75 : 20 + i % 137)));
        return new(shops * matching.Length, shops * free.Length, minimum);
    }

    private async Task SeedAsync(int shops, int size, DateTime pickup, DateTime dropoff)
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        var day = DateOnly.FromDateTime(pickup);
        var expires = DateTime.UtcNow.AddHours(1);
        var prefix = string.Concat(Enumerable.Repeat(
            "W urozmaiconym terenie. Osprzęt na zawody, wyprawy i rodzinne wycieczki. ", 3));
        for (var n = 0; n < shops; n++)
        {
            var id = Guid.NewGuid();
            db.Tenants.Add(new Tenant { Id = id, Name = $"Punkt {n:D3}" });
            db.CompanyInfos.Add(new CompanyInfo
            {
                Id = Guid.NewGuid(), TenantId = id, Name = $"Punkt {n:D3}",
                City = "Kraków", Lat = 49 + n * .12, Lon = 19 + n * .08
            });
            for (var i = 0; i < size; i++)
            {
                var product = new Product
                {
                    Id = Guid.NewGuid(), TenantId = id, Sku = $"K-{n}-{i}", Name = $"Produkt {i:D4}",
                    DailyPrice = 20m + i % 137, AvailableQuantity = 2, Category = i % 3 == 0 ? "Deski" : "Narty",
                    Description = prefix + (i % 25 == 0 ? "Jezioro" : i % 4 == 0 ? "Stok" : "Łąka")
                };
                db.Products.Add(product);
                if (i % 25 == 0)
                    db.PriceRules.Add(new PriceRule
                    {
                        Id = Guid.NewGuid(), TenantId = id, ProductId = product.Id, Name = "Zmiana ceny",
                        FromDate = day, ToDate = day.AddDays(1), Type = PriceRuleType.FixedReplace, Value = 30m + i % 75
                    });
                if (i % 75 == 0)
                    db.ReservationHolds.Add(new ReservationHold
                    {
                        Id = Guid.NewGuid(), TenantId = id, ProductId = product.Id, Quantity = 2,
                        StartDateUtc = PolishRentalTime.ToUtc(pickup), EndDateUtc = PolishRentalTime.ToUtc(dropoff),
                        SessionId = Guid.NewGuid().ToString("N"), ExpiresAtUtc = expires
                    });
            }
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        if (shops > 3)
            await db.Database.ExecuteSqlRawAsync("""ANALYZE "Products"; ANALYZE "PriceRules"; ANALYZE "ReservationHolds";""");
    }
}
