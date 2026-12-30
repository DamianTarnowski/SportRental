using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using SportRental.Admin.Hubs;
using SportRental.Admin.Payments;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Auth;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Storage;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;
using SportRental.Shared.Models;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

/// <summary>
/// Testy integracyjne Etapu 18 na prawdziwym PostgreSQL 17 (weryfikacja poprawek po audycie Claude Opus 5.5):
/// - <c>InvoiceService</c> + migracja <c>IX_Invoices_TenantId_RentalId</c>: 12 równoległych wywołań <c>CreateForRentalAsync</c>
///   dla TEGO SAMEGO <c>RentalId</c> tworzy dokładnie jedną fakturę <c>FV/{YYYY}/0001</c> i nie „spala” kolejnego numeru
///   w <c>InvoiceCounters</c> (drugi wynajem dostaje <c>FV/{YYYY}/0002</c>), a unikalny indeks bazodanowy blokuje duplikaty SQL.
/// - <c>RentalLifecycleService.DeleteRentalAsync</c>: przywraca saldo <c>Voucher</c> (<c>FullyRedeemed -> Active</c>) i zmniejsza
///   <c>DiscountCode.UsedCount</c> przy usuwaniu niezrealizowanego wynajmu, wysyła <c>DELETE</c> do Google Calendar przed usunięciem
///   wiersza <c>GoogleCalendarEvents</c>, a dla zakończonego (<c>Completed</c>) wynajmu rozliczonego voucherem blokuje twarde usunięcie,
///   chroniąc księgę sald kart podarunkowych.
/// - <c>GoogleCalendarService</c> + endpointy OAuth + <c>StripePaymentGateway.VerifyTenantOwnership</c> + idempotentny <c>POST /api/rentals</c>:
///   blokada egressu OAuth (<c>403</c> / <c>0</c> zapytań HTTP) dla <c>Tenant.IsDemo</c>, sanityzacja kodów błędów callbacku OAuth,
///   poprawne dopasowanie CSV <c>tenant_ids</c> dla wielotenantowych zamówień marketplace oraz pełne echo <c>DiscountAmount</c>/<c>VoucherAmount</c>
///   przy powtórzeniu klucza idempotentności.
/// </summary>
[Collection("postgres")]
public sealed class Etap18ReviewHardeningPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task InvoiceService_ConcurrentSameRental_CreatesSingleInvoice_WithoutBurningSequenceNumbers()
    {
        await pg.ResetDataAsync();
        var factory = new RealPostgresDbContextFactory(pg);
        var tempStorageDir = Path.Combine(Path.GetTempPath(), $"sr-etap18-inv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStorageDir);

        try
        {
            var storageConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:RootPath"] = tempStorageDir })
                .Build();
            var storage = new AppDataFileStorage(storageConfig);

            var tenantA = Guid.NewGuid();
            var customerId = Guid.NewGuid();
            var productId = Guid.NewGuid();
            var rental1 = Guid.NewGuid();
            var rental2 = Guid.NewGuid();

            await using (var seed = pg.CreateDbContext())
            {
                seed.EnableSystemCrossTenantAccess();
                seed.Tenants.Add(new Tenant { Id = tenantA, Name = "Tatra Ski Rent", IsDemo = false });
                seed.CompanyInfos.Add(new CompanyInfo
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantA,
                    Name = "Tatra Ski Rent Sp. z o.o.",
                    NIP = "7360009988",
                    Address = "ul. Krupówki 10",
                    PostalCode = "34-500",
                    City = "Zakopane",
                    Email = "faktury@tatraski.example.test",
                    CreatedAtUtc = DateTime.UtcNow,
                    UpdatedAtUtc = DateTime.UtcNow
                });
                seed.Customers.Add(new Customer
                {
                    Id = customerId,
                    TenantId = tenantA,
                    FullName = "Piotr Zieliński",
                    Email = "piotr@klient.example.test",
                    PhoneNumber = "+48600111222"
                });
                seed.Products.Add(new Product
                {
                    Id = productId,
                    TenantId = tenantA,
                    Name = "Narty Atomic Redster",
                    Sku = "SKU-ATOMIC-1",
                    Category = "Narty",
                    DailyPrice = 200m,
                    AvailableQuantity = 5,
                    IsActive = true,
                    Available = true
                });

                var nowUtc = DateTime.UtcNow;
                foreach (var rId in new[] { rental1, rental2 })
                {
                    seed.Rentals.Add(new Rental
                    {
                        Id = rId,
                        TenantId = tenantA,
                        CustomerId = customerId,
                        StartDateUtc = nowUtc.AddHours(2),
                        EndDateUtc = nowUtc.AddDays(2),
                        TotalAmount = 400m,
                        PaidAmount = 400m,
                        PaymentStatus = "Paid",
                        PaidAtUtc = nowUtc,
                        Status = RentalStatus.Confirmed,
                        Items =
                        [
                            new RentalItem
                            {
                                Id = Guid.NewGuid(),
                                RentalId = rId,
                                ProductId = productId,
                                Quantity = 1,
                                PricePerDay = 200m,
                                Subtotal = 400m
                            }
                        ]
                    });
                }

                await seed.SaveChangesAsync();
            }

            var invoiceService = new InvoiceService(factory, storage, NullLogger<InvoiceService>.Instance);
            var expectedYear = PolishTimeZone.Now.Year;

            // 12 równoległych żądań wystawienia faktury dla TEGO SAMEGO wynajmu (dwuklik / równolegle UI + API)
            using var gate = new ManualResetEventSlim(false);
            var concurrentTasks = Enumerable.Range(0, 12)
                .Select(_ => Task.Run(async () =>
                {
                    gate.Wait();
                    return await invoiceService.CreateForRentalAsync(rental1, tenantA);
                }))
                .ToArray();

            gate.Set();
            var results = await Task.WhenAll(concurrentTasks);

            results.Select(i => i.Id).Distinct().Should().ContainSingle("jeden wynajem może mieć tylko jedną fakturę VAT");
            results[0].Number.Should().Be($"FV/{expectedYear}/0001");

            // Kolejny wynajem dostaje dokładnie FV/{YYYY}/0002 — żaden numer z puli nie został spalony przez wyścig
            var secondInvoice = await invoiceService.CreateForRentalAsync(rental2, tenantA);
            secondInvoice.Number.Should().Be($"FV/{expectedYear}/0002");

            // Weryfikacja unikalnego indeksu IX_Invoices_TenantId_RentalId bezpośrednio w bazie PostgreSQL
            await using var verifyDb = pg.CreateDbContext();
            verifyDb.RequireTenant(tenantA);
            var countForRental1 = await verifyDb.Invoices.CountAsync(i => i.RentalId == rental1);
            countForRental1.Should().Be(1);

            verifyDb.Invoices.Add(new Invoice
            {
                Id = Guid.NewGuid(),
                TenantId = tenantA,
                RentalId = rental1,
                CustomerId = customerId,
                Number = $"FV/{expectedYear}/9999",
                IssuedAtUtc = DateTime.UtcNow,
                DueAtUtc = DateTime.UtcNow.AddDays(14),
                NetAmount = 100m,
                VatAmount = 23m,
                GrossAmount = 123m,
                VatRate = "23%",
                Status = InvoiceStatus.Issued
            });

            var duplicateAct = async () => await verifyDb.SaveChangesAsync();
            await duplicateAct.Should().ThrowAsync<DbUpdateException>("indeks unikalny (TenantId, RentalId) blokuje duplikat na poziomie PostgreSQL");
        }
        finally
        {
            try { Directory.Delete(tempStorageDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task RentalLifecycle_DeleteRentalAsync_RestoresVoucherAndDiscount_DeletesGoogleCalendarEvent_AndProtectsCompletedVoucherLedger()
    {
        await pg.ResetDataAsync();
        var tempStorageDir = Path.Combine(Path.GetTempPath(), $"sr-etap18-del-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStorageDir);

        try
        {
            var calendarHandler = new RecordingGoogleCalendarHandler();
            await using var appFactory = new Etap18WebAppFactory(
                pg.ConnectionString,
                calendarHandler,
                new Dictionary<string, string?>
                {
                    ["Storage:Provider"] = "AppData",
                    ["Storage:RootPath"] = tempStorageDir,
                    ["GoogleOAuth:ClientId"] = "test-client-id.apps.googleusercontent.com",
                    ["GoogleOAuth:ClientSecret"] = "test-client-secret"
                });

            using var scope = appFactory.Services.CreateScope();
            var gcalService = (GoogleCalendarService)scope.ServiceProvider.GetRequiredService<IGoogleCalendarService>();
            var lifecycle = scope.ServiceProvider.GetRequiredService<IRentalLifecycleService>();

        var tenantA = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var discountId = Guid.NewGuid();
        var voucher1Id = Guid.NewGuid();
        var voucher2Id = Guid.NewGuid();
        var confirmedRentalId = Guid.NewGuid();
        var completedRentalId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(PolishTimeZone.Today);

        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            seed.Tenants.Add(new Tenant { Id = tenantA, Name = "Mazury Water Sport", IsDemo = false });
            seed.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = tenantA,
                FullName = "Katarzyna Nowak",
                Email = "katarzyna@klient.example.test",
                PhoneNumber = "+48505333444"
            });
            seed.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenantA,
                Name = "Deska SUP Starboard",
                Sku = "SKU-SUP-1",
                Category = "Wodne",
                DailyPrice = 100m,
                AvailableQuantity = 4,
                IsActive = true,
                Available = true
            });
            seed.DiscountCodes.Add(new DiscountCode
            {
                Id = discountId,
                TenantId = tenantA,
                Code = "LATO25",
                Type = DiscountType.FixedAmount,
                Value = 25m,
                MaxUses = 1,
                UsedCount = 1,
                ValidFrom = today.AddDays(-2),
                ValidTo = today.AddDays(30),
                IsActive = true
            });
            seed.Vouchers.AddRange(
                new Voucher
                {
                    Id = voucher1Id,
                    TenantId = tenantA,
                    Code = "VCH-DEL-RESTORE1",
                    InitialBalance = 120m,
                    RemainingBalance = 0m,
                    Status = VoucherStatus.FullyRedeemed,
                    ExpiresAt = today.AddMonths(2),
                    CreatedAtUtc = DateTime.UtcNow
                },
                new Voucher
                {
                    Id = voucher2Id,
                    TenantId = tenantA,
                    Code = "VCH-DEL-PROTECT2",
                    InitialBalance = 100m,
                    RemainingBalance = 20m,
                    Status = VoucherStatus.Active,
                    ExpiresAt = today.AddMonths(2),
                    CreatedAtUtc = DateTime.UtcNow
                });

            seed.GoogleCalendarConfigs.Add(new GoogleCalendarConfig
            {
                Id = Guid.NewGuid(),
                TenantId = tenantA,
                CalendarId = "primary",
                RefreshToken = gcalService.ProtectRefreshToken(tenantA, "1//09-delete-gcal-token"),
                ConnectedEmail = "mazury@watersport.example.test",
                IsActive = true
            });

            var nowUtc = DateTime.UtcNow;
            seed.Rentals.AddRange(
                new Rental
                {
                    Id = confirmedRentalId,
                    TenantId = tenantA,
                    CustomerId = customerId,
                    StartDateUtc = nowUtc.AddDays(1),
                    EndDateUtc = nowUtc.AddDays(3),
                    TotalAmount = 175m,
                    PaidAmount = 120m,
                    PaymentStatus = "DepositPaid",
                    PaymentMethod = "Voucher",
                    Status = RentalStatus.Confirmed,
                    Items =
                    [
                        new RentalItem
                        {
                            Id = Guid.NewGuid(),
                            RentalId = confirmedRentalId,
                            ProductId = productId,
                            Quantity = 1,
                            PricePerDay = 100m,
                            Subtotal = 200m
                        }
                    ]
                },
                new Rental
                {
                    Id = completedRentalId,
                    TenantId = tenantA,
                    CustomerId = customerId,
                    StartDateUtc = nowUtc.AddDays(-3),
                    EndDateUtc = nowUtc.AddDays(-1),
                    IssuedAtUtc = nowUtc.AddDays(-3),
                    ReturnedAtUtc = nowUtc.AddDays(-1),
                    TotalAmount = 80m,
                    PaidAmount = 80m,
                    PaymentStatus = "Paid",
                    PaymentMethod = "Voucher",
                    Status = RentalStatus.Completed
                });

            seed.DiscountRedemptions.Add(new DiscountRedemption
            {
                Id = Guid.NewGuid(),
                TenantId = tenantA,
                DiscountCodeId = discountId,
                RentalId = confirmedRentalId,
                AppliedAmount = 25m,
                RedeemedAtUtc = nowUtc
            });
            seed.VoucherRedemptions.AddRange(
                new VoucherRedemption
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantA,
                    VoucherId = voucher1Id,
                    RentalId = confirmedRentalId,
                    Amount = 120m,
                    RedeemedAtUtc = nowUtc
                },
                new VoucherRedemption
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantA,
                    VoucherId = voucher2Id,
                    RentalId = completedRentalId,
                    Amount = 80m,
                    RedeemedAtUtc = nowUtc.AddDays(-3)
                });
            seed.GoogleCalendarEvents.Add(new GoogleCalendarEvent
            {
                Id = Guid.NewGuid(),
                TenantId = tenantA,
                RentalId = confirmedRentalId,
                EventId = "gcal-delete-target-42",
                CreatedAtUtc = nowUtc
            });

            await seed.SaveChangesAsync();
        }

        // 1. Twarde usunięcie niezrealizowanego wynajmu (Confirmed) usuwa event z Google Calendar i przywraca salda
        var deleteConfirmed = await lifecycle.DeleteRentalAsync(
            new RentalDeleteCommand(tenantA, confirmedRentalId, Guid.NewGuid(), "OwnerMazury"));
        deleteConfirmed.Succeeded.Should().BeTrue();

        calendarHandler.CalendarRequests.Should().ContainSingle(req =>
            req.Method == HttpMethod.Delete &&
            req.Url.EndsWith("/events/gcal-delete-target-42", StringComparison.Ordinal));

        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.RequireTenant(tenantA);
            (await verifyDb.Rentals.AnyAsync(r => r.Id == confirmedRentalId)).Should().BeFalse();
            (await verifyDb.GoogleCalendarEvents.AnyAsync(e => e.RentalId == confirmedRentalId)).Should().BeFalse();
            (await verifyDb.VoucherRedemptions.AnyAsync(vr => vr.RentalId == confirmedRentalId)).Should().BeFalse();
            (await verifyDb.DiscountRedemptions.AnyAsync(dr => dr.RentalId == confirmedRentalId)).Should().BeFalse();

            var restoredVoucher = await verifyDb.Vouchers.SingleAsync(v => v.Id == voucher1Id);
            restoredVoucher.RemainingBalance.Should().Be(120m);
            restoredVoucher.Status.Should().Be(VoucherStatus.Active);

            var restoredDiscount = await verifyDb.DiscountCodes.SingleAsync(d => d.Id == discountId);
            restoredDiscount.UsedCount.Should().Be(0);

            (await verifyDb.AuditLogs.AnyAsync(a => a.Action == "DeleteRental" && a.EntityId == confirmedRentalId))
                .Should().BeTrue();
        }

        // 2. Zakończony (Completed) wynajem rozliczony voucherem NIE może zostać twardo usunięty (ochrona spójności księgi sald)
        var deleteCompleted = await lifecycle.DeleteRentalAsync(
            new RentalDeleteCommand(tenantA, completedRentalId, Guid.NewGuid(), "OwnerMazury"));
        deleteCompleted.Succeeded.Should().BeFalse();
        deleteCompleted.ErrorKind.Should().Be(RentalOperationErrorKind.Conflict);

        await using (var verifyLedgerDb = pg.CreateDbContext())
        {
            verifyLedgerDb.RequireTenant(tenantA);
            var v2 = await verifyLedgerDb.Vouchers.SingleAsync(v => v.Id == voucher2Id);
            var sumRedeemed = await verifyLedgerDb.VoucherRedemptions
                .Where(vr => vr.VoucherId == voucher2Id)
                .SumAsync(vr => vr.Amount);
            (v2.InitialBalance - v2.RemainingBalance).Should().Be(sumRedeemed);
        }
        }
        finally
        {
            try { Directory.Delete(tempStorageDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public async Task GoogleCalendar_DemoTenantOAuthEgress_IsBlockedEndToEnd_AndStripeMetadataCsvOwnership_MatchesMultiTenantOrders()
    {
        await pg.ResetDataAsync();

        var tempStorageDir = Path.Combine(Path.GetTempPath(), $"sr-etap18-api-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStorageDir);

        try
        {
            var demoTenant = Guid.NewGuid();
            var realTenantA = Guid.NewGuid();
            var realTenantB = Guid.NewGuid();
            var foreignTenant = Guid.NewGuid();
            var productId = Guid.NewGuid();
            var customerId = Guid.NewGuid();
            var discountId = Guid.NewGuid();

            // 1. Weryfikacja StripePaymentGateway.VerifyTenantOwnership dla pojedynczego tenant_id oraz CSV tenant_ids
            var csvMetadata = new Dictionary<string, string>
            {
                ["tenant_ids"] = $"{realTenantA},{realTenantB}"
            };
            StripePaymentGateway.VerifyTenantOwnership(csvMetadata, realTenantA).Should().BeTrue();
            StripePaymentGateway.VerifyTenantOwnership(csvMetadata, realTenantB).Should().BeTrue();
            StripePaymentGateway.VerifyTenantOwnership(csvMetadata, foreignTenant).Should().BeFalse();
            StripePaymentGateway.VerifyTenantOwnership(
                new Dictionary<string, string> { ["tenant_id"] = Guid.Empty.ToString() },
                realTenantA).Should().BeFalse("pusty GUID w metadanych nie może autoryzować zwrotu konkretnego tenanta");
            StripePaymentGateway.VerifyTenantOwnership((IReadOnlyDictionary<string, string>?)null, realTenantA).Should().BeFalse();
            StripePaymentGateway.VerifyTenantOwnership(csvMetadata, Guid.Empty).Should().BeTrue();

            // 2. End-to-end przez WebApplicationFactory: blokada egressu OAuth dla IsDemo + sanityzacja ?error= + idempotentny POST /api/rentals
            var calendarHandler = new RecordingGoogleCalendarHandler();
            await using var appFactory = new Etap18WebAppFactory(
                pg.ConnectionString,
                calendarHandler,
                new Dictionary<string, string?>
                {
                    ["Storage:Provider"] = "AppData",
                    ["Storage:RootPath"] = tempStorageDir,
                    ["GoogleOAuth:ClientId"] = "test-client-id.apps.googleusercontent.com",
                    ["GoogleOAuth:ClientSecret"] = "test-client-secret"
                });

            ApplicationUser demoOwner;
            ApplicationUser realOwner;
            Voucher voucher;

            using (var scope = appFactory.Services.CreateScope())
            {
                var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                foreach (var role in new[] { RoleNames.SuperAdmin, RoleNames.Owner, RoleNames.Employee, RoleNames.Client })
                {
                    if (!await roleManager.RoleExistsAsync(role))
                        await roleManager.CreateAsync(new IdentityRole<Guid> { Name = role, NormalizedName = role.ToUpperInvariant() });
                }

                var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                demoOwner = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "demo+owner@rentspot.demo",
                    Email = "demo+owner@rentspot.demo",
                    EmailConfirmed = true,
                    TenantId = demoTenant
                };
                (await userManager.CreateAsync(demoOwner, "DemoPass!2026#1")).Succeeded.Should().BeTrue();
                await userManager.AddToRoleAsync(demoOwner, RoleNames.Owner);

                realOwner = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "owner@realrent.example.test",
                    Email = "owner@realrent.example.test",
                    EmailConfirmed = true,
                    TenantId = realTenantA
                };
                (await userManager.CreateAsync(realOwner, "RealPass!2026#1")).Succeeded.Should().BeTrue();
                await userManager.AddToRoleAsync(realOwner, RoleNames.Owner);

                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                db.EnableSystemCrossTenantAccess();
                db.Tenants.AddRange(
                    new Tenant { Id = demoTenant, Name = "Demo Sport Rent", IsDemo = true },
                    new Tenant { Id = realTenantA, Name = "Real Sport Rent", IsDemo = false });
                db.TenantUsers.AddRange(
                    new TenantUser { Id = Guid.NewGuid(), TenantId = demoTenant, UserId = demoOwner.Id, Role = RoleNames.Owner },
                    new TenantUser { Id = Guid.NewGuid(), TenantId = realTenantA, UserId = realOwner.Id, Role = RoleNames.Owner });

                var gcalImpl = (GoogleCalendarService)scope.ServiceProvider.GetRequiredService<IGoogleCalendarService>();
                db.GoogleCalendarConfigs.Add(new GoogleCalendarConfig
                {
                    Id = Guid.NewGuid(),
                    TenantId = demoTenant,
                    CalendarId = "primary",
                    RefreshToken = gcalImpl.ProtectRefreshToken(demoTenant, "1//demo-should-never-egress"),
                    ConnectedEmail = "demo@rentspot.demo",
                    IsActive = true
                });

                var today = DateOnly.FromDateTime(PolishTimeZone.Today);
                db.Customers.Add(new Customer
                {
                    Id = customerId,
                    TenantId = realTenantA,
                    FullName = "Marek Kaczmarek",
                    Email = "marek@realrent.example.test",
                    PhoneNumber = "+48509888777"
                });
                db.Products.Add(new Product
                {
                    Id = productId,
                    TenantId = realTenantA,
                    Name = "Rower Gravel Canyon",
                    Sku = "SKU-GRAVEL-1",
                    Category = "Rowery",
                    DailyPrice = 150m,
                    AvailableQuantity = 3,
                    IsActive = true,
                    Available = true
                });
                db.DiscountCodes.Add(new DiscountCode
                {
                    Id = discountId,
                    TenantId = realTenantA,
                    Code = "START30",
                    Type = DiscountType.FixedAmount,
                    Value = 30m,
                    MaxUses = 5,
                    UsedCount = 0,
                    ValidFrom = today.AddDays(-1),
                    ValidTo = today.AddDays(14),
                    IsActive = true
                });

                await db.SaveChangesAsync();

                var voucherSvc = scope.ServiceProvider.GetRequiredService<IVoucherService>();
                voucher = await voucherSvc.CreateAsync(realTenantA, 50m, "Marek Kaczmarek", "marek@realrent.example.test", today.AddMonths(1), realOwner.Id);

                // Bezpośrednie wywołania serwisu dla IsDemo: Connect rzuca wyjątek, Disconnect czyści lokalnie — 0 wywołań HTTP
                var connectDemoAct = async () => await gcalImpl.ConnectTenantAsync(demoTenant, "fake-code", "https://localhost/api/google-calendar/callback");
                await connectDemoAct.Should().ThrowAsync<InvalidOperationException>();
                await gcalImpl.DisconnectTenantAsync(demoTenant);
                calendarHandler.TotalOutboundRequests.Should().Be(0, "tenant demo nigdy nie może wykonać żądania HTTP do Google OAuth");
            }

            string demoOwnerJwt;
            string realOwnerJwt;
            using (var jwtScope = appFactory.Services.CreateScope())
            {
                var jwt = jwtScope.ServiceProvider.GetRequiredService<JwtTokenService>();
                demoOwnerJwt = jwt.CreateUserToken(demoOwner, demoTenant, [RoleNames.Owner]).AccessToken;
                realOwnerJwt = jwt.CreateUserToken(realOwner, realTenantA, [RoleNames.Owner]).AccessToken;
            }

            using var client = appFactory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"),
                AllowAutoRedirect = false
            });

            // Demo Owner na /api/google-calendar/connect oraz /api/realtime/function/* dostaje 403 Forbidden
            using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/google-calendar/connect"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", demoOwnerJwt);
                var resp = await client.SendAsync(req);
                resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }

            using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/realtime/function/get_today_rentals")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            })
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", demoOwnerJwt);
                var resp = await client.SendAsync(req);
                resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }

            // POST /api/chat/feedback odrzuca niepoprawny JSON w ContextJson kodem 400 zamiast wyjątku jsonb 22P02 w PostgreSQL
            using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/chat/feedback")
            {
                Content = JsonContent.Create(new
                {
                    message = "Test zgłoszenia z niepoprawnym JSON",
                    type = "bug",
                    contextJson = "{invalid-json"
                })
            })
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", realOwnerJwt);
                var resp = await client.SendAsync(req);
                resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }

            // ChatPersistenceService wymaga zgodnego TenantId i nie zwiększa licznika rozmowy innego tenanta
            using (var chatScope = appFactory.Services.CreateScope())
            {
                var chatPersistence = chatScope.ServiceProvider.GetRequiredService<SportRental.Admin.Services.Chat.ChatPersistenceService>();
                var convId = await chatPersistence.GetOrCreateConversationAsync(realTenantA, realOwner.Id.ToString(), realOwner.Email, RoleNames.Owner, "text");
                convId.Should().NotBe(Guid.Empty);

                // Próba zapisu wiadomości pod cudzym tenantId nie może zmodyfikować MessageCount rozmowy realTenantA
                await chatPersistence.SaveMessageAsync(convId, foreignTenant, "user", "Próba cross-tenant", "/dashboard", null);

                var verifyChatDb = chatScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                verifyChatDb.RequireTenant(realTenantA);
                var conv = await verifyChatDb.ChatConversations.AsNoTracking().SingleAsync(c => c.Id == convId);
                conv.MessageCount.Should().Be(0);
            }

            // Callback z dowolnym tekstem błędu w query stringu NIE odbija surowego tekstu (ochrona przed phishingiem / content injection)
            using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/google-calendar/callback?error=Kliknij%20tutaj%20evil.example"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", realOwnerJwt);
                var resp = await client.SendAsync(req);
                resp.StatusCode.Should().Be(HttpStatusCode.Redirect);
                resp.Headers.Location?.ToString().Should().Be("/admin/google-calendar?error=oauth_error");
            }

            // Idempotentne powtórzenie POST /api/rentals zwraca rzeczywiste DiscountAmount i VoucherAmount
            var startUtc = DateTime.UtcNow.AddDays(2);
            var endUtc = startUtc.AddDays(2);
            var createPayload = new
            {
                customerId,
                startDateUtc = startUtc,
                endDateUtc = endUtc,
                items = new[] { new { productId, quantity = 1 } },
                discountCode = "START30",
                voucherCode = voucher.Code,
                idempotencyKey = $"etap18-idem-{Guid.NewGuid():N}"
            };

            for (var attempt = 1; attempt <= 2; attempt++)
            {
                using var postReq = new HttpRequestMessage(HttpMethod.Post, "/api/rentals")
                {
                    Content = JsonContent.Create(createPayload)
                };
                postReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", realOwnerJwt);
                var postResp = await client.SendAsync(postReq);
                postResp.StatusCode.Should().Be(HttpStatusCode.Created);

                using var bodyDoc = JsonDocument.Parse(await postResp.Content.ReadAsStringAsync());
                bodyDoc.RootElement.GetProperty("discountAmount").GetDecimal().Should().Be(30m, $"próba #{attempt} musi zwracać zastosowany rabat");
                bodyDoc.RootElement.GetProperty("voucherAmount").GetDecimal().Should().Be(50m, $"próba #{attempt} musi zwracać zastosowany voucher");
                bodyDoc.RootElement.GetProperty("totalAmount").GetDecimal().Should().Be(270m);
                bodyDoc.RootElement.GetProperty("paidAmount").GetDecimal().Should().Be(50m);
            }

            calendarHandler.TotalOutboundRequests.Should().Be(0);
        }
        finally
        {
            try { Directory.Delete(tempStorageDir, recursive: true); } catch { /* ignore */ }
        }
    }

    private sealed class Etap18WebAppFactory(
        string connectionString,
        HttpMessageHandler googleHttpHandler,
        IDictionary<string, string?> extraConfig) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["Email:Smtp:Enabled"] = "false",
                    ["Sms:Provider"] = "Console",
                    ["BackgroundServices:Enabled"] = "false",
                    ["Jwt:SigningKey"] = "TestOnlySigningKeyForEtap18PostgresIntegrationSuite_Min32Bytes!",
                    ["Jwt:Issuer"] = "SportRental.Tests",
                    ["Jwt:Audience"] = "SportRental.Tests"
                };
                foreach (var kv in extraConfig)
                    settings[kv.Key] = kv.Value;
                config.AddInMemoryCollection(settings);
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IPaymentGateway>();
                services.AddSingleton<IPaymentGateway>(new NoOpPaymentGateway());

                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new SingleHandlerHttpClientFactory(googleHttpHandler));
            });
        }
    }

    private sealed class RealPostgresDbContextFactory(PostgresFixture pg) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => pg.CreateUnscopedDbContext();
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(pg.CreateUnscopedDbContext());
    }

    private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed record RecordedCalendarRequest(HttpMethod Method, string Url, string Body);

    private sealed class RecordingGoogleCalendarHandler : HttpMessageHandler
    {
        public int TotalOutboundRequests { get; private set; }
        public List<RecordedCalendarRequest> CalendarRequests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TotalOutboundRequests++;
            var url = request.RequestUri?.ToString() ?? string.Empty;
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;

            if (url.StartsWith("https://oauth2.googleapis.com/token", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"ya29.etap18.token","expires_in":3600}""", Encoding.UTF8, "application/json")
                };
            }

            if (url.StartsWith("https://www.googleapis.com/calendar/v3/", StringComparison.Ordinal))
            {
                CalendarRequests.Add(new RecordedCalendarRequest(request.Method, url, body));
                if (request.Method == HttpMethod.Delete)
                {
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"gcal-etap18-evt"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class NoOpPaymentGateway : IPaymentGateway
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
}
