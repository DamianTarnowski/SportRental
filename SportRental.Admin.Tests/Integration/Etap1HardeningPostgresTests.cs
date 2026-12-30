using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SportRental.Admin.Hubs;
using SportRental.Admin.Payments;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Auth;
using SportRental.Admin.Services.Chat;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Sms;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;
using SportRental.Shared.Identity;
using SportRental.Shared.Legal;
using SportRental.Shared.Models;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

/// <summary>
/// Testy integracyjne Etapu 1 wykonywane wyłącznie na prawdziwym PostgreSQL (zero mocków Moq):
/// - fail-closed izolacja multi-tenant (<see cref="ApplicationDbContext.RequireTenant"/>, <see cref="VoucherService"/>)
/// - spójność <see cref="RentalLifecycleService"/> (wydanie, zwrot, anulowanie wydanego sprzętu, licznik <c>HowManyRented</c>,
///   dowód braku blokady wiersza w PostgreSQL podczas zewnętrznego zwrotu Stripe, ślad audytowy i powiadomienia)
/// - odporność na współbieżne konflikty SSI <c>40001</c> (<see cref="PostgresSerializationRetry"/>) bez overbookingu
/// - tryby zapisu AI per-tenant (<see cref="AiWriteMode.Suggest"/> vs <see cref="AiWriteMode.AutoExecute"/>) z blokadą sfałszowanego <c>confirm=true</c>
/// - autoryzacja <see cref="RentalNotificationHub"/> po SignalR, brak enumeracji kont w <c>/api/auth/register</c>
///   oraz podpisany kryptograficznie <c>state</c> OAuth w <c>/api/google-calendar/callback</c>.
/// </summary>
[Collection("postgres")]
public sealed class Etap1HardeningPostgresTests
{
    private readonly PostgresFixture _pg;

    public Etap1HardeningPostgresTests(PostgresFixture pg) => _pg = pg;

    [Fact]
    public async Task RequireTenant_FailsClosed_OnNullOrEmptyTenant_AndIsolatesTenantQueries()
    {
        await _pg.ResetDataAsync();
        var factory = new RealPostgresDbContextFactory(_pg);

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        await using (var seed = _pg.CreateDbContext())
        {
            seed.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Wypożyczalnia A" },
                new Tenant { Id = tenantB, Name = "Wypożyczalnia B" });
            seed.Products.AddRange(
                new Product { Id = Guid.NewGuid(), TenantId = tenantA, Name = "Kajak A", Sku = "KA-1", DailyPrice = 80m, AvailableQuantity = 4 },
                new Product { Id = Guid.NewGuid(), TenantId = tenantB, Name = "Kajak B", Sku = "KB-1", DailyPrice = 90m, AvailableQuantity = 4 });
            await seed.SaveChangesAsync();
        }

        await using (var raw = _pg.CreateDbContext())
        {
            Action actNull = () => raw.RequireTenant(null);
            Action actEmpty = () => raw.RequireTenant(Guid.Empty);

            actNull.Should().Throw<UnauthorizedAccessException>();
            actEmpty.Should().Throw<UnauthorizedAccessException>();
        }

        Func<Task> factoryEmptyAct = async () => await factory.CreateTenantDbContextAsync(Guid.Empty);
        await factoryEmptyAct.Should().ThrowAsync<UnauthorizedAccessException>();

        await using (var scopedA = await factory.CreateTenantDbContextAsync(tenantA))
        {
            var products = await scopedA.Products.ToListAsync();
            products.Should().ContainSingle(p => p.Name == "Kajak A");
        }

        await using (var systemDb = _pg.CreateDbContext())
        {
            systemDb.RequireTenant(tenantA);
            systemDb.EnableSystemCrossTenantAccess();
            (await systemDb.Products.CountAsync()).Should().Be(2);
        }
    }

    [Fact]
    public async Task VoucherService_BlocksCrossTenantValidationAndRedemption_OnRealPostgres()
    {
        await _pg.ResetDataAsync();
        var factory = new RealPostgresDbContextFactory(_pg);
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var customerB = Guid.NewGuid();
        var rentalB = Guid.NewGuid();

        await using (var seed = _pg.CreateDbContext())
        {
            seed.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Voucher Shop A" },
                new Tenant { Id = tenantB, Name = "Voucher Shop B" });
            seed.Customers.Add(new Customer { Id = customerB, TenantId = tenantB, FullName = "Klient B", Email = "b@shop.test" });
            seed.Rentals.Add(new Rental
            {
                Id = rentalB,
                TenantId = tenantB,
                CustomerId = customerB,
                StartDateUtc = DateTime.UtcNow.AddDays(1),
                EndDateUtc = DateTime.UtcNow.AddDays(2),
                TotalAmount = 150m,
                Status = RentalStatus.Confirmed
            });
            await seed.SaveChangesAsync();
        }

        var voucherService = new VoucherService(factory, NullLogger<VoucherService>.Instance);
        var voucher = await voucherService.CreateAsync(tenantA, 200m, "Jan Kowalski", "jan@shop.test", expires: null, createdByUserId: null);

        var crossCheck = await voucherService.ValidateAsync(voucher.Code, CancellationToken.None, tenantB);
        crossCheck.IsValid.Should().BeFalse();

        var ownCheck = await voucherService.ValidateAsync(voucher.Code, CancellationToken.None, tenantA);
        ownCheck.IsValid.Should().BeTrue();
        ownCheck.RemainingBalance.Should().Be(200m);

        var crossRedeem = await voucherService.RedeemAsync(voucher.Id, rentalB, tenantB, 50m, CancellationToken.None);
        crossRedeem.Should().BeFalse();

        // Tworzymy wynajem w tenancie A i realizujemy częściowo voucher
        var customerA = Guid.NewGuid();
        var rentalA = Guid.NewGuid();
        await using (var seedA = _pg.CreateDbContext())
        {
            seedA.Customers.Add(new Customer { Id = customerA, TenantId = tenantA, FullName = "Klient A", Email = "a@shop.test" });
            seedA.Rentals.Add(new Rental
            {
                Id = rentalA,
                TenantId = tenantA,
                CustomerId = customerA,
                StartDateUtc = DateTime.UtcNow.AddDays(1),
                EndDateUtc = DateTime.UtcNow.AddDays(2),
                TotalAmount = 120m,
                Status = RentalStatus.Confirmed
            });
            await seedA.SaveChangesAsync();
        }

        var applied = await voucherService.RedeemAsync(voucher.Id, rentalA, tenantA, 75m, CancellationToken.None);
        applied.Should().BeTrue();

        await using var verify = await factory.CreateTenantDbContextAsync(tenantA);
        var reloaded = await verify.Vouchers.SingleAsync(v => v.Id == voucher.Id);
        reloaded.RemainingBalance.Should().Be(125m);
    }

    [Fact]
    public async Task RentalLifecycleService_IssueReturnAndCancel_MaintainsStockAuditAndExecutesRefundOutsideDbLock()
    {
        await _pg.ResetDataAsync();
        var factory = new RealPostgresDbContextFactory(_pg);

        var tenantId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var rentalId = Guid.NewGuid();
        var secondRentalId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var checkoutSessionId = Guid.NewGuid();
        var idempotencyKey = $"idem-{Guid.NewGuid():N}";

        await using (var seed = _pg.CreateDbContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Alpy Ski Rental" });
            seed.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, FullName = "Marek Narciarz", Email = "marek@ski.test" });
            seed.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenantId,
                Name = "Narty Atomic Redster",
                Sku = "SKI-ATOMIC-1",
                DailyPrice = 120m,
                AvailableQuantity = 5,
                HowManyRented = 0
            });
            seed.CheckoutSessions.Add(new CheckoutSession
            {
                Id = checkoutSessionId,
                IdempotencyKey = idempotencyKey,
                PayloadJson = "{}",
                StripeSessionId = "cs_test_1",
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                IsProcessed = true
            });
            seed.MarketplaceOrders.Add(new MarketplaceOrder
            {
                Id = orderId,
                OrderNumber = "RS-TEST-0001",
                CustomerId = customerId,
                CheckoutSessionId = checkoutSessionId,
                IdempotencyKey = idempotencyKey,
                StripeSessionId = "cs_test_1",
                PaymentIntentId = "pi_test_lock_probe",
                TotalAmount = 240m,
                DepositAmount = 300m,
                Currency = "PLN",
                Status = "Confirmed",
                PaymentStatus = "DepositPaid",
                PaidAtUtc = DateTime.UtcNow
            });
            seed.Rentals.AddRange(
                new Rental
                {
                    Id = rentalId,
                    TenantId = tenantId,
                    CustomerId = customerId,
                    MarketplaceOrderId = orderId,
                    StartDateUtc = DateTime.UtcNow.AddHours(-1),
                    EndDateUtc = DateTime.UtcNow.AddDays(2),
                    TotalAmount = 240m,
                    DepositAmount = 300m,
                    PaidAmount = 240m,
                    PaymentStatus = "Paid",
                    PaidAtUtc = DateTime.UtcNow,
                    DepositPaidAtUtc = DateTime.UtcNow,
                    PaymentIntentId = "pi_test_lock_probe",
                    ContractUrl = "contracts/test-1.pdf",
                    Status = RentalStatus.Confirmed
                },
                new Rental
                {
                    Id = secondRentalId,
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = DateTime.UtcNow.AddHours(-1),
                    EndDateUtc = DateTime.UtcNow.AddDays(1),
                    TotalAmount = 120m,
                    DepositAmount = 0m,
                    PaidAmount = 0m,
                    PaymentStatus = "Pending",
                    IsSmsConfirmed = true,
                    Status = RentalStatus.Confirmed
                });
            seed.RentalItems.AddRange(
                new RentalItem
                {
                    Id = Guid.NewGuid(),
                    RentalId = rentalId,
                    ProductId = productId,
                    Quantity = 2,
                    PricePerDay = 120m,
                    Subtotal = 240m
                },
                new RentalItem
                {
                    Id = Guid.NewGuid(),
                    RentalId = secondRentalId,
                    ProductId = productId,
                    Quantity = 1,
                    PricePerDay = 120m,
                    Subtotal = 120m
                });
            await seed.SaveChangesAsync();
        }

        var paymentGateway = new LockProbingPostgresPaymentGateway(_pg.ConnectionString, rentalId);
        var auditLogger = new DatabaseAuditLogger(
            factory,
            new FixedTenantProvider(tenantId),
            httpContextAccessor: null!,
            userManager: null!,
            NullLogger<DatabaseAuditLogger>.Instance);
        var trustCalculator = new CustomerTrustCalculator(factory);
        var notificationService = new RentalNotificationService(hubContext: null!, NullLogger<RentalNotificationService>.Instance);

        var receivedEvents = new List<RentalStatusChangedEvent>();
        using var sub = notificationService.Subscribe(tenantId, evt =>
        {
            receivedEvents.Add(evt);
        });

        var lifecycle = new RentalLifecycleService(
            factory,
            paymentGateway,
            trustCalculator,
            auditLogger,
            notificationService,
            NullLogger<RentalLifecycleService>.Instance);

        // 1. Zwrot PRZED wydaniem musi zostać odrzucony (brak IssuedAtUtc)
        var prematureReturn = await lifecycle.ReturnRentalAsync(new RentalReturnCommand(
            TenantId: tenantId,
            RentalId: rentalId,
            EquipmentCondition: "Good",
            DepositRefund: 300m));
        prematureReturn.Succeeded.Should().BeFalse();
        prematureReturn.ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);

        // 2. Wydanie sprzętu inkrementuje HowManyRented o 2 i loguje audyt
        var actorId = Guid.NewGuid();
        var issueResult = await lifecycle.IssueRentalAsync(new RentalIssueCommand(
            TenantId: tenantId,
            RentalId: rentalId,
            IssueNotes: "Krawędzie naostrzone",
            ActorUserId: actorId,
            ActorName: "pracownik@ski.test"));
        issueResult.Succeeded.Should().BeTrue();

        await using (var checkAfterIssue = await factory.CreateTenantDbContextAsync(tenantId))
        {
            var prod = await checkAfterIssue.Products.SingleAsync(p => p.Id == productId);
            prod.HowManyRented.Should().Be(2);
        }

        // 3. Zwrot sprzętu z kaucją: LockProbingPostgresPaymentGateway sprawdza NOWAIT lock na wierszu Rentals w trakcie RefundPaymentAsync!
        var returnResult = await lifecycle.ReturnRentalAsync(new RentalReturnCommand(
            TenantId: tenantId,
            RentalId: rentalId,
            EquipmentCondition: "Good",
            ReturnNotes: "Zwrot w terminie",
            DepositRefund: 300m,
            TimelinessScore: 10,
            ConditionScore: 9,
            CommunicationScore: 10,
            RateCustomer: true,
            ActorUserId: actorId,
            ActorName: "pracownik@ski.test"));

        returnResult.Succeeded.Should().BeTrue();
        returnResult.Refunded.Should().BeTrue();
        paymentGateway.WasRowUnlockedDuringStripeCall.Should().BeTrue(
            "zewnętrzne wywołanie HTTP Stripe nie może trzymać blokady FOR UPDATE / transakcji Serializable w PostgreSQL");

        await using (var checkAfterReturn = await factory.CreateTenantDbContextAsync(tenantId))
        {
            var prod = await checkAfterReturn.Products.SingleAsync(p => p.Id == productId);
            prod.HowManyRented.Should().Be(0);

            var rental = await checkAfterReturn.Rentals.SingleAsync(r => r.Id == rentalId);
            rental.Status.Should().Be(RentalStatus.Completed);
            rental.PaymentStatus.Should().Be("DepositRefunded");

            var order = await checkAfterReturn.MarketplaceOrders.SingleAsync(o => o.Id == orderId);
            order.RefundedDepositAmount.Should().Be(300m);
            order.Status.Should().Be("Completed");

            var audits = await checkAfterReturn.AuditLogs.OrderBy(a => a.Date).ToListAsync();
            audits.Select(a => a.Action).Should().Contain(["RentalIssued", "RentalReturned"]);
        }

        receivedEvents.Select(e => e.NewStatus).Should().ContainInOrder("Active", "Completed");

        // 4. Próba wydania bez wygenerowanej umowy i płatności musi zostać zablokowana przez RentalGuards,
        //    a anulowanie aktywnego (już wydanego) wynajmu z kaucją musi zwrócić kaucję i zwolnić HowManyRented do 0!
        var blockedIssue = await lifecycle.IssueRentalAsync(new RentalIssueCommand(tenantId, secondRentalId, "Wydanie bez umowy"));
        blockedIssue.Succeeded.Should().BeFalse();
        blockedIssue.ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);

        await using (var prepSecond = await factory.CreateTenantDbContextAsync(tenantId))
        {
            var sec = await prepSecond.Rentals.SingleAsync(r => r.Id == secondRentalId);
            sec.DepositAmount = 100m;
            sec.PaymentStatus = "DepositPaid";
            sec.DepositPaidAtUtc = DateTime.UtcNow;
            sec.PaymentIntentId = "pi_cancel_issued";
            sec.IssuedAtUtc = DateTime.UtcNow.AddMinutes(-15);
            sec.Status = RentalStatus.Active;

            var prod = await prepSecond.Products.SingleAsync(p => p.Id == productId);
            prod.HowManyRented = 1;
            await prepSecond.SaveChangesAsync();
        }

        var cancelIssued = await lifecycle.CancelRentalAsync(new RentalCancelCommand(
            RentalId: secondRentalId,
            CallerCustomerId: null,
            CallerIsStaff: true,
            CallerIsSuperAdmin: false,
            CallerStaffTenantId: tenantId,
            ActorUserId: actorId,
            ActorName: "pracownik@ski.test"));
        cancelIssued.Succeeded.Should().BeTrue();
        cancelIssued.Refunded.Should().BeTrue();

        await using (var finalCheck = await factory.CreateTenantDbContextAsync(tenantId))
        {
            (await finalCheck.Products.SingleAsync(p => p.Id == productId)).HowManyRented.Should().Be(0);
            (await finalCheck.Rentals.SingleAsync(r => r.Id == secondRentalId)).Status.Should().Be(RentalStatus.Cancelled);
        }
    }

    [Fact]
    public async Task PostgresSerializationRetry_ResolvesConcurrentSerializableHolds_WithoutOverbooking_OnRealPostgres()
    {
        await _pg.ResetDataAsync();
        var factory = new RealPostgresDbContextFactory(_pg);
        var tenantId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        await using (var seed = _pg.CreateDbContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Concurrent Hold Shop" });
            seed.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenantId,
                Name = "Deska SUP Race",
                Sku = "SUP-RACE-2",
                DailyPrice = 100m,
                AvailableQuantity = 2,
                IsActive = true,
                Available = true
            });
            await seed.SaveChangesAsync();
        }

        var startUtc = DateTime.UtcNow.AddDays(3);
        var endUtc = startUtc.AddDays(2);
        using var startGate = new ManualResetEventSlim(false);

        var tasks = Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            startGate.Wait();
            return await PostgresSerializationRetry.ExecuteConditionalAsync<bool>(
                factory,
                async (txDb, _, ct) =>
                {
                    var product = await txDb.Products.SingleAsync(p => p.Id == productId, ct);
                    var now = DateTime.UtcNow;
                    var activeHolds = await txDb.ReservationHolds
                        .Where(h => h.ProductId == productId && h.ExpiresAtUtc > now && h.EndDateUtc > startUtc && h.StartDateUtc < endUtc)
                        .SumAsync(h => (int?)h.Quantity, ct) ?? 0;

                    if (activeHolds + 1 > product.AvailableQuantity)
                        return (false, false);

                    txDb.ReservationHolds.Add(new ReservationHold
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantId,
                        ProductId = productId,
                        Quantity = 1,
                        StartDateUtc = startUtc,
                        EndDateUtc = endUtc,
                        CreatedAtUtc = now,
                        ExpiresAtUtc = now.AddMinutes(15),
                        SessionId = $"concurrent-session-{i:D2}-abcdefghijklmnop"
                    });
                    await txDb.SaveChangesAsync(ct);
                    return (true, true);
                },
                tenantId: tenantId,
                maxAttempts: 10);
        })).ToArray();

        startGate.Set();
        var outcomes = await Task.WhenAll(tasks);

        outcomes.Count(succeeded => succeeded).Should().Be(2);
        outcomes.Count(succeeded => !succeeded).Should().Be(6);

        await using var verify = await factory.CreateTenantDbContextAsync(tenantId);
        var persistedHolds = await verify.ReservationHolds.CountAsync();
        persistedHolds.Should().Be(2);
    }

    [Fact]
    public async Task WriteToolService_EnforcesPerTenantSuggestVsAutoExecute_BlocksForgedConfirm_AndAuditsToPostgres()
    {
        await _pg.ResetDataAsync();
        var factory = new RealPostgresDbContextFactory(_pg);
        var tenantSuggest = Guid.NewGuid();
        var tenantAuto = Guid.NewGuid();
        var customerSuggest = Guid.NewGuid();
        var customerAuto = Guid.NewGuid();
        var productAuto = Guid.NewGuid();
        var rentalAuto = Guid.NewGuid();
        var actorId = Guid.NewGuid();

        await using (var seed = _pg.CreateDbContext())
        {
            seed.Tenants.AddRange(
                new Tenant { Id = tenantSuggest, Name = "Suggest Shop", AiWriteMode = AiWriteMode.Suggest },
                new Tenant { Id = tenantAuto, Name = "Auto Shop", AiWriteMode = AiWriteMode.AutoExecute });
            seed.Customers.AddRange(
                new Customer { Id = customerSuggest, TenantId = tenantSuggest, FullName = "Anna Suggest", Email = "anna@suggest.test" },
                new Customer { Id = customerAuto, TenantId = tenantAuto, FullName = "Piotr Auto", Email = "piotr@auto.test" });
            seed.Products.Add(new Product
            {
                Id = productAuto,
                TenantId = tenantAuto,
                Name = "Rower Gravel",
                Sku = "GRV-1",
                DailyPrice = 110m,
                AvailableQuantity = 3,
                HowManyRented = 1
            });
            seed.Rentals.Add(new Rental
            {
                Id = rentalAuto,
                TenantId = tenantAuto,
                CustomerId = customerAuto,
                StartDateUtc = DateTime.UtcNow.AddDays(-1),
                EndDateUtc = DateTime.UtcNow.AddDays(1),
                IssuedAtUtc = DateTime.UtcNow.AddHours(-5),
                TotalAmount = 110m,
                PaidAmount = 110m,
                PaymentStatus = "Paid",
                Status = RentalStatus.Active
            });
            seed.RentalItems.Add(new RentalItem
            {
                Id = Guid.NewGuid(),
                RentalId = rentalAuto,
                ProductId = productAuto,
                Quantity = 1,
                PricePerDay = 110m,
                Subtotal = 110m
            });
            await seed.SaveChangesAsync();
        }

        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var auditLogger = new DatabaseAuditLogger(
            factory,
            new FixedTenantProvider(tenantSuggest),
            httpContextAccessor: null!,
            userManager: null!,
            NullLogger<DatabaseAuditLogger>.Instance);
        var lifecycle = new RentalLifecycleService(
            factory,
            new NoOpSuccessPaymentGateway(),
            new CustomerTrustCalculator(factory),
            auditLogger,
            new RentalNotificationService(hubContext: null!, NullLogger<RentalNotificationService>.Instance),
            NullLogger<RentalLifecycleService>.Instance);
        var smsSender = new ConsoleSmsSender();
        var writeTools = new WriteToolService(
            factory,
            lifecycle,
            smsSender,
            auditLogger,
            memoryCache,
            NullLogger<WriteToolService>.Instance);

        // 1. W trybie Suggest sfałszowane confirm=true w pierwszej turze (bez wcześniejszej propozycji w cache) MUSI zostać zablokowane!
        var forgedJson = await writeTools.UpdateCustomerNotesAsync(
            tenantSuggest,
            customerSuggest.ToString(),
            "Stały klient VIP",
            "append",
            confirm: true,
            actorUserId: actorId,
            actorName: "owner@suggest.test");

        using (var doc1 = JsonDocument.Parse(forgedJson))
        {
            doc1.RootElement.GetProperty("awaiting_confirmation").GetBoolean().Should().BeTrue();
        }

        await using (var checkDb = await factory.CreateTenantDbContextAsync(tenantSuggest))
        {
            (await checkDb.Customers.SingleAsync(c => c.Id == customerSuggest)).Notes.Should().BeNullOrEmpty();
        }

        // 2. Druga tura z confirm=true po wygenerowanej propozycji wykonuje zapis i odkłada AuditLog
        var confirmedJson = await writeTools.UpdateCustomerNotesAsync(
            tenantSuggest,
            customerSuggest.ToString(),
            "Stały klient VIP",
            "append",
            confirm: true,
            actorUserId: actorId,
            actorName: "owner@suggest.test");

        using (var doc2 = JsonDocument.Parse(confirmedJson))
        {
            doc2.RootElement.GetProperty("saved").GetBoolean().Should().BeTrue();
        }

        await using (var verifySuggest = await factory.CreateTenantDbContextAsync(tenantSuggest))
        {
            var cust = await verifySuggest.Customers.SingleAsync(c => c.Id == customerSuggest);
            cust.Notes.Should().Contain("Stały klient VIP");

            var actions = await verifySuggest.AuditLogs.Select(a => a.Action).ToListAsync();
            actions.Should().Contain(["AiWrite.Suggest.UpdateCustomerNotes", "AiWrite.Confirmed.UpdateCustomerNotes"]);
        }

        // 3. W trybie AutoExecute (tenantAuto) zwrot przez AI wykonuje się od razu w 1. turze (confirm=false) i dekrementuje HowManyRented!
        var autoReturnJson = await writeTools.MarkRentalReturnedAsync(
            tenantAuto,
            rentalAuto,
            "good",
            "Rower czysty i sprawny",
            confirm: false,
            actorUserId: actorId,
            actorName: "owner@auto.test");

        using (var doc3 = JsonDocument.Parse(autoReturnJson))
        {
            doc3.RootElement.GetProperty("saved").GetBoolean().Should().BeTrue();
            doc3.RootElement.GetProperty("mode").GetString().Should().Be(nameof(AiWriteMode.AutoExecute));
        }

        await using (var verifyAuto = await factory.CreateTenantDbContextAsync(tenantAuto))
        {
            var prod = await verifyAuto.Products.SingleAsync(p => p.Id == productAuto);
            prod.HowManyRented.Should().Be(0);

            var rental = await verifyAuto.Rentals.SingleAsync(r => r.Id == rentalAuto);
            rental.Status.Should().Be(RentalStatus.Completed);

            var autoActions = await verifyAuto.AuditLogs.Select(a => a.Action).ToListAsync();
            autoActions.Should().Contain(["RentalReturned", "AiWrite.AutoExecute.MarkRentalReturned"]);
        }

        // 4. Obrona przed single-turn prompt injection ([confirm:false, confirm:true] w jednym RequestId)
        // oraz przed podmianą payloadu (propozycja notatki A w turze 1 -> confirm=true z notatką B w turze 2).
        var customerInjected = Guid.NewGuid();
        await using (var seedInjected = _pg.CreateDbContext())
        {
            seedInjected.Customers.Add(new Customer
            {
                Id = customerInjected,
                TenantId = tenantSuggest,
                FullName = "Marek Bezpieczny",
                Email = "marek@suggest.test"
            });
            await seedInjected.SaveChangesAsync();
        }

        const string turn1ReqId = "req-single-turn-attack";
        var previewTurn1 = await writeTools.UpdateCustomerNotesAsync(
            tenantSuggest,
            customerInjected.ToString(),
            "Notatka A z podglądu",
            "append",
            confirm: false,
            actorUserId: actorId,
            actorName: "owner@suggest.test",
            requestId: turn1ReqId);
        JsonDocument.Parse(previewTurn1).RootElement.GetProperty("awaiting_confirmation").GetBoolean().Should().BeTrue();

        var sameTurnForgedConfirm = await writeTools.UpdateCustomerNotesAsync(
            tenantSuggest,
            customerInjected.ToString(),
            "Notatka A z podglądu",
            "append",
            confirm: true,
            actorUserId: actorId,
            actorName: "owner@suggest.test",
            requestId: turn1ReqId);
        JsonDocument.Parse(sameTurnForgedConfirm).RootElement.GetProperty("awaiting_confirmation").GetBoolean()
            .Should().BeTrue("confirm=true w tej samej turze (tym samym RequestId) musi zostać odrzucone");

        var swappedPayloadConfirm = await writeTools.UpdateCustomerNotesAsync(
            tenantSuggest,
            customerInjected.ToString(),
            "Podmieniona złośliwa notatka B",
            "append",
            confirm: true,
            actorUserId: actorId,
            actorName: "owner@suggest.test",
            requestId: "req-turn-2-swap");
        JsonDocument.Parse(swappedPayloadConfirm).RootElement.GetProperty("awaiting_confirmation").GetBoolean()
            .Should().BeTrue("confirm=true z innym payloadem niż pokazany w preview musi wymusić nowy preview");

        await using (var verifyUnchanged = await factory.CreateTenantDbContextAsync(tenantSuggest))
        {
            (await verifyUnchanged.Customers.SingleAsync(c => c.Id == customerInjected)).Notes.Should().BeNullOrEmpty();
        }

        var legitimateTurn3Confirm = await writeTools.UpdateCustomerNotesAsync(
            tenantSuggest,
            customerInjected.ToString(),
            "Podmieniona złośliwa notatka B",
            "append",
            confirm: true,
            actorUserId: actorId,
            actorName: "owner@suggest.test",
            requestId: "req-turn-3-explicit-user-ok");
        JsonDocument.Parse(legitimateTurn3Confirm).RootElement.GetProperty("saved").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task ReturnRentalAsync_PreservesPaidFeeStatusAfterFullDepositRefund_AndBlocksLateCancelFromOverwritingCompleted()
    {
        await _pg.ResetDataAsync();
        var factory = new RealPostgresDbContextFactory(_pg);
        var tenantId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var rentalId = Guid.NewGuid();

        await using (var seed = _pg.CreateDbContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Paid Return Shop" });
            seed.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, FullName = "Katarzyna Opłacona", Email = "kasia@paid.test" });
            seed.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenantId,
                Name = "Narty Atomic Redster",
                Sku = "SKI-RED-1",
                DailyPrice = 240m,
                AvailableQuantity = 4,
                HowManyRented = 1
            });
            seed.Rentals.Add(new Rental
            {
                Id = rentalId,
                TenantId = tenantId,
                CustomerId = customerId,
                StartDateUtc = DateTime.UtcNow.AddDays(-2),
                EndDateUtc = DateTime.UtcNow.AddDays(1),
                IssuedAtUtc = DateTime.UtcNow.AddDays(-2),
                TotalAmount = 240m,
                PaidAmount = 240m,
                DepositAmount = 150m,
                DepositPaidAtUtc = DateTime.UtcNow.AddDays(-2),
                PaymentStatus = "Paid",
                PaymentIntentId = "pi_paid_with_deposit",
                ContractUrl = "contracts/paid.pdf",
                Status = RentalStatus.Active
            });
            seed.RentalItems.Add(new RentalItem
            {
                Id = Guid.NewGuid(),
                RentalId = rentalId,
                ProductId = productId,
                Quantity = 1,
                PricePerDay = 240m,
                Subtotal = 240m
            });
            await seed.SaveChangesAsync();
        }

        var auditLogger = new DatabaseAuditLogger(
            factory,
            new FixedTenantProvider(tenantId),
            httpContextAccessor: null!,
            userManager: null!,
            NullLogger<DatabaseAuditLogger>.Instance);
        var lifecycle = new RentalLifecycleService(
            factory,
            new NoOpSuccessPaymentGateway(),
            new CustomerTrustCalculator(factory),
            auditLogger,
            new RentalNotificationService(hubContext: null!, NullLogger<RentalNotificationService>.Instance),
            NullLogger<RentalLifecycleService>.Instance);

        var returnResult = await lifecycle.ReturnRentalAsync(new RentalReturnCommand(
            TenantId: tenantId,
            RentalId: rentalId,
            EquipmentCondition: "ok",
            ReturnNotes: "Zwrot bez uwag",
            DepositRefund: 150m,
            DamageCharge: null));

        returnResult.Succeeded.Should().BeTrue();
        returnResult.Refunded.Should().BeTrue();

        var lateCancel = await lifecycle.CancelRentalAsync(new RentalCancelCommand(
            RentalId: rentalId,
            CallerCustomerId: customerId,
            CallerIsStaff: true,
            CallerIsSuperAdmin: false,
            CallerStaffTenantId: tenantId));
        lateCancel.Succeeded.Should().BeFalse();
        lateCancel.ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);

        await using var verify = await factory.CreateTenantDbContextAsync(tenantId);
        var completed = await verify.Rentals.SingleAsync(r => r.Id == rentalId);
        completed.Status.Should().Be(RentalStatus.Completed);
        completed.PaymentStatus.Should().Be("DepositRefunded");
        completed.PaidAmount.Should().Be(240m);
        completed.ReturnDepositRefund.Should().Be(150m);
        SportRental.Admin.Services.Guards.RentalGuards.GetPaidAmount(completed).Should().Be(240m);
        SportRental.Admin.Services.Guards.RentalGuards.IsRentalPaid(completed).Should().BeTrue();
        SportRental.Admin.Services.Guards.RentalGuards.GetOutstandingAmount(completed).Should().Be(0m);
        SportRental.Admin.Services.Guards.RentalGuards.IsDepositCollected(completed).Should().BeFalse();
    }

    [Fact]
    public async Task WebHost_SignalRHubAuth_RegisterAntiEnumeration_AndGoogleCalendarOAuthState_OnRealPostgres()
    {
        await _pg.ResetDataAsync();

        await using var appFactory = new PostgresWebApplicationFactory(_pg.ConnectionString);
        using var anonClient = appFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        ApplicationUser ownerA;
        ApplicationUser ownerB;
        ApplicationUser superAdmin;
        string tokenOwnerA;
        string tokenOwnerB;
        string tokenSuperAdmin;

        using (var scope = appFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var jwt = scope.ServiceProvider.GetRequiredService<JwtTokenService>();

            foreach (var role in new[] { RoleNames.Client, RoleNames.Owner, RoleNames.Employee, RoleNames.SuperAdmin })
            {
                if (!await roleManager.RoleExistsAsync(role))
                {
                    await roleManager.CreateAsync(new IdentityRole<Guid> { Name = role, NormalizedName = role.ToUpperInvariant() });
                }
            }

            db.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "SignalR Tenant A" },
                new Tenant { Id = tenantB, Name = "SignalR Tenant B" });
            await db.SaveChangesAsync();

            ownerA = new ApplicationUser { Id = Guid.NewGuid(), UserName = "ownera@test.pl", Email = "ownera@test.pl", EmailConfirmed = true, TenantId = tenantA };
            ownerB = new ApplicationUser { Id = Guid.NewGuid(), UserName = "ownerb@test.pl", Email = "ownerb@test.pl", EmailConfirmed = true, TenantId = tenantB };
            superAdmin = new ApplicationUser { Id = Guid.NewGuid(), UserName = "super@test.pl", Email = "super@test.pl", EmailConfirmed = true, TenantId = tenantA };

            (await userManager.CreateAsync(ownerA, "SafeOwnerPass123")).Succeeded.Should().BeTrue();
            (await userManager.AddToRoleAsync(ownerA, RoleNames.Owner)).Succeeded.Should().BeTrue();

            (await userManager.CreateAsync(ownerB, "SafeOwnerPass123")).Succeeded.Should().BeTrue();
            (await userManager.AddToRoleAsync(ownerB, RoleNames.Owner)).Succeeded.Should().BeTrue();

            (await userManager.CreateAsync(superAdmin, "SafeSuperPass123")).Succeeded.Should().BeTrue();
            (await userManager.AddToRoleAsync(superAdmin, RoleNames.SuperAdmin)).Succeeded.Should().BeTrue();

            tokenOwnerA = jwt.CreateUserToken(ownerA, tenantA, [RoleNames.Owner]).AccessToken;
            tokenOwnerB = jwt.CreateUserToken(ownerB, tenantB, [RoleNames.Owner]).AccessToken;
            tokenSuperAdmin = jwt.CreateUserToken(superAdmin, tenantA, [RoleNames.SuperAdmin]).AccessToken;
        }

        // --- A. SignalR Hub: niezalogowany odrzucony, Tenant A izolowany od Tenant B, SuperAdmin ma dostęp ---
        await using (var unauthHub = BuildHubConnection(appFactory, accessToken: null))
        {
            Func<Task> connectAnon = async () => await unauthHub.StartAsync();
            await connectAnon.Should().ThrowAsync<HttpRequestException>()
                .Where(ex => ex.StatusCode == HttpStatusCode.Unauthorized);
        }

        await using (var ownerAHub = BuildHubConnection(appFactory, tokenOwnerA))
        {
            await ownerAHub.StartAsync();
            await ownerAHub.InvokeAsync("JoinTenantGroup", tenantA.ToString());

            Func<Task> crossJoin = async () => await ownerAHub.InvokeAsync("JoinTenantGroup", tenantB.ToString());
            await crossJoin.Should().ThrowAsync<HubException>();
        }

        await using (var superHub = BuildHubConnection(appFactory, tokenSuperAdmin))
        {
            await superHub.StartAsync();
            await superHub.InvokeAsync("JoinTenantGroup", tenantB.ToString());
        }

        // --- B. /api/auth/register: brak enumeracji kont (identyczny kształt HTTP 200 dla nowego i istniejącego emaila) ---
        var regEmail = $"no-enum-{Guid.NewGuid():N}@example.test";
        var registerBody = new
        {
            Email = regEmail,
            Password = "ValidRegister123",
            FullName = "Katarzyna Testowa",
            PhoneNumber = "+48501602703",
            DocumentNumber = (string?)null,
            AcceptedTermsVersion = LegalDocumentVersions.Terms,
            AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy
        };

        var firstReg = await anonClient.PostAsJsonAsync("/api/auth/register", registerBody);
        firstReg.StatusCode.Should().Be(HttpStatusCode.OK);
        var firstJson = await firstReg.Content.ReadFromJsonAsync<JsonElement>();

        var secondReg = await anonClient.PostAsJsonAsync("/api/auth/register", registerBody);
        secondReg.StatusCode.Should().Be(HttpStatusCode.OK);
        var secondJson = await secondReg.Content.ReadFromJsonAsync<JsonElement>();

        firstJson.GetProperty("emailConfirmationRequired").GetBoolean().Should().BeTrue();
        secondJson.GetProperty("emailConfirmationRequired").GetBoolean().Should().BeTrue();
        firstJson.GetProperty("expiresIn").GetInt32().Should().Be(0);
        secondJson.GetProperty("expiresIn").GetInt32().Should().Be(0);
        secondJson.GetProperty("user").GetProperty("email").GetString().Should().Be(regEmail);

        await using (var verifyUsers = _pg.CreateDbContext())
        {
            var count = await verifyUsers.Users.CountAsync(u => u.NormalizedEmail == regEmail.ToUpperInvariant());
            count.Should().Be(1);
        }

        // --- C. /api/google-calendar/callback: wymaga autoryzacji i kryptograficznie podpisanego state ---
        var anonCallback = await anonClient.GetAsync($"/api/google-calendar/callback?code=fake&state={tenantA:N}");
        anonCallback.StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Found);
        if (anonCallback.StatusCode == HttpStatusCode.Found)
        {
            anonCallback.Headers.Location!.ToString().Should().Contain("/Account/Login");
        }

        using var ownerAClient = appFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        ownerAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenOwnerA);

        var unsignedStateResp = await ownerAClient.GetAsync($"/api/google-calendar/callback?code=fake&state={tenantA:N}");
        unsignedStateResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var connectResp = await ownerAClient.GetAsync("/api/google-calendar/connect");
        connectResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = connectResp.Headers.Location!.ToString();
        var stateParam = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(location).Query)["state"].ToString();
        stateParam.Should().NotBeNullOrWhiteSpace();
        stateParam.Should().NotBe(tenantA.ToString("N"));

        // Owner B nie może użyć podpisanego state wygenerowanego dla Ownera A!
        using var ownerBClient = appFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        ownerBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenOwnerB);

        var replayByOwnerB = await ownerBClient.GetAsync($"/api/google-calendar/callback?code=fake&state={Uri.EscapeDataString(stateParam)}");
        replayByOwnerB.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private static HubConnection BuildHubConnection(WebApplicationFactory<Program> factory, string? accessToken)
    {
        var hubUrl = string.IsNullOrWhiteSpace(accessToken)
            ? "https://localhost/hubs/rentals"
            : $"https://localhost/hubs/rentals?access_token={Uri.EscapeDataString(accessToken)}";

        return new HubConnectionBuilder()
            .WithUrl(hubUrl, options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
            })
            .Build();
    }

    private sealed class PostgresWebApplicationFactory(string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["Email:Smtp:Enabled"] = "false",
                    ["Sms:Provider"] = "Console",
                    ["BackgroundServices:Enabled"] = "false",
                    ["GoogleOAuth:ClientId"] = "test-google-client-id.apps.googleusercontent.com",
                    ["GoogleOAuth:ClientSecret"] = "test-google-client-secret"
                });
            });
        }
    }

    private sealed class RealPostgresDbContextFactory(PostgresFixture pg) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => pg.CreateUnscopedDbContext();

        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(pg.CreateUnscopedDbContext());
    }

    private sealed class FixedTenantProvider(Guid tenantId) : ITenantProvider
    {
        public Guid? GetCurrentTenantId() => tenantId;
    }

    private sealed class NoOpSuccessPaymentGateway : IPaymentGateway
    {
        public Task<PaymentIntentDto> CreatePaymentIntentAsync(Guid tenantId, decimal amount, decimal depositAmount, string currency, Dictionary<string, string>? metadata = null) =>
            Task.FromResult(new PaymentIntentDto { Id = "pi_noop", Status = "succeeded", Amount = amount, DepositAmount = depositAmount, Currency = currency });

        public Task<PaymentIntentDto?> GetPaymentIntentAsync(Guid tenantId, string id) =>
            Task.FromResult<PaymentIntentDto?>(new PaymentIntentDto { Id = id, Status = "succeeded" });

        public Task<bool> CapturePaymentAsync(Guid tenantId, string id) => Task.FromResult(true);

        public Task<bool> CancelPaymentAsync(Guid tenantId, string id) => Task.FromResult(true);

        public Task<bool> RefundPaymentAsync(Guid tenantId, string id, decimal? amount = null, string? reason = null, string? idempotencyKey = null) =>
            Task.FromResult(true);
    }

    /// <summary>
    /// Prawdziwa sonda PostgreSQL: w momencie wywołania <see cref="RefundPaymentAsync"/> otwiera
    /// niezależne połączenie do bazy i wykonuje <c>SELECT "Id" FROM "Rentals" WHERE "Id" = @id FOR UPDATE NOWAIT</c>.
    /// Gdyby <see cref="RentalLifecycleService"/> trzymał otwartą transakcję z blokadą wiersza podczas wywołania Stripe,
    /// PostgreSQL natychmiast rzuciłby <c>55P03 (lock_not_available)</c>.
    /// </summary>
    private sealed class LockProbingPostgresPaymentGateway(string connectionString, Guid probedRentalId) : IPaymentGateway
    {
        public bool WasRowUnlockedDuringStripeCall { get; private set; }

        public Task<PaymentIntentDto> CreatePaymentIntentAsync(Guid tenantId, decimal amount, decimal depositAmount, string currency, Dictionary<string, string>? metadata = null) =>
            Task.FromResult(new PaymentIntentDto { Id = "pi_probe", Status = "succeeded", Amount = amount, DepositAmount = depositAmount, Currency = currency });

        public Task<PaymentIntentDto?> GetPaymentIntentAsync(Guid tenantId, string id) =>
            Task.FromResult<PaymentIntentDto?>(new PaymentIntentDto { Id = id, Status = "succeeded" });

        public Task<bool> CapturePaymentAsync(Guid tenantId, string id) => Task.FromResult(true);

        public Task<bool> CancelPaymentAsync(Guid tenantId, string id) => Task.FromResult(true);

        public async Task<bool> RefundPaymentAsync(Guid tenantId, string id, decimal? amount = null, string? reason = null, string? idempotencyKey = null)
        {
            await using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT \"Id\" FROM \"Rentals\" WHERE \"Id\" = @id FOR UPDATE NOWAIT;";
                cmd.Parameters.AddWithValue("id", probedRentalId);
                var found = await cmd.ExecuteScalarAsync();
                WasRowUnlockedDuringStripeCall = found is Guid g && g == probedRentalId;
            }
            await tx.RollbackAsync();
            return true;
        }
    }
}
