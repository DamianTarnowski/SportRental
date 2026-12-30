using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Guards;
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

    [Fact]
    public async Task Edit_DoesNotChangeIssuedEquipmentOrClosedHistoryButCanMoveAnOpenReturn()
    {
        var form = await PrepareAsync();
        await Insert(form);
        await using (var db = pg.CreateDbContext())
        {
            db.RequireTenant(form.TenantId);
            var active = await db.Rentals.SingleAsync();
            active.IssuedAtUtc = active.StartDateUtc;
            active.Status = RentalStatus.Active;
            (await db.Products.SingleAsync()).HowManyRented = 2;
            await db.SaveChangesAsync();
        }

        var original = await ReadOnlyBooking(form.TenantId);
        var saved = CounterRentalSnapshot.Capture(original, original.Items);
        var fewer = saved with { Lines = [saved.Lines[0] with { Quantity = 1, Subtotal = 51m }] };
        var blocked = await CounterRentalWriter.SaveAsync(_factory, form.TenantId, fewer, saved);
        (blocked is CounterRentalRefused).Should().BeTrue();
        var later = saved with
        {
            Header = saved.Header with { EndDateUtc = saved.Header.EndDateUtc.AddHours(1), HoursRented = 4 },
            Lines = [saved.Lines[0] with { Subtotal = 136m }]
        };
        var result = await CounterRentalWriter.SaveAsync(_factory, form.TenantId, later, saved);
        (result is CounterRentalSaved { Changed: true }).Should().BeTrue();

        await using (var db = pg.CreateDbContext())
        {
            db.RequireTenant(form.TenantId);
            (await db.Products.SingleAsync()).HowManyRented.Should().Be(2);
            var active = await db.Rentals.SingleAsync();
            active.EndDateUtc.Should().Be(later.Header.EndDateUtc);
            active.ReturnedAtUtc = active.EndDateUtc;
            active.Status = RentalStatus.Completed;
            await db.SaveChangesAsync();
        }
        var returned = await ReadOnlyBooking(form.TenantId);
        var closed = CounterRentalSnapshot.Capture(returned, returned.Items);
        var amendment = closed with { Header = closed.Header with { TotalAmount = 100m } };
        (await CounterRentalWriter.SaveAsync(_factory, form.TenantId, amendment, closed) is CounterRentalRefused)
            .Should().BeTrue();
        (await ReadOnlyBooking(form.TenantId)).TotalAmount.Should().Be(95m);
    }

    [Fact]
    public async Task ChangePrice_PreservesThePriorLegacyPaymentAndDoesNotInventCreditOrARefund()
    {
        var form = await PrepareAsync();
        await Insert(form);
        await using (var db = pg.CreateDbContext())
        {
            db.RequireTenant(form.TenantId);
            var paid = await db.Rentals.SingleAsync();
            paid.Status = RentalStatus.Confirmed;
            paid.PaymentStatus = "Paid";
            paid.PaidAmount = 0m;
            paid.PaidAtUtc = paid.StartDateUtc.AddDays(-1);
            await db.SaveChangesAsync();
        }

        var original = await ReadOnlyBooking(form.TenantId);
        var version = CounterRentalSnapshot.Capture(original, original.Items);
        var updated = version with { Header = version.Header with { TotalAmount = 140m } };
        var result = await CounterRentalWriter.SaveAsync(_factory, form.TenantId, updated, version);
        (result is CounterRentalSaved { Changed: true }).Should().BeTrue();

        var persisted = await ReadOnlyBooking(form.TenantId);
        persisted.PaidAmount.Should().Be(95m);
        persisted.Status.Should().Be(RentalStatus.Pending);
        RentalGuards.GetOutstandingAmount(persisted).Should().Be(45m);
        var current = CounterRentalSnapshot.Capture(persisted, persisted.Items);
        var lower = current with { Header = current.Header with { TotalAmount = 80m } };
        (await CounterRentalWriter.SaveAsync(_factory, form.TenantId, lower, current) is CounterRentalRefused)
            .Should().BeTrue();
        (await ReadOnlyBooking(form.TenantId)).PaidAmount.Should().Be(95m);
    }

    [Fact]
    public async Task Save_ChecksServiceStatusAndRateBoundsAfterTheFormWasOpened()
    {
        var form = await PrepareAsync();
        var draft = CounterRentalSnapshot.Capture(form, form.Items);
        var invalid = draft with { Lines = [draft.Lines[0] with { PricePerHour = decimal.MaxValue }] };
        (await CounterRentalWriter.SaveAsync(_factory, form.TenantId, invalid, null) is CounterRentalRefused)
            .Should().BeTrue();

        await using var db = pg.CreateDbContext();
        db.RequireTenant(form.TenantId);
        var bike = await db.Products.SingleAsync();
        bike.IsActive = false;
        await db.SaveChangesAsync();
        (await CounterRentalWriter.SaveAsync(_factory, form.TenantId, draft, null) is CounterRentalRefused)
            .Should().BeTrue();
        (await db.Rentals.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Availability_UsesActualEarlyPickupAndKeepsUnreturnedStockOutWithoutBlockingLaterDays()
    {
        var form = await PrepareAsync();
        var now = form.StartDateUtc;
        var id = form.Items.Single().ProductId;
        await using var db = pg.CreateDbContext();
        db.RequireTenant(form.TenantId);
        Rental Issued(DateTime planned, DateTime end, DateTime issued) => new()
        {
            Id = Guid.NewGuid(), TenantId = form.TenantId, CustomerId = form.CustomerId, Status = RentalStatus.Active,
            IssuedAtUtc = issued, StartDateUtc = planned, EndDateUtc = end,
            Items = [new RentalItem { Id = Guid.NewGuid(), ProductId = id, Quantity = 1 }]
        };
        db.Rentals.AddRange(
            Issued(now.AddHours(-4), now.AddHours(-1), now.AddHours(-4)),
            Issued(now.AddHours(4), now.AddHours(7), now.AddMinutes(-10)));
        await db.SaveChangesAsync();

        async Task<int> Free(int hoursFromNow)
        {
            var start = now.AddHours(hoursFromNow);
            var inventory = await InventoryAvailability.ForTenantAsync(db,
                form.TenantId, [id], start, start.AddHours(1), now, CancellationToken.None);
            return inventory.Free(id, 2);
        }

        (await Free(0)).Should().Be(0);
        (await Free(1)).Should().Be(1);
        (await Free(7)).Should().Be(2);
    }

    [Fact]
    public async Task EarlyHandover_ProtectsTheGapAndExcludesTheBookingBeingIssued()
    {
        var form = await PrepareAsync();
        await Insert(form);
        var target = await ReadOnlyBooking(form.TenantId);
        var now = target.StartDateUtc.AddHours(-3);
        var hold = new ReservationHold
        {
            Id = Guid.NewGuid(), TenantId = form.TenantId, ProductId = form.Items.Single().ProductId, Quantity = 1,
            StartDateUtc = now.AddMinutes(30), EndDateUtc = target.StartDateUtc,
            ExpiresAtUtc = now.AddMinutes(5)
        };
        await using var db = pg.CreateDbContext();
        db.RequireTenant(form.TenantId);
        db.ReservationHolds.Add(hold);
        await db.SaveChangesAsync();

        Task<StockIssueResult> TryIssue(DateTime at) =>
            PostgresSerializationRetry.ExecuteConditionalAsync<StockIssueResult>(_factory, async (tx, postgres, ct) =>
            {
                var outcome = await StockCustody.IssueAsync(tx, postgres, target, at, ct);
                if (outcome is StockIssued)
                    await tx.SaveChangesAsync(ct);
                return (outcome, outcome is StockIssued);
            }, form.TenantId);

        (await TryIssue(now) is StockNotIssued).Should().BeTrue();
        (await db.Products.AsNoTracking().SingleAsync()).HowManyRented.Should().Be(0);
        (await TryIssue(target.StartDateUtc) is StockIssued).Should().BeTrue();
        (await db.Products.AsNoTracking().SingleAsync()).HowManyRented.Should().Be(2);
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
        public ApplicationDbContext CreateDbContext() => fixture.CreateUnscopedDbContext();
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }
}
