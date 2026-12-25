using FluentAssertions;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Search;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class RentalListPostgresTests(PostgresFixture pg)
{
    private static readonly DateTime Now = new(2026, 10, 25, 11, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task FilterBeforePaging_FindsOlderRentalAcrossProductsClientsAndContractNumbersInWarsaw()
    {
        await pg.ResetDataAsync();
        var shop = Guid.NewGuid();
        var other = Guid.NewGuid();
        var historical = Booking(shop, Guid.NewGuid(), new DateTime(2025, 12, 31, 23, 15, 0, DateTimeKind.Utc));
        historical.Id = new Guid("ab1234ab-6e65-441a-a121-034118b5ddd5");
        historical.Notes = "Odbiór 100%_raty";
        var product = new Product { Id = Guid.NewGuid(), TenantId = shop, Sku = "BIKE-PL", Name = "Rower trekkingowy" };
        historical.Items.Add(new RentalItem
        {
            Id = Guid.NewGuid(), ProductId = product.Id, Quantity = 2,
            PricePerDay = 50m, Subtotal = 100m
        });
        var foreign = Booking(other, Guid.NewGuid(), Now);
        foreign.Notes = historical.Notes;
        var current = Guid.NewGuid();

        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            AddShop(seed, shop, current);
            AddShop(seed, other, foreign.CustomerId);
            seed.Customers.Add(new Customer
            {
                Id = historical.CustomerId, TenantId = shop, FullName = "Jan Zalewski",
                CompanyName = "Klub Zimowy", Email = "zalewski@rental.test", PhoneNumber = "123456789"
            });
            seed.Products.Add(product);
            seed.Rentals.AddRange(historical, foreign);
            for (int i = 0; i < 212; i++)
            {
                var newer = Booking(shop, current, Now);
                newer.Id = new Guid(i + 1, 0, 0, new byte[8]);
                seed.Rentals.Add(newer);
            }
            await seed.SaveChangesAsync();
        }

        await using var db = pg.CreateDbContext();
        db.RequireTenant(shop);
        var all = new RentalListQuery(new RentalView.All());
        var first = await all.ReadAsync(db, 1, Now);
        first.Total.Should().Be(213);
        first.Rows.Should().HaveCount(RentalListPage.Size).And.NotContain(r => r.Id == historical.Id);

        var contract = $"UM/2026/{historical.Id.ToString("N")[..6].ToUpperInvariant()}";
        foreach (var term in new[] { "JAN ZALEWSKI", "klub zimowy", "123456789", "zalewski@", "TREKKINGOWY",
                     "bike-pl", "%_", " 100%_raty ", $"#{historical.Id.ToString("N")[..8]}", contract })
        {
            var match = await (all with { Search = term }).ReadAsync(db, 1, Now);
            match.Rows.Should().ContainSingle($"the search for '{term}' should include the oldest rental")
                .Which.Id.Should().Be(historical.Id);
        }

        var wrongYear = await (all with { Search = contract.Replace("2026", "2025") }).ReadAsync(db, 1, Now);
        wrongYear.Total.Should().Be(0);
        var byCustomer = await (all with { CustomerId = historical.CustomerId }).ReadAsync(db, 1, Now);
        byCustomer.Rows.Should().ContainSingle().Which.Id.Should().Be(historical.Id);
        var byProduct = await (all with { ProductId = product.Id }).ReadAsync(db, 1, Now);
        byProduct.Rows.Should().ContainSingle().Which.Items.Should().ContainSingle().Which.Quantity.Should().Be(2);

        var direct = await new RentalListQuery(RentalView.Parse(historical.Id.ToString(), null)).ReadAsync(db, 1, Now);
        direct.Rows.Should().ContainSingle().Which.Id.Should().Be(historical.Id);
        var unrelated = await new RentalListQuery(RentalView.Parse(foreign.Id.ToString(), null)).ReadAsync(db, 1, Now);
        unrelated.Total.Should().Be(0);
    }

    [Fact]
    public async Task Paging_IsStableForSimultaneousEntriesAndClampsAfterChangingFilters()
    {
        await pg.ResetDataAsync();
        var shop = Guid.NewGuid();
        var client = Guid.NewGuid();
        var rows = Enumerable.Range(0, 2 * RentalListPage.Size + 1).Select(_ => Booking(shop, client, Now)).ToList();
        rows[0].Status = RentalStatus.Active;
        rows[1].Status = RentalStatus.Completed;
        await SeedAsync(shop, client, rows);

        await using var db = pg.CreateDbContext();
        db.RequireTenant(shop);
        var all = new RentalListQuery(new RentalView.All());
        var first = await all.ReadAsync(db, -42, Now);
        var again = await all.ReadAsync(db, 1, Now);
        var second = await all.ReadAsync(db, 2, Now);
        var last = await all.ReadAsync(db, int.MaxValue, Now);
        first.Number.Should().Be(1);
        first.Pages.Should().Be(3);
        again.Rows.Select(r => r.Id).Should().Equal(first.Rows.Select(r => r.Id));
        last.Number.Should().Be(3);
        last.Rows.Should().ContainSingle();
        first.Rows.Concat(second.Rows).Concat(last.Rows).Select(r => r.Id).Should()
            .BeEquivalentTo(rows.Select(r => r.Id));

        var narrowed = await (all with { Completed = false, Upcoming = false }).ReadAsync(db, 3, Now);
        narrowed.Number.Should().Be(1);
        narrowed.Total.Should().Be(1);
        narrowed.Rows.Should().ContainSingle().Which.Id.Should().Be(rows[0].Id);
    }

    [Fact]
    public async Task DashboardFilters_UsePolishDayBoundariesAndOnlyOutstandingPhysicalReturns()
    {
        await pg.ResetDataAsync();
        var shop = Guid.NewGuid();
        var client = Guid.NewGuid();
        var start = PolishTimeZone.ToUtc(new DateTime(2026, 10, 25));
        var end = PolishTimeZone.ToUtc(new DateTime(2026, 10, 26));
        (end - start).TotalHours.Should().Be(25);
        var pickup = Booking(shop, client, Now);
        pickup.StartDateUtc = start;
        pickup.EndDateUtc = end;
        var late = Booking(shop, client, Now);
        late.Status = RentalStatus.Active;
        late.IssuedAtUtc = late.StartDateUtc = start.AddDays(-1);
        late.EndDateUtc = Now.AddMinutes(-1);
        var due = Booking(shop, client, Now);
        due.Status = RentalStatus.Active;
        due.IssuedAtUtc = due.StartDateUtc = start.AddDays(-2);
        due.EndDateUtc = end.AddSeconds(-1);
        var returned = Booking(shop, client, Now);
        returned.Status = RentalStatus.Completed;
        returned.IssuedAtUtc = returned.StartDateUtc = start;
        returned.ReturnedAtUtc = returned.EndDateUtc = Now.AddHours(-1);
        var cancelled = Booking(shop, client, Now);
        cancelled.Status = RentalStatus.Cancelled;
        cancelled.StartDateUtc = start;
        cancelled.EndDateUtc = Now;
        await SeedAsync(shop, client, [pickup, late, due, returned, cancelled]);

        await using var db = pg.CreateDbContext();
        db.RequireTenant(shop);
        async Task<Guid[]> FromDashboard(string view)
        {
            var result = await new RentalListQuery(RentalView.Parse(null, view)).ReadAsync(db, 1, Now);
            return result.Rows.Select(r => r.Id).ToArray();
        }

        (await FromDashboard("late")).Should().Equal(late.Id);
        (await FromDashboard("pickups")).Should().Equal(pickup.Id);
        (await FromDashboard("returns")).Should().BeEquivalentTo([late.Id, due.Id]);
        var archived = await new RentalListQuery(RentalView.Parse(cancelled.Id.ToString(), null)).ReadAsync(db, 1, Now);
        archived.Rows.Should().ContainSingle().Which.Id.Should().Be(cancelled.Id);
    }

    [Fact]
    public async Task PaymentAndContractLinks_PreservePartialLegacyAndRefundedPaymentRules()
    {
        await pg.ResetDataAsync();
        var shop = Guid.NewGuid();
        var client = Guid.NewGuid();
        var rows = Enumerable.Range(0, 8).Select(_ => Booking(shop, client, Now)).ToList();
        foreach (var r in rows) r.ContractUrl = "sample.pdf";
        rows[0].PaymentStatus = "Paid";
        rows[0].ContractUrl = null;
        rows[1].PaymentStatus = "DepositPaid";
        rows[2].PaymentStatus = "Refunded";
        rows[2].PaidAmount = 100m;
        rows[3].PaymentStatus = "DepositRefunded";
        rows[3].PaidAtUtc = Now.AddDays(-1);
        rows[3].PaidAmount = 100m;
        rows[4].PaymentStatus = "Paid";
        rows[4].PaidAmount = 75m;
        rows[4].ContractUrl = "";
        rows[5].Status = RentalStatus.Completed;
        rows[6].Status = RentalStatus.Cancelled;
        rows[7].TotalAmount = 0m;
        await SeedAsync(shop, client, rows);

        await using var db = pg.CreateDbContext();
        db.RequireTenant(shop);
        var debts = await new RentalListQuery(RentalView.Parse(null, "unpaid")).ReadAsync(db, 1, Now);
        debts.Rows.Select(r => r.Id).Should().BeEquivalentTo([rows[1].Id, rows[2].Id, rows[4].Id]);
        debts.Rows.Should().OnlyContain(r => !RentalGuards.IsRentalPaid(r));
        var missing = await new RentalListQuery(RentalView.Parse(null, "no-contract")).ReadAsync(db, 1, Now);
        missing.Rows.Select(r => r.Id).Should().BeEquivalentTo([rows[0].Id, rows[4].Id]);
        var all = new RentalListQuery(new RentalView.All()) { NeedsAttention = true };
        var work = await all.ReadAsync(db, 1, Now);
        work.Rows.Select(r => r.Id).Should().BeEquivalentTo([rows[0].Id, rows[1].Id, rows[2].Id, rows[4].Id, rows[5].Id]);
    }

    [Fact]
    public async Task ContractRegister_FindsAnOlderDocumentByNumberAndUsesTheWarsawCreationDate()
    {
        await pg.ResetDataAsync();
        var shop = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var firstDay = new DateTime(2026, 1, 1);
        var firstUtc = PolishTimeZone.ToUtc(firstDay);
        var historical = Booking(shop, customer, firstUtc);
        historical.Id = new Guid("fdcc34fd-b0b1-42eb-8e08-f43a43f9c167");
        historical.ContractUrl = "sample.pdf";
        var newer = Enumerable.Range(1, 501).Select(i =>
        {
            var r = Booking(shop, customer, firstUtc.AddDays(i));
            r.Id = new Guid(i, 0, 0, new byte[8]);
            r.ContractUrl = "sample.pdf";
            return r;
        });
        var outside = Booking(shop, customer, firstUtc.AddTicks(-10));
        outside.ContractUrl = "sample.pdf";
        var noDocument = Booking(shop, customer, firstUtc.AddHours(1));
        await SeedAsync(shop, customer, [historical, outside, noDocument, .. newer]);

        await using var db = pg.CreateDbContext();
        db.RequireTenant(shop);
        var all = await ContractRegister.ReadAsync(db, shop, null, null, null, 1);
        all.Total.Should().Be(503);
        all.Rows.Should().HaveCount(ContractPage.Size).And.NotContain(r => r.RentalId == historical.Id);
        var day = await ContractRegister.ReadAsync(db, shop, firstDay, firstDay, null, 1);
        day.Rows.Should().ContainSingle().Which.RentalId.Should().Be(historical.Id);

        var term = $"UM/2026/{historical.Id.ToString("N")[..6].ToUpperInvariant()}";
        var found = await ContractRegister.ReadAsync(db, shop, null, null, term, 40);
        found.Number.Should().Be(1);
        found.Rows.Should().ContainSingle().Which.RentalId.Should().Be(historical.Id);
        var receipt = await ContractRegister.ReadAsync(db, shop, null, null, "#" + historical.Id.ToString("N")[..8], 1);
        receipt.Rows.Should().ContainSingle().Which.RentalId.Should().Be(historical.Id);
    }

    private async Task SeedAsync(Guid shop, Guid client, IEnumerable<Rental> bookings)
    {
        await using var seed = pg.CreateDbContext();
        seed.EnableSystemCrossTenantAccess();
        AddShop(seed, shop, client);
        seed.Rentals.AddRange(bookings);
        await seed.SaveChangesAsync();
    }

    private static void AddShop(ApplicationDbContext db, Guid shop, Guid client)
    {
        db.Tenants.Add(new Tenant { Id = shop, Name = $"Salon {shop:N}" });
        db.Customers.Add(new Customer { Id = client, TenantId = shop, FullName = "Klient testowy" });
    }

    private static Rental Booking(Guid tenantId, Guid customerId, DateTime createdUtc) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        CustomerId = customerId,
        CreatedAtUtc = createdUtc,
        StartDateUtc = Now.AddDays(1),
        EndDateUtc = Now.AddDays(2),
        TotalAmount = 100m,
        Status = RentalStatus.Pending
    };
}
