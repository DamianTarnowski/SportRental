using System.Text.Json;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class SkiAvailabilityExampleTests(PostgresFixture pg)
{
    // One ordinary winter day in Warsaw, 09:00–16:00. Slot n is the
    // half-open quarter starting n * 15 minutes after opening.
    private const int Capacity = 3;
    private static readonly DateTime Opening = new(2027, 2, 1, 8, 0, 0, DateTimeKind.Utc);
    private static DateTime At(int slot) => Opening.AddMinutes(15 * slot);
    private static RentalPeriod Quarter(int slot) =>
        RentalPeriod.FromLocal(PolishRentalTime.FromUtc(At(slot)), PolishRentalTime.FromUtc(At(slot + 1))) switch
        {
            RentalPeriod period => period,
            RentalPeriodError error => throw new InvalidDataException(error.Message)
        };

    [Fact]
    public async Task OfflineExample_MatchesPostgresForEveryReturnHoldAndPickup()
    {
        using var snapshot = ReadCalendar();
        var rows = snapshot.RootElement.EnumerateArray().ToArray();
        Assert.Equal(Enumerable.Range(4, 17), rows.Select(r => r.GetProperty("returnSlot").GetInt32()));

        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        var tenant = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var now = Opening.AddDays(-1);
        db.Tenants.Add(new Tenant { Id = tenant, Name = "Przykładowy stok" });
        db.Customers.Add(new Customer { Id = customer, TenantId = tenant, FullName = "Klient testowy" });

        var traces = new Dictionary<Guid, string>();
        foreach (var row in rows)
        foreach (var active in new[] { false, true })
        {
            var end = row.GetProperty("returnSlot").GetInt32();
            var trace = row.GetProperty(active ? "withHold" : "regular").GetString();
            Assert.NotNull(trace);
            Assert.Equal(28, trace.Length);
            var id = Guid.NewGuid();
            traces.Add(id, trace);
            db.Products.Add(new Product
            {
                Id = id, TenantId = tenant, Name = "Narty", Sku = $"DEMO-{end}-{(active ? 1 : 0)}",
                AvailableQuantity = Capacity, DailyPrice = 80m
            });

            // One of the two morning returns moves. A group of two
            // always collects at noon. Quantity is not the row count.
            Reserve(id, 0, 12, 1);
            Reserve(id, 0, end, 1);
            Reserve(id, 12, 28, 2);
            db.ReservationHolds.Add(new ReservationHold
            {
                Id = Guid.NewGuid(), TenantId = tenant, ProductId = id, Quantity = 1,
                StartDateUtc = At(6), EndDateUtc = At(10), CreatedAtUtc = now.AddMinutes(-1),
                ExpiresAtUtc = active ? now.AddMinutes(2) : now
            });
        }
        await db.SaveChangesAsync();

        var quarters = Enumerable.Range(0, 28).Select(Quarter).ToArray();
        foreach (var (id, trace) in traces)
        {
            var peaks = await InventoryAvailability.PeaksAsync(db, tenant, id, quarters, now, default);
            Assert.Equal(trace, string.Concat(peaks));
        }

        // Check the whole requested period with the catalog's own guard,
        // independently of the quarter-by-quarter data used by the chart.
        Guid[] products = [.. traces.Keys];
        for (var pickup = 0; pickup <= 24; pickup++)
        {
            var stock = await InventoryAvailability.ForTenantAsync(
                db, tenant, products, At(pickup), At(28), now, default);
            foreach (var (id, trace) in traces)
            {
                var peak = trace[pickup..].Max() - '0';
                Assert.Equal(Capacity - peak, stock.Free(id, Capacity));
                Assert.Equal(peak == Capacity, stock.FullyBooked.Contains(id));
            }
        }

        void Reserve(Guid productId, int start, int end, int quantity)
        {
            var rentalId = Guid.NewGuid();
            db.Rentals.Add(new Rental
            {
                Id = rentalId, TenantId = tenant, CustomerId = customer,
                StartDateUtc = At(start), EndDateUtc = At(end), Status = RentalStatus.Confirmed
            });
            db.RentalItems.Add(new RentalItem
            {
                Id = Guid.NewGuid(), RentalId = rentalId, ProductId = productId, Quantity = quantity
            });
        }
    }

    private static JsonDocument ReadCalendar()
    {
        var html = GuideFiles.Read("docs/availability.html");
        const string marker = "id=\"occupancy\"";
        var data = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(data >= 0, "Missing offline occupancy data.");
        var start = html.IndexOf('>', data) + 1;
        Assert.True(start > data);
        var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
        Assert.True(end > start);
        return JsonDocument.Parse(html[start..end]);
    }
}
