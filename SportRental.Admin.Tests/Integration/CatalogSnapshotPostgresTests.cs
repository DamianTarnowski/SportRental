using System.Data;
using System.Data.Common;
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

    private sealed class Factory(string connection, AfterFirstRead observer) : IDbContextFactory<ApplicationDbContext>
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
