using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class CounterRentalWriterPostgresTests(PostgresFixture pg)
{
    private readonly Factory _factory = new(pg);

    [Fact]
    public async Task Save_PersistsOnlyTheSnapshotDespiteSubsequentFormChangesAndPreservesNegotiatedTotal()
    {
        var form = await PrepareAsync();
        var draft = CounterRentalSnapshot.Capture(form, form.Items);
        form.CustomerId = Guid.NewGuid();
        form.TotalAmount = 10000m;
        form.Items[0].Quantity = 99;
        form.Items.Clear();

        var outcome = await CounterRentalWriter.SaveAsync(_factory, form.TenantId, draft, null);
        (outcome is CounterRentalSaved { Changed: true }).Should().BeTrue();
        var persisted = await ReadOnlyBooking(form.TenantId);
        persisted.CustomerId.Should().Be(draft.Header.CustomerId);
        persisted.TotalAmount.Should().Be(95m);
        persisted.Source.Should().Be(RentalSource.InStore);
        persisted.Status.Should().Be(RentalStatus.Pending);
        persisted.Items.Should().ContainSingle();
        persisted.Items[0].Quantity.Should().Be(2);
        persisted.Items[0].Subtotal.Should().Be(102m);
        persisted.Items[0].PricePerHour.Should().Be(17m);
    }

    [Fact]
    public async Task ParallelEdits_OnlyOneCanSaveAndAStaleFormCannotOverwriteItsLines()
    {
        var form = await PrepareAsync();
        await Insert(form);
        var original = await ReadOnlyBooking(form.TenantId);
        var version = CounterRentalSnapshot.Capture(original, original.Items);
        var first = version with { Header = version.Header with { TotalAmount = 90m } };
        var second = version with { Header = version.Header with { TotalAmount = 85m } };

        var outcomes = await Task.WhenAll(
            CounterRentalWriter.SaveAsync(_factory, form.TenantId, first, version),
            CounterRentalWriter.SaveAsync(_factory, form.TenantId, second, version));
        outcomes.Count(o => o is CounterRentalSaved { Changed: true }).Should().Be(1);
        outcomes.Count(o => o is CounterRentalRefused).Should().Be(1);
        var winner = outcomes[0] is CounterRentalSaved ? first : second;
        var persisted = await ReadOnlyBooking(form.TenantId);
        persisted.TotalAmount.Should().Be(winner.Header.TotalAmount);
        persisted.Items.Should().ContainSingle().Which.Quantity.Should().Be(2);

        var stale = await CounterRentalWriter.SaveAsync(_factory, form.TenantId, version, version);
        (stale is CounterRentalRefused).Should().BeTrue();
        (await ReadOnlyBooking(form.TenantId)).TotalAmount.Should().Be(winner.Header.TotalAmount);
    }

    [Fact]
    public async Task DuplicateLines_CannotExceedTheFreeStockAndAnEditCanReuseItsOwnUnits()
    {
        var form = await PrepareAsync();
        var draft = CounterRentalSnapshot.Capture(form, form.Items);
        var tooMany = draft with { Lines = [draft.Lines[0], draft.Lines[0] with { Id = Guid.NewGuid() }] };
        var conflict = await CounterRentalWriter.SaveAsync(_factory, form.TenantId, tooMany, null);
        (conflict is CounterStockConflict).Should().BeTrue();
        await using (var db = pg.CreateDbContext())
        {
            db.RequireTenant(form.TenantId);
            (await db.Rentals.CountAsync()).Should().Be(0);
            (await db.RentalItems.CountAsync()).Should().Be(0);
        }

        await Insert(form);
        var persisted = await ReadOnlyBooking(form.TenantId);
        var saved = CounterRentalSnapshot.Capture(persisted, persisted.Items);
        var same = await CounterRentalWriter.SaveAsync(_factory, form.TenantId, saved, saved);
        (same is CounterRentalSaved { Changed: false }).Should().BeTrue();
        (await ReadOnlyBooking(form.TenantId)).Items.Single().Id.Should().Be(persisted.Items.Single().Id);

        var later = saved with { Header = saved.Header with
        {
            StartDateUtc = persisted.StartDateUtc.AddHours(1), EndDateUtc = persisted.EndDateUtc.AddHours(1)
        } };
        var changed = await CounterRentalWriter.SaveAsync(_factory, form.TenantId, later, saved);
        (changed is CounterRentalSaved { Changed: true }).Should().BeTrue();
        (await ReadOnlyBooking(form.TenantId)).StartDateUtc.Should().Be(later.Header.StartDateUtc);
    }

    [Fact]
    public async Task ConcurrentBookings_ForTheSameTwoUnits_CommitOnlyOneCompleteRental()
    {
        var form = await PrepareAsync();
        var draft = CounterRentalSnapshot.Capture(form, form.Items);
        var outcomes = await Task.WhenAll(
            CounterRentalWriter.SaveAsync(_factory, form.TenantId, draft, null),
            CounterRentalWriter.SaveAsync(_factory, form.TenantId, draft, null));

        outcomes.Count(o => o is CounterRentalSaved).Should().Be(1);
        outcomes.Count(o => o is CounterStockConflict).Should().Be(1);
        var persisted = await ReadOnlyBooking(form.TenantId);
        persisted.Items.Should().ContainSingle().Which.Quantity.Should().Be(2);
    }

    private async Task Insert(Rental form)
    {
        var result = await CounterRentalWriter.SaveAsync(_factory, form.TenantId,
            CounterRentalSnapshot.Capture(form, form.Items), null);
        (result is CounterRentalSaved { Changed: true }).Should().BeTrue();
    }

    private async Task<Rental> ReadOnlyBooking(Guid tenantId)
    {
        await using var db = pg.CreateDbContext();
        db.RequireTenant(tenantId);
        return await db.Rentals.AsNoTracking().Include(r => r.Items).SingleAsync();
    }

    private async Task<Rental> PrepareAsync()
    {
        await pg.ResetDataAsync();
        var shop = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var product = Guid.NewGuid();
        await using var db = pg.CreateDbContext();
        db.EnableSystemCrossTenantAccess();
        db.Tenants.Add(new Tenant { Id = shop, Name = "Sklep testowy" });
        db.Customers.Add(new Customer { Id = customer, TenantId = shop, FullName = "Jan Testowy" });
        db.Products.Add(new Product
        {
            Id = product, TenantId = shop, Name = "Rower", Sku = "BIKE", DailyPrice = 80m,
            HourlyPrice = 20m, AvailableQuantity = 2
        });
        await db.SaveChangesAsync();

        var start = new DateTime(2027, 5, 1, 8, 0, 0, DateTimeKind.Utc);
        return new Rental
        {
            TenantId = shop, CustomerId = customer, StartDateUtc = start, EndDateUtc = start.AddHours(3),
            RentalType = RentalType.Hourly, HoursRented = 3, TotalAmount = 95m,
            Items = [new RentalItem
            {
                Id = Guid.NewGuid(), ProductId = product, Quantity = 2,
                PricePerDay = 80m, PricePerHour = 17m, Subtotal = 102m
            }]
        };
    }

    private sealed class Factory(PostgresFixture fixture) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => fixture.CreateDbContext();
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
