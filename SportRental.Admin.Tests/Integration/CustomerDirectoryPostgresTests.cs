using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Customers;
using SportRental.Infrastructure.Data;
using SportRental.Admin.Services.Search;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class CustomerDirectoryPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task Directory_SearchesBeforePagingAndExportsEveryMatchingVisibleCustomer()
    {
        await pg.ResetDataAsync();
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        var now = new DateTime(2026, 12, 31, 23, 5, 0, DateTimeKind.Utc);
        var first = new Customer
        {
            Id = Guid.NewGuid(), TenantId = tenant, FullName = "Jan \"Żak\"; junior", Email = "zak@example.test",
            PhoneNumber = "+48 555-123-456", CompanyName = "Klub Biegaczy", Nip = "1234567890", Tags = "Trenerzy",
            CreatedAtUtc = now
        };
        var hidden = new Customer
        {
            Id = Guid.NewGuid(), TenantId = other, FullName = "Obcy klient", Email = "other@example.test", CreatedAtUtc = now
        };
        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            seed.Tenants.AddRange(new Tenant { Id = tenant, Name = "Sklep" }, new Tenant { Id = other, Name = "Inny sklep" });
            seed.Customers.AddRange(first, hidden);
            seed.Customers.AddRange(Enumerable.Range(1, 504).Select(i => new Customer
            {
                Id = Guid.NewGuid(), TenantId = tenant, FullName = $"Klient {i}", CreatedAtUtc = now.AddMinutes(i)
            }));
            await seed.SaveChangesAsync();
        }

        await using var db = pg.CreateDbContext();
        db.RequireTenant(tenant);
        var all = new CustomerDirectory(null, null);
        var page = await all.ReadAsync(db, tenant, 1);
        page.Total.Should().Be(505);
        page.Rows.Should().HaveCount(CustomerPage.Size).And.NotContain(c => c.Id == first.Id);
        foreach (var term in new[] { "JUNIOR", "zak@", "555 123 456", "123-456-78-90", "biegaczy", "trenerzy" })
        {
            var match = await new CustomerDirectory(term, null).ReadAsync(db, tenant, 20);
            match.Rows.Should().ContainSingle().Which.Id.Should().Be(first.Id);
            match.Number.Should().Be(1);
        }

        (await new CustomerDirectory(null, hidden.Id).ReadAsync(db, tenant, 1)).Rows.Should().BeEmpty();
        await using var csv = new MemoryStream();
        (await all.WriteCsvAsync(db, tenant, csv)).Should().Be(505);
        var text = Encoding.UTF8.GetString(csv.ToArray());
        text.Should().StartWith("\uFEFFImię i nazwisko;E-mail;Telefon;Adres;Tagi;Data utworzenia;Firma;NIP\r\n");
        text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(506);
        text.Should().Contain("\"Jan \"\"Żak\"\"; junior\";zak@example.test;'+48 555-123-456;;Trenerzy;01.01.2027 00:05;Klub Biegaczy;1234567890");
        text.Should().NotContain("other@example.test");

        await using var filteredCsv = new MemoryStream();
        var focused = new CustomerDirectory(null, first.Id);
        (await focused.WriteCsvAsync(db, tenant, filteredCsv)).Should().Be(1);
        Encoding.UTF8.GetString(filteredCsv.ToArray()).Should().Contain("zak@example.test").And.NotContain("Klient 1");
    }

    [Fact]
    public async Task Directory_DisplaysSharedCustomersWithExistingBookingsWithoutAllowingTheirIdentityToBeEdited()
    {
        await pg.ResetDataAsync();
        var tenant = Guid.NewGuid();
        var other = Guid.NewGuid();
        var shared = new Customer { Id = Guid.NewGuid(), TenantId = tenant, FullName = "Marta testowa" };
        var local = new Customer { Id = Guid.NewGuid(), TenantId = tenant, FullName = "Jakub testowy" };
        var now = DateTime.UtcNow;
        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            seed.Tenants.AddRange(new Tenant { Id = tenant, Name = "Sklep" }, new Tenant { Id = other, Name = "Drugi sklep" });
            seed.Customers.AddRange(shared, local);
            seed.Rentals.Add(new Rental
            {
                Id = Guid.NewGuid(), CustomerId = shared.Id, TenantId = other, Status = RentalStatus.Completed,
                StartDateUtc = now.AddDays(-2), EndDateUtc = now.AddDays(-1)
            });
            await seed.SaveChangesAsync();
        }

        await using var db = pg.CreateDbContext();
        var directory = new CustomerDirectory(null, null);
        var list = await directory.ReadAsync(db, tenant, 1);
        list.Total.Should().Be(2);
        list.Shared.Should().BeEquivalentTo([shared.Id]);
        var second = await directory.ReadAsync(db, other, 1);
        second.Rows.Should().ContainSingle().Which.Id.Should().Be(shared.Id);
        second.Rows[0].TenantId.Should().NotBe(other);
        var edited = CustomerEditor.Copy(shared);
        edited.FullName = "Inna nazwa";
        var save = await CustomerEditor.SaveAsync(new Factory(pg), tenant, edited, shared);
        (save is CustomerEditRefused).Should().BeTrue();
        (await db.Customers.AsNoTracking().SingleAsync()).FullName.Should().Be(shared.FullName);
    }

    [Fact]
    public async Task Save_PreservesChangesFromAnotherCounterAndNeverWritesAnInvalidPhoneOrNip()
    {
        await pg.ResetDataAsync();
        var tenant = Guid.NewGuid();
        var factory = new Factory(pg);
        await using var db = pg.CreateDbContext();
        db.RequireTenant(tenant);
        db.Tenants.Add(new Tenant { Id = tenant, Name = "Sklep" });
        await db.SaveChangesAsync();

        var draft = new Customer { FullName = "  Beata Testowa ", PhoneNumber = "123", Nip = null };
        (await CustomerEditor.SaveAsync(factory, tenant, draft, null) is CustomerEditRefused).Should().BeTrue();
        draft.PhoneNumber = "501 234 567";
        draft.Nip = "123";
        (await CustomerEditor.SaveAsync(factory, tenant, draft, null) is CustomerEditRefused).Should().BeTrue();
        (await db.Customers.CountAsync()).Should().Be(0);
        draft.Nip = "PL 526-104-08-28";
        (await CustomerEditor.SaveAsync(factory, tenant, draft, null) is CustomerSaved).Should().BeTrue();

        var original = await db.Customers.AsNoTracking().SingleAsync();
        original.PhoneNumber.Should().Be("+48501234567");
        original.FullName.Should().Be("Beata Testowa");
        original.Nip.Should().Be("5261040828");
        var first = CustomerEditor.Copy(original);
        var second = CustomerEditor.Copy(original);
        first.Notes = "Odbiór w piątek";
        second.Notes = "Odbiór w sobotę";
        (await CustomerEditor.SaveAsync(factory, tenant, first, original) is CustomerSaved).Should().BeTrue();
        (await CustomerEditor.SaveAsync(factory, tenant, second, original) is CustomerEditRefused).Should().BeTrue();
        (await db.Customers.AsNoTracking().SingleAsync()).Notes.Should().Be(first.Notes);
    }

    private sealed class Factory(PostgresFixture fixture) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => fixture.CreateUnscopedDbContext();
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
