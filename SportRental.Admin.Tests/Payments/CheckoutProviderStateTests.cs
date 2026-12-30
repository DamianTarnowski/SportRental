using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Payments;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;

namespace SportRental.Admin.Tests.Payments;

public sealed class CheckoutProviderStateTests
{
    [Fact]
    public async Task RejectedCreation_ReleasesOnlyTheFailedAttemptAndPermitsAnIndependentPayment()
    {
        var (factory, hold, payload) = await SeedAsync();
        var initial = await OpenAsync(factory, hold, payload);
        await CheckoutProviderState.RejectFirstAttemptAsync(factory, initial.Id);
        await using var verify = factory.CreateSystemDbContext();
        (await verify.ReservationHolds.AsNoTracking().SingleAsync()).CheckoutSessionId.Should().BeNull();
        var rejected = await verify.CheckoutSessions.AsNoTracking().SingleAsync();
        CheckoutProviderState.WasReleased(rejected).Should().BeTrue();

        var next = await OpenAsync(factory, hold, payload);
        next.Id.Should().NotBe(initial.Id);
        next.IdempotencyKey.Should().NotBe(initial.IdempotencyKey);
        await CheckoutProviderState.RejectFirstAttemptAsync(factory, initial.Id);
        (await verify.ReservationHolds.AsNoTracking().SingleAsync()).CheckoutSessionId.Should().Be(next.Id);
    }

    [Fact]
    public async Task LostCreationResponse_CanOnlyResumeWithSameKeyAndValidProviderDeadline()
    {
        var (factory, hold, payload) = await SeedAsync();
        var initial = await OpenAsync(factory, hold, payload);
        var concurrent = await CheckoutReservations.ClaimAsync(factory, payload, [hold], null, default);
        Assert.True(concurrent is ReservationRefused);

        await using (var db = factory.CreateDbContext())
        {
            var order = await db.CheckoutSessions.SingleAsync();
            order.ProviderAttemptAtUtc = order.CreatedAtUtc = DateTime.UtcNow.AddMinutes(-2);
            await db.SaveChangesAsync();
        }
        var retry = await OpenAsync(factory, hold, payload);
        retry.Id.Should().Be(initial.Id);
        retry.IdempotencyKey.Should().Be(initial.IdempotencyKey);
        await CheckoutProviderState.RejectFirstAttemptAsync(factory, initial.Id);

        await using (var db = factory.CreateDbContext())
        {
            var order = await db.CheckoutSessions.SingleAsync();
            order.IsProcessed.Should().BeFalse();
            order.CreatedAtUtc = DateTime.UtcNow.AddMinutes(-6);
            order.ProviderAttemptAtUtc = DateTime.UtcNow.AddMinutes(-3);
            await db.SaveChangesAsync();
        }
        var late = await CheckoutReservations.ClaimAsync(factory, payload, [hold], null, default);
        Assert.True(late is ReservationRefused);
        await using var verify = factory.CreateSystemDbContext();
        (await verify.ReservationHolds.SingleAsync()).CheckoutSessionId.Should().Be(initial.Id);
    }

    [Fact]
    public async Task ProviderReply_OnlyExposesLiveLinksAndReleasesConfirmedExpiry()
    {
        var (factory, hold, payload) = await SeedAsync();
        var order = await OpenAsync(factory, hold, payload);
        var provider = new Stripe.Checkout.Session
        {
            Id = "cs_example_expiring", Status = "open", PaymentStatus = "unpaid",
            ExpiresAt = DateTime.UtcNow.AddMinutes(35)
        };
        var noLink = await CheckoutProviderState.RecordAsync(factory, order.Id, provider);
        Assert.True(noLink is ReservationRefused);
        await using var verify = factory.CreateSystemDbContext();
        (await verify.CheckoutSessions.AsNoTracking().SingleAsync()).StripeSessionId.Should().Be(provider.Id);
        (await verify.ReservationHolds.AsNoTracking().SingleAsync()).CheckoutSessionId.Should().Be(order.Id);

        provider.Url = "https://checkout.example.test/continue";
        var live = await CheckoutProviderState.RecordAsync(factory, order.Id, provider);
        Assert.True(live is CheckoutSessionResponse response && response.Url == provider.Url && response.CartReference == order.Id);
        provider.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
        var stale = await CheckoutProviderState.RecordAsync(factory, order.Id, provider);
        Assert.True(stale is ReservationRefused);
        provider.Status = "expired";
        var expired = await CheckoutProviderState.RecordAsync(factory, order.Id, provider);
        Assert.True(expired is ReservationRefused);
        (await verify.ReservationHolds.AsNoTracking().SingleAsync()).CheckoutSessionId.Should().BeNull();
        (await verify.CheckoutSessions.AsNoTracking().SingleAsync()).IsProcessed.Should().BeTrue();
    }

    private static async Task<CheckoutSession> OpenAsync(
        Factory factory, ReservationHold hold, CheckoutRentalPayload payload)
    {
        var result = await CheckoutReservations.ClaimAsync(factory, payload, [hold], null, default);
        return result is CheckoutSession session ? session : throw new InvalidOperationException("Expected checkout.");
    }

    private static async Task<(Factory, ReservationHold, CheckoutRentalPayload)> SeedAsync()
    {
        var factory = new Factory(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        var now = DateTime.UtcNow;
        var hold = new ReservationHold
        {
            Id = Guid.NewGuid(), ProductId = Guid.NewGuid(), TenantId = Guid.NewGuid(), CustomerId = Guid.NewGuid(),
            Quantity = 1, StartDateUtc = now.AddDays(1), EndDateUtc = now.AddDays(2), ExpiresAtUtc = now.AddMinutes(10)
        };
        await using var db = factory.CreateDbContext();
        db.ReservationHolds.Add(hold);
        await db.SaveChangesAsync();
        return (factory, hold, new CheckoutRentalPayload
        {
            Customer = new CheckoutCustomerSnapshot { CustomerId = hold.CustomerId.Value },
            IdempotencyKey = CheckoutIdempotencyKey.Create(hold.CustomerId.Value, [hold.Id]),
            HoldIds = [hold.Id], TotalAmount = 100m, DepositAmount = 30m
        });
    }

    private sealed class Factory(DbContextOptions<ApplicationDbContext> options) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);
    }
}
