using AwesomeAssertions;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class InventoryAvailabilityPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task PeakUsage_MatchesMinuteByMinuteCountsAcrossProductsAndTenants()
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        var now = new DateTime(2027, 2, 1, 8, 0, 0, DateTimeKind.Utc);
        var start = now.AddDays(1);
        var end = start.AddHours(8);
        var tenant = Guid.NewGuid();
        var otherTenant = Guid.NewGuid();
        var customer = Guid.NewGuid();
        db.Tenants.AddRange(new Tenant { Id = tenant, Name = "Narty" },
            new Tenant { Id = otherTenant, Name = "Rowery" });
        db.Customers.Add(new Customer { Id = customer, TenantId = tenant, FullName = "Klient testowy" });
        var ids = Enumerable.Range(1, 6).Select(_ => Guid.NewGuid()).ToArray();
        var random = new Random(2401);
        var intervals = new List<(Guid Id, int From, int To, int Quantity)>();
        foreach (var id in ids)
        {
            db.Products.Add(new Product
            {
                Id = id, TenantId = tenant, Name = "Narty", Sku = id.ToString("N"),
                DailyPrice = 80m, AvailableQuantity = 40
            });
            // Some intervals start before the request, others end after it or just touch it.
            for (var i = 0; i < 80; i++)
            {
                var from = random.Next(-4, 36) * 15;
                var to = from + random.Next(1, 9) * 15;
                var quantity = random.Next(1, 5);
                var blocks = i % 7 != 0;
                if (i % 2 == 0)
                {
                    var rental = new Rental
                    {
                        Id = Guid.NewGuid(), TenantId = tenant, CustomerId = customer,
                        StartDateUtc = start.AddMinutes(from), EndDateUtc = start.AddMinutes(to),
                        Status = blocks ? RentalStatus.Confirmed : RentalStatus.Cancelled
                    };
                    db.Rentals.Add(rental);
                    db.RentalItems.Add(new RentalItem
                    {
                        Id = Guid.NewGuid(), RentalId = rental.Id, ProductId = id, Quantity = quantity
                    });
                }
                else
                {
                    db.ReservationHolds.Add(new ReservationHold
                    {
                        Id = Guid.NewGuid(), TenantId = tenant, ProductId = id, Quantity = quantity,
                        StartDateUtc = start.AddMinutes(from), EndDateUtc = start.AddMinutes(to),
                        CreatedAtUtc = now.AddMinutes(-1), ExpiresAtUtc = blocks ? now.AddMinutes(1) : now
                    });
                }
                if (blocks)
                    intervals.Add((id, from, to, quantity));
            }
        }
        await db.SaveChangesAsync();
        var inventory = await InventoryAvailability.ForTenantAsync(db, tenant, ids, start, end, now, default);
        var windows = Enumerable.Range(0, 14).Select(i => (From: i * 30, To: i * 30 + 15 * (i % 5 + 1))).ToArray();
        var periods = windows.Select(w => RentalPeriod.FromLocal(
                PolishRentalTime.FromUtc(start.AddMinutes(w.From)), PolishRentalTime.FromUtc(start.AddMinutes(w.To))))
            .Select(result => result is RentalPeriod period ? period : throw new InvalidOperationException())
            .ToArray();
        foreach (var id in ids)
        {
            var peaks = await InventoryAvailability.PeaksAsync(db, tenant, id, periods, now, default);
            peaks.Should().Equal(windows.Select(w => Enumerable.Range(w.From, w.To - w.From).Max(minute =>
                intervals.Where(x => x.Id == id && x.From <= minute && minute < x.To).Sum(x => x.Quantity))));

            var peak = Enumerable.Range(0, 480).Max(minute => intervals
                .Where(x => x.Id == id && x.From <= minute && minute < x.To).Sum(x => x.Quantity));
            inventory.Free(id, 40).Should().Be(Math.Max(0, 40 - peak));
            inventory.FullyBooked.Contains(id).Should().Be(peak >= 40);
        }
        var other = await InventoryAvailability.ForTenantAsync(db, otherTenant, ids, start, end, now, default);
        ids.Should().OnlyContain(id => other.Free(id, 40) == 40);
        var outside = await InventoryAvailability.PeaksAsync(db, otherTenant, ids[0], periods, now, default);
        outside.Should().Equal(Enumerable.Repeat(0, periods.Length));

        db.RequireTenant(otherTenant);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InventoryAvailability.PeaksAsync(db, tenant, ids[0], periods, now, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SportRental.Admin.Services.ShopCalendar.LoadAsync(db, [tenant], start, end, default));
    }
}
