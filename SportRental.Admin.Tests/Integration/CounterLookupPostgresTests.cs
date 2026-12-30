using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class CounterLookupPostgresTests(PostgresFixture pg)
{
    private readonly Guid _shop = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _customer = Guid.NewGuid();

    [Fact]
    public async Task SingleBookingLoadsOnlyItsContactAndProductNamesAndHonorsAnEmptyFilter()
    {
        var selected = Gear("Narty 165", "SKI-165");
        var otherProduct = Gear("Deska", "BOARD");
        await SeedAsync(selected, otherProduct);
        var second = new Customer { Id = Guid.NewGuid(), TenantId = _shop, FullName = "Jan Testowy" };
        var booking = new Rental
        {
            Id = Guid.NewGuid(), TenantId = _shop, CustomerId = _customer, Status = RentalStatus.Confirmed,
            StartDateUtc = DateTime.UtcNow, EndDateUtc = DateTime.UtcNow.AddDays(1),
            Items = [new RentalItem { Id = Guid.NewGuid(), ProductId = selected.Id, Quantity = 1 }]
        };
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        db.Rentals.Add(booking);
        db.Customers.Add(second);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var page = await new RentalListQuery(new RentalView.Single(booking.Id)).ReadAsync(db, 1, DateTime.UtcNow);
        var index = await CounterLookup.ForPageAsync(db, page, null, null, default);
        index.ProductNames.Values.Should().ContainSingle().Which.Should().Be("Narty 165");
        var contact = index.Customers.Values.Should().ContainSingle().Subject;
        contact.Id.Should().Be(_customer);
        contact.TrustCompletedRentalsCount.Should().Be(4);
        contact.DocumentNumber.Should().BeNull();
        contact.Notes.Should().BeNull();
        db.ChangeTracker.Entries().Should().BeEmpty();

        var empty = new RentalListPage([], 1, 0);
        var labels = await CounterLookup.ForPageAsync(db, empty, otherProduct.Id, second.Id, default);
        labels.ProductNames.Values.Should().ContainSingle().Which.Should().Be("Deska");
        labels.Customers.Values.Should().ContainSingle().Which.FullName.Should().Be(second.FullName);
    }

    [Fact]
    public async Task SuggestionsFilterBeforeLimitingAndTreatSearchWildcardsLiterally()
    {
        var last = Gear("Zestaw 100%_Z", "LAST");
        var hidden = Gear("Zestaw 100%_Z", "HIDDEN");
        hidden.Disabled = true;
        var old = Gear("Stara karta", "last");
        old.IsDeleted = true;
        var foreign = Gear(last.Name, "FOREIGN");
        foreign.TenantId = _other;
        var others = Enumerable.Range(1, 240).Select(i => Gear($"A-{i:D3}", $"B-{i:D3}")).ToArray();
        await SeedAsync([last, hidden, old, foreign, .. others]);

        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        db.Customers.AddRange(Enumerable.Range(1, 240).Select(i => new Customer
        {
            Id = Guid.NewGuid(), TenantId = _shop, FullName = $"A-{i:D3}"
        }));
        await db.SaveChangesAsync();
        (await CounterLookup.ProductsAsync(db, "", default)).Should().HaveCount(CounterLookup.Limit);
        (await CounterLookup.CustomersAsync(db, null, default)).Should().HaveCount(CounterLookup.Limit);
        foreach (var term in new[] { "100%_", "lAsT", "Zestaw" })
            (await CounterLookup.ProductsAsync(db, term, default)).Should().ContainSingle().Which.Id.Should().Be(last.Id);
        foreach (var term in new[] { "TESTOWA", "Firma %_", "612345", "+48 612-345-678", "konto@" })
            (await CounterLookup.CustomersAsync(db, term, default)).Should().ContainSingle().Which.Id.Should().Be(_customer);

        (await CounterLookup.ByCodeAsync(db, null, " last ", default))!.Id.Should().Be(last.Id);
        (await CounterLookup.ByCodeAsync(db, null, "HIDDEN", default)).Should().BeNull();
        (await CounterLookup.ByCodeAsync(db, old.Id, null, default)).Should().BeNull();
        (await CounterLookup.ByCodeAsync(db, null, "SR" + last.Id.ToString("N")[..8], default))!.Id.Should().Be(last.Id);
        (await CounterLookup.ByCodeAsync(db, foreign.Id, null, default)).Should().BeNull();
        (await CounterLookup.ByCodeAsync(db, null, "FOREIGN", default)).Should().BeNull();
    }

    [Fact]
    public async Task AmbiguousShortCodeIsRefusedAndCurrentAvailabilityReadsOnlyTheRequestedProduct()
    {
        var one = Gear("Narty", "A");
        var two = Gear("Deska", "B");
        one.Id = Guid.Parse("da7a1337-0000-4000-8000-000000000001");
        two.Id = Guid.Parse("da7a1337-0000-4000-8000-000000000002");
        one.HowManyRented = 2;
        await SeedAsync(one, two);
        await using var db = pg.CreateDbContext().RequireTenant(_shop);
        (await CounterLookup.ByCodeAsync(db, null, "SRDA7A1337", default)).Should().BeNull();
        await db.Products.Where(p => p.Id == two.Id).ExecuteUpdateAsync(set => set.SetProperty(p => p.Disabled, true));
        (await CounterLookup.ByCodeAsync(db, null, "SRDA7A1337", default))!.Id.Should().Be(one.Id);
        var start = new DateTime(2027, 1, 14, 9, 0, 0);
        var range = RentalPeriod.FromLocal(start, start.AddHours(3), hourly: true);
        var period = range is RentalPeriod valid ? valid : throw new InvalidOperationException();
        var now = period.StartUtc.AddMinutes(2);
        db.ReservationHolds.Add(new ReservationHold
        {
            Id = Guid.NewGuid(), TenantId = _shop, ProductId = one.Id, Quantity = 1,
            StartDateUtc = period.StartUtc, EndDateUtc = period.EndUtc, ExpiresAtUtc = now.AddMinutes(5),
            SessionId = Guid.NewGuid().ToString("N")
        });
        await db.SaveChangesAsync();

        var snapshot = await CounterLookup.AvailabilityAsync(db, _shop, [one.Id], period, null, false, now, default);
        snapshot.Current.Should().NotBeNull();
        snapshot.Current!.Keys.Should().ContainSingle().Which.Should().Be(one.Id);
        snapshot.Current![one.Id].Should().Be(1);
        snapshot.Inventory.Free(one.Id, 4).Should().Be(3);
        var booking = new Rental
        {
            Id = Guid.NewGuid(), TenantId = _shop, CustomerId = _customer, Status = RentalStatus.Confirmed,
            StartDateUtc = period.StartUtc, EndDateUtc = period.EndUtc,
            Items = [new RentalItem { Id = Guid.NewGuid(), ProductId = one.Id, Quantity = 1 }]
        };
        db.Rentals.Add(booking);
        await db.SaveChangesAsync();
        var otherBooking = await CounterLookup.AvailabilityAsync(db, _shop, [one.Id], period, null, false, now, default);
        otherBooking.Inventory.Free(one.Id, 4).Should().Be(2);
        otherBooking.Current![one.Id].Should().Be(0);
        var editing = await CounterLookup.AvailabilityAsync(db, _shop, [one.Id], period, booking.Id, false, now, default);
        editing.Inventory.Free(one.Id, 4).Should().Be(3);
        editing.Current![one.Id].Should().Be(1);
        var issued = await CounterLookup.AvailabilityAsync(db, _shop, [one.Id], period, null, true, now, default);
        issued.Current.Should().BeNull();
    }

    private Product Gear(string name, string sku) => new()
    {
        Id = Guid.NewGuid(), TenantId = _shop, Sku = sku, Name = name,
        DailyPrice = 80m, HourlyPrice = 25m, AvailableQuantity = 4
    };

    private async Task SeedAsync(params Product[] products)
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        db.Tenants.AddRange(new Tenant { Id = _shop, Name = "Sklep A" }, new Tenant { Id = _other, Name = "Sklep B" });
        db.Customers.AddRange(new Customer
        {
            Id = _customer, TenantId = _shop, FullName = "Zofia Testowa", CompanyName = "Firma %_",
            PhoneNumber = "+48612345678", Email = "konto@example.test", DocumentNumber = "dokument", Notes = "test",
            TrustCompletedRentalsCount = 4
        }, new Customer { Id = Guid.NewGuid(), TenantId = _other, FullName = "Zofia Testowa" });
        db.Products.AddRange(products);
        await db.SaveChangesAsync();
    }
}
