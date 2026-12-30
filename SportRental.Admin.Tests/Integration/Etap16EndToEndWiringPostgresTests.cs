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
using SportRental.Admin.Payments;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Auth;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Time;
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
/// Testy integracyjne Etapu 16 na prawdziwym PostgreSQL 17 i potoku HTTP ASP.NET Core (zero mocków domeny/DB):
/// - <c>GoogleCalendarService</c> + <c>RentalLifecycleService</c>: pełny opis nazw produktów (<c>2× Narty Rossignol Hero</c>),
///   automatyczna synchronizacja przy <c>IssueRentalAsync</c>/<c>ReturnRentalAsync</c> (<c>PUT</c>) i usuwanie wydarzenia (<c>DELETE</c>)
///   przy <c>CancelRentalAsync</c>, oraz zerowy ruch wychodzący (<c>0</c> żądań HTTP) dla tenantów <c>IsDemo = true</c>
/// - <c>PaymentCalculator</c> + <c>CheckoutFinalizationService</c> + <c>CancelRentalAsync</c>: wycena i atomowa realizacja
///   <c>DiscountCode</c> + <c>VoucherCode</c> w transakcji <c>Serializable</c> (<c>FOR UPDATE</c>), kaucja liczona od kwoty bazowej przed rabatem,
///   automatyczny zwrot Stripe (<c>CanAutoRefund = true</c>) przy wyścigu o ostatnie użycie kodu rabatowego, generowanie umowy PDF z rabatem,
///   fail-closed dla <c>POST /api/vouchers/validate</c> bez <c>TenantId</c> oraz atomowe przywracanie salda vouchera i licznika kodu przy anulowaniu
/// - <c>POST /api/rentals</c> + <c>GET /api/reviews*</c>: naliczanie dni wg <c>Europe/Warsaw</c> przez zmianę czasu jesiennego DST (25h UTC = 1 doba),
///   atomowa realizacja kodu rabatowego i vouchera przy tworzeniu najmu przez personel oraz izolacja opinii tenantów demo z publicznych endpointów.
/// </summary>
[Collection("postgres")]
public sealed class Etap16EndToEndWiringPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task GoogleCalendarSync_EndToEnd_FormatsProductNames_DeletesOnCancel_AndNeverEgressesForDemoTenant()
    {
        await pg.ResetDataAsync();

        var tenantA = Guid.NewGuid();
        var demoTenant = Guid.NewGuid();
        var customerA = Guid.NewGuid();
        var demoCustomer = Guid.NewGuid();
        var productA = Guid.NewGuid();
        var demoProduct = Guid.NewGuid();
        var rentalLifecycleId = Guid.NewGuid();
        var rentalCancelSyncedId = Guid.NewGuid();
        var rentalCancelUnsyncedId = Guid.NewGuid();
        var demoRentalId = Guid.NewGuid();

        var dp = DataProtectionProvider.Create("SportRental.Tests.Etap16.GCal");
        var factory = new RealPostgresDbContextFactory(pg);
        var calendarHandler = new RecordingGoogleCalendarHandler();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GoogleOAuth:ClientId"] = "test-client-id.apps.googleusercontent.com",
                ["GoogleOAuth:ClientSecret"] = "test-client-secret"
            })
            .Build();

        var gcalService = new GoogleCalendarService(
            factory,
            new SingleHandlerHttpClientFactory(calendarHandler),
            config,
            NullLogger<GoogleCalendarService>.Instance,
            dp);

        var startUtc = DateTime.UtcNow.AddHours(4);
        var endUtc = DateTime.UtcNow.AddDays(2);

        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            seed.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Tatrzańska Wypożyczalnia Pro", IsDemo = false },
                new Tenant { Id = demoTenant, Name = "Demo Wypożyczalnia Test", IsDemo = true });

            seed.Customers.AddRange(
                new Customer { Id = customerA, TenantId = tenantA, FullName = "Krzysztof Narciarz", Email = "krzysztof@gcal.example.test", PhoneNumber = "+48600111222" },
                new Customer { Id = demoCustomer, TenantId = demoTenant, FullName = "Klient Demo", Email = "demo@gcal.example.test" });

            seed.Products.AddRange(
                new Product
                {
                    Id = productA,
                    TenantId = tenantA,
                    Name = "Narty Rossignol Hero",
                    Sku = "SKU-ROSSIGNOL-HERO",
                    Category = "Narty",
                    DailyPrice = 120m,
                    AvailableQuantity = 6,
                    IsActive = true,
                    Available = true
                },
                new Product
                {
                    Id = demoProduct,
                    TenantId = demoTenant,
                    Name = "Rower Demo",
                    Sku = "SKU-ROWER-DEMO",
                    Category = "Rowery",
                    DailyPrice = 80m,
                    AvailableQuantity = 3,
                    IsActive = true,
                    Available = true
                });

            seed.GoogleCalendarConfigs.AddRange(
                new GoogleCalendarConfig
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantA,
                    CalendarId = "primary",
                    RefreshToken = gcalService.ProtectRefreshToken(tenantA, "1//09-refresh-real-tenant-a"),
                    ConnectedEmail = "kalendarz@tatry.example.test",
                    IsActive = true
                },
                new GoogleCalendarConfig
                {
                    Id = Guid.NewGuid(),
                    TenantId = demoTenant,
                    CalendarId = "primary",
                    RefreshToken = gcalService.ProtectRefreshToken(demoTenant, "1//09-refresh-demo-should-never-egress"),
                    ConnectedEmail = "demo@tatry.example.test",
                    IsActive = true
                });

            seed.Rentals.AddRange(
                new Rental
                {
                    Id = rentalLifecycleId,
                    TenantId = tenantA,
                    CustomerId = customerA,
                    StartDateUtc = startUtc,
                    EndDateUtc = endUtc,
                    TotalAmount = 480m,
                    PaidAmount = 480m,
                    PaymentMethod = "Cash",
                    PaymentStatus = "Paid",
                    PaidAtUtc = DateTime.UtcNow,
                    ContractUrl = "contracts/gcal-lifecycle.pdf",
                    Status = RentalStatus.Confirmed
                },
                new Rental
                {
                    Id = rentalCancelSyncedId,
                    TenantId = tenantA,
                    CustomerId = customerA,
                    StartDateUtc = startUtc,
                    EndDateUtc = endUtc,
                    TotalAmount = 240m,
                    PaidAmount = 0m,
                    PaymentStatus = "Pending",
                    Status = RentalStatus.Confirmed
                },
                new Rental
                {
                    Id = rentalCancelUnsyncedId,
                    TenantId = tenantA,
                    CustomerId = customerA,
                    StartDateUtc = startUtc,
                    EndDateUtc = endUtc,
                    TotalAmount = 120m,
                    PaidAmount = 0m,
                    PaymentStatus = "Pending",
                    Status = RentalStatus.Pending
                },
                new Rental
                {
                    Id = demoRentalId,
                    TenantId = demoTenant,
                    CustomerId = demoCustomer,
                    StartDateUtc = startUtc,
                    EndDateUtc = endUtc,
                    TotalAmount = 160m,
                    PaidAmount = 160m,
                    PaymentStatus = "Paid",
                    Status = RentalStatus.Confirmed
                });

            seed.RentalItems.AddRange(
                new RentalItem { Id = Guid.NewGuid(), RentalId = rentalLifecycleId, ProductId = productA, Quantity = 2, PricePerDay = 120m, Subtotal = 480m },
                new RentalItem { Id = Guid.NewGuid(), RentalId = rentalCancelSyncedId, ProductId = productA, Quantity = 1, PricePerDay = 120m, Subtotal = 240m },
                new RentalItem { Id = Guid.NewGuid(), RentalId = rentalCancelUnsyncedId, ProductId = productA, Quantity = 1, PricePerDay = 120m, Subtotal = 120m },
                new RentalItem { Id = Guid.NewGuid(), RentalId = demoRentalId, ProductId = demoProduct, Quantity = 1, PricePerDay = 80m, Subtotal = 160m });

            await seed.SaveChangesAsync();
        }

        // 1. Tenant demo NIGDY nie wysyła żądań OAuth ani Google Calendar (nawet gdy ma aktywny rekord GoogleCalendarConfig)
        await gcalService.SyncRentalAsync(demoRentalId);
        calendarHandler.CalendarRequests.Should().BeEmpty("tenant demo ma całkowity zakaz ruchu wychodzącego do zewnętrznego kalendarza");
        calendarHandler.TokenRefreshCount.Should().Be(0);

        // 2. Pierwsza synchronizacja (POST) zawiera prawdziwą nazwę produktu z Items.Product i zapisuje GoogleCalendarEvent
        await gcalService.SyncRentalAsync(rentalLifecycleId);
        calendarHandler.CalendarRequests.Should().ContainSingle();
        var initialPost = calendarHandler.CalendarRequests[0];
        initialPost.Method.Should().Be(HttpMethod.Post);
        GetEventDescription(initialPost.Body).Should().Contain("2× Narty Rossignol Hero");
        GetEventSummary(initialPost.Body).Should().Contain("Krzysztof Narciarz");
        GetEventDescription(initialPost.Body).Should().Contain("Status: Confirmed");

        // 3. RentalLifecycleService automatycznie aktualizuje wydarzenie (PUT) przy wydaniu i zwrocie sprzętu
        var gateway = new RecordingPaymentGateway();
        var auditLogger = new DatabaseAuditLogger(
            factory,
            new FixedTenantProvider(tenantA),
            httpContextAccessor: null!,
            userManager: null!,
            NullLogger<DatabaseAuditLogger>.Instance);
        var notificationSvc = new SportRental.Admin.Hubs.RentalNotificationService(
            hubContext: null!,
            NullLogger<SportRental.Admin.Hubs.RentalNotificationService>.Instance);
        var lifecycle = new RentalLifecycleService(
            factory,
            gateway,
            new CustomerTrustCalculator(factory),
            auditLogger,
            notificationSvc,
            NullLogger<RentalLifecycleService>.Instance,
            gcalService);

        var issueRes = await lifecycle.IssueRentalAsync(new RentalIssueCommand(tenantA, rentalLifecycleId, "Sprzęt sprawdzony", null, "OwnerA"));
        issueRes.Succeeded.Should().BeTrue();
        calendarHandler.CalendarRequests.Should().HaveCount(2);
        calendarHandler.CalendarRequests[1].Method.Should().Be(HttpMethod.Put);
        calendarHandler.CalendarRequests[1].Body.Should().Contain("Status: Active");

        var returnRes = await lifecycle.ReturnRentalAsync(new RentalReturnCommand(
            tenantA,
            rentalLifecycleId,
            EquipmentCondition: "Dobry",
            ReturnNotes: "Zwrot w terminie",
            ActorName: "OwnerA"));
        returnRes.Succeeded.Should().BeTrue();
        calendarHandler.CalendarRequests.Should().HaveCount(3);
        calendarHandler.CalendarRequests[2].Method.Should().Be(HttpMethod.Put);
        calendarHandler.CalendarRequests[2].Body.Should().Contain("Status: Completed");

        // 4. Anulowanie zsynchronizowanego najmu wysyła DELETE do Google Calendar i usuwa rekord GoogleCalendarEvent
        await gcalService.SyncRentalAsync(rentalCancelSyncedId);
        calendarHandler.CalendarRequests.Should().HaveCount(4);
        calendarHandler.CalendarRequests[3].Method.Should().Be(HttpMethod.Post);

        var cancelSyncedRes = await lifecycle.CancelRentalAsync(new RentalCancelCommand(
            rentalCancelSyncedId,
            CallerCustomerId: null,
            CallerIsStaff: true,
            CallerIsSuperAdmin: false,
            CallerStaffTenantId: tenantA,
            ActorName: "OwnerA"));
        cancelSyncedRes.Succeeded.Should().BeTrue();
        calendarHandler.CalendarRequests.Should().HaveCount(5);
        calendarHandler.CalendarRequests[4].Method.Should().Be(HttpMethod.Delete);
        calendarHandler.CalendarRequests[4].Url.Should().EndWith("/events/gcal-evt-2");

        // 5. Anulowanie najmu bez istniejącego wydarzenia NIE odpytuje OAuth /token ani Google Calendar
        var tokenCountBeforeUnsynced = calendarHandler.TokenRefreshCount;
        var cancelUnsyncedRes = await lifecycle.CancelRentalAsync(new RentalCancelCommand(
            rentalCancelUnsyncedId,
            CallerCustomerId: null,
            CallerIsStaff: true,
            CallerIsSuperAdmin: false,
            CallerStaffTenantId: tenantA,
            ActorName: "OwnerA"));
        cancelUnsyncedRes.Succeeded.Should().BeTrue();
        calendarHandler.CalendarRequests.Should().HaveCount(5);
        calendarHandler.TokenRefreshCount.Should().Be(tokenCountBeforeUnsynced);

        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.RequireTenant(tenantA);
            var remainingEvents = await verifyDb.GoogleCalendarEvents.ToListAsync();
            remainingEvents.Should().ContainSingle(e => e.RentalId == rentalLifecycleId && e.EventId == "gcal-evt-1");
            remainingEvents.Should().NotContain(e => e.RentalId == rentalCancelSyncedId);

            var cfg = await verifyDb.GoogleCalendarConfigs.SingleAsync(c => c.TenantId == tenantA);
            cfg.SyncedCount.Should().Be(4);
        }
    }

    [Fact]
    public async Task CheckoutDiscountAndVoucher_PersistAtomically_AutoRefundOnConcurrentExhaustion_AndRestoreOnCancel()
    {
        await pg.ResetDataAsync();

        var tempStorageDir = Path.Combine(Path.GetTempPath(), $"sr-etap16-checkout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStorageDir);

        try
        {
            var tenantA = Guid.NewGuid();
            var tenantB = Guid.NewGuid();
            var productId = Guid.NewGuid();
            var customerId = Guid.NewGuid();
            var discountId = Guid.NewGuid();

            var gateway = new RecordingPaymentGateway();
            var calendarHandler = new RecordingGoogleCalendarHandler();

            await using var appFactory = new Etap16WebAppFactory(
                pg.ConnectionString,
                gateway,
                calendarHandler,
                new Dictionary<string, string?>
                {
                    ["Storage:Provider"] = "AppData",
                    ["Storage:RootPath"] = tempStorageDir,
                    ["GoogleOAuth:ClientId"] = "test-client-id.apps.googleusercontent.com",
                    ["GoogleOAuth:ClientSecret"] = "test-client-secret"
                });

            ApplicationUser clientUser;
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
                clientUser = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "klient.checkout@market.example.test",
                    Email = "klient.checkout@market.example.test",
                    EmailConfirmed = true
                };
                (await userManager.CreateAsync(clientUser, "ClientPass!2026#1")).Succeeded.Should().BeTrue();
                await userManager.AddToRoleAsync(clientUser, RoleNames.Client);

                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                db.EnableSystemCrossTenantAccess();
                db.Tenants.AddRange(
                    new Tenant { Id = tenantA, Name = "Beskid Sport Rent", IsDemo = false },
                    new Tenant { Id = tenantB, Name = "Inna Wypożyczalnia", IsDemo = false });
                db.CompanyInfos.Add(new CompanyInfo
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantA,
                    Name = "Beskid Sport Rent Sp. z o.o.",
                    Address = "ul. Górska 12",
                    PostalCode = "43-370",
                    City = "Szczyrk",
                    Email = "biuro@beskidrent.example.test",
                    PhoneNumber = "+48338123456"
                });
                db.Products.Add(new Product
                {
                    Id = productId,
                    TenantId = tenantA,
                    Name = "Deska Snowboardowa Burton",
                    Sku = "SKU-BURTON-SNOW",
                    Category = "Snowboard",
                    DailyPrice = 150m,
                    AvailableQuantity = 5,
                    IsActive = true,
                    Available = true
                });
                db.Customers.Add(new Customer
                {
                    Id = customerId,
                    TenantId = Guid.Empty,
                    FullName = "Ewa Kowalczyk",
                    Email = clientUser.Email,
                    PhoneNumber = "+48501222333",
                    Address = "ul. Kwiatowa 5, Kraków"
                });

                var today = DateOnly.FromDateTime(PolishTimeZone.Today);
                db.DiscountCodes.Add(new DiscountCode
                {
                    Id = discountId,
                    TenantId = tenantA,
                    Code = "ZIMA20",
                    Description = "Rabat zimowy 20%",
                    Type = DiscountType.Percentage,
                    Value = 20m,
                    MaxUses = 1,
                    UsedCount = 0,
                    ValidFrom = today.AddDays(-1),
                    ValidTo = today.AddDays(30),
                    IsActive = true
                });

                var gcalImpl = (GoogleCalendarService)scope.ServiceProvider.GetRequiredService<IGoogleCalendarService>();
                db.GoogleCalendarConfigs.Add(new GoogleCalendarConfig
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantA,
                    CalendarId = "primary",
                    RefreshToken = gcalImpl.ProtectRefreshToken(tenantA, "1//09-checkout-gcal-token"),
                    ConnectedEmail = "szczyrk@beskidrent.example.test",
                    IsActive = true
                });

                await db.SaveChangesAsync();

                var voucherService = scope.ServiceProvider.GetRequiredService<IVoucherService>();
                voucher = await voucherService.CreateAsync(
                    tenantA,
                    balance: 100m,
                    toName: "Ewa Kowalczyk",
                    toEmail: clientUser.Email,
                    expires: today.AddMonths(3),
                    createdByUserId: null);
            }

            string customerJwt;
            using (var jwtScope = appFactory.Services.CreateScope())
            {
                var jwt = jwtScope.ServiceProvider.GetRequiredService<JwtTokenService>();
                customerJwt = jwt.CreateUserToken(clientUser, tenantA, [RoleNames.Client], customerId).AccessToken;
            }

            using var http = appFactory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"),
                AllowAutoRedirect = false
            });

            // 1. Fail-closed walidacji vouchera: brak TenantId zwraca 400 BadRequest, a obcy TenantId zwraca isValid = false
            var missingTenantResp = await http.PostAsJsonAsync("/api/vouchers/validate", new { code = voucher.Code, tenantId = (Guid?)null });
            missingTenantResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

            var foreignTenantResp = await http.PostAsJsonAsync("/api/vouchers/validate", new VoucherValidateRequest(voucher.Code, tenantB));
            foreignTenantResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var foreignValidate = await foreignTenantResp.Content.ReadFromJsonAsync<VoucherValidateResponse>();
            foreignValidate!.IsValid.Should().BeFalse();

            var ownTenantResp = await http.PostAsJsonAsync("/api/vouchers/validate", new VoucherValidateRequest(voucher.Code, tenantA));
            ownTenantResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var ownValidate = await ownTenantResp.Content.ReadFromJsonAsync<VoucherValidateResponse>();
            ownValidate!.IsValid.Should().BeTrue();
            ownValidate.RemainingBalance.Should().Be(100m);

            // 2. Wycena POST /api/payments/quote: 2 dni * 150 zł = 300 zł bazowo, rabat 20% = 60 zł -> TotalAmount = 240 zł,
            //    voucher 100 zł -> AmountDueAtPickup = 140 zł, a kaucja 30% od 300 zł bazowo = 90 zł!
            var startLocal = PolishTimeZone.Today.AddDays(3).AddHours(10);
            var endLocal = PolishTimeZone.Today.AddDays(5).AddHours(10);
            var startUtc = PolishTimeZone.ToUtc(startLocal);
            var endUtc = PolishTimeZone.ToUtc(endLocal);

            var quoteResp = await http.PostAsJsonAsync("/api/payments/quote", new PaymentQuoteRequest
            {
                RentalGroups =
                [
                    new RentalGroupQuoteRequest
                    {
                        TenantId = tenantA,
                        StartDateUtc = startUtc,
                        EndDateUtc = endUtc,
                        Items = [new CreateRentalItem { ProductId = productId, Quantity = 1 }],
                        DiscountCode = "zima20",
                        VoucherCode = voucher.Code
                    }
                ]
            });
            quoteResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var quote = await quoteResp.Content.ReadFromJsonAsync<PaymentQuoteResponse>();
            quote.Should().NotBeNull();
            quote!.SubtotalBeforeDiscounts.Should().Be(300m);
            quote.DiscountAmount.Should().Be(60m);
            quote.TotalAmount.Should().Be(240m);
            quote.VoucherAmount.Should().Be(100m);
            quote.AmountDueAtPickup.Should().Be(140m);
            quote.DepositAmount.Should().Be(90m);
            quote.Tenants.Should().ContainSingle();
            quote.Tenants[0].AppliedDiscountCode.Should().Be("ZIMA20");
            quote.Tenants[0].AppliedVoucherCode.Should().Be(voucher.Code);

            // 3. Finalizacja CheckoutSession (PersistRentalsAsync + EnsureRentalArtifactsAsync przez prawdziwy kontener DI)
            var checkoutSessionId = Guid.NewGuid();
            var tenantTerms = quote.Tenants[0].RentalTerms;
            var payload = new CheckoutRentalPayload
            {
                IdempotencyKey = $"etap16-checkout-{checkoutSessionId:N}",
                StartDateUtc = startUtc,
                EndDateUtc = endUtc,
                Customer = new CheckoutCustomerSnapshot
                {
                    CustomerId = customerId,
                    FullName = "Ewa Kowalczyk",
                    Email = clientUser.Email!,
                    PhoneNumber = "+48501222333",
                    Address = "ul. Kwiatowa 5, Kraków"
                },
                Tenants =
                [
                    new CheckoutTenantPayload
                    {
                        Sequence = 1,
                        TenantId = tenantA,
                        TenantName = "Beskid Sport Rent",
                        StartDateUtc = startUtc,
                        EndDateUtc = endUtc,
                        TotalAmount = quote.TotalAmount,
                        DepositAmount = quote.DepositAmount,
                        DiscountCode = "ZIMA20",
                        DiscountAmount = 60m,
                        VoucherCode = voucher.Code,
                        VoucherAmount = 100m,
                        RegulationsTextSnapshot = tenantTerms.Content,
                        RegulationsVersion = tenantTerms.Version,
                        RegulationsHash = tenantTerms.ContentHash,
                        RegulationsSource = tenantTerms.UsesPlatformDefault ? "PlatformDefault" : "TenantCustom",
                        Items =
                        [
                            new CheckoutRentalItemPayload
                            {
                                ProductId = productId,
                                Quantity = 1,
                                PricePerDay = 150m,
                                Subtotal = 300m
                            }
                        ]
                    }
                ],
                TotalAmount = quote.TotalAmount,
                DepositAmount = quote.DepositAmount,
                AcceptedTermsVersion = LegalDocumentVersions.Terms,
                AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy
            };

            await using (var seedSession = pg.CreateDbContext())
            {
                seedSession.CheckoutSessions.Add(new CheckoutSession
                {
                    Id = checkoutSessionId,
                    IdempotencyKey = payload.IdempotencyKey,
                    PayloadJson = JsonSerializer.Serialize(payload),
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(30),
                    AcceptedTermsVersion = LegalDocumentVersions.Terms,
                    AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy,
                    LegalAcceptedAtUtc = DateTime.UtcNow
                });
                await seedSession.SaveChangesAsync();
            }

            Guid createdRentalId;
            using (var finalizeScope = appFactory.Services.CreateScope())
            {
                var finalizer = finalizeScope.ServiceProvider.GetRequiredService<CheckoutFinalizationService>();
                var persistResult = await finalizer.PersistRentalsAsync(
                    checkoutSessionId,
                    "cs_live_sim_etap16_1",
                    "pi_live_sim_etap16_1",
                    paidAmountMinor: 9_000, // 90,00 PLN kaucji
                    paidCurrency: "pln",
                    CancellationToken.None);

                persistResult.Success.Should().BeTrue(persistResult.Error);
                persistResult.RentalIds.Should().ContainSingle();
                createdRentalId = persistResult.RentalIds[0];

                await finalizer.EnsureRentalArtifactsAsync(createdRentalId, CancellationToken.None);
            }

            await using (var verifyAfterCheckout = pg.CreateDbContext())
            {
                verifyAfterCheckout.RequireTenant(tenantA);
                var persistedRental = await verifyAfterCheckout.Rentals.SingleAsync(r => r.Id == createdRentalId);
                persistedRental.TotalAmount.Should().Be(240m);
                persistedRental.DepositAmount.Should().Be(90m);
                persistedRental.PaidAmount.Should().Be(100m);
                persistedRental.PaymentMethod.Should().Be("Voucher+Online");
                persistedRental.PaymentStatus.Should().Be("DepositPaid");
                persistedRental.ContractUrl.Should().NotBeNullOrWhiteSpace();

                var privatePdfPath = Path.Combine(
                    tempStorageDir,
                    "_private",
                    persistedRental.ContractUrl!.Replace('/', Path.DirectorySeparatorChar));
                File.Exists(privatePdfPath).Should().BeTrue("umowa PDF z rabatem musi zostać zapisana w prywatnym magazynie");
                var pdfHeader = Encoding.ASCII.GetString(await File.ReadAllBytesAsync(privatePdfPath), 0, 5);
                pdfHeader.Should().Be("%PDF-");

                var updatedDiscount = await verifyAfterCheckout.DiscountCodes.SingleAsync(d => d.Id == discountId);
                updatedDiscount.UsedCount.Should().Be(1);
                (await verifyAfterCheckout.DiscountRedemptions.SingleAsync(dr => dr.RentalId == createdRentalId))
                    .AppliedAmount.Should().Be(60m);

                var updatedVoucher = await verifyAfterCheckout.Vouchers.SingleAsync(v => v.Id == voucher.Id);
                updatedVoucher.RemainingBalance.Should().Be(0m);
                updatedVoucher.Status.Should().Be(VoucherStatus.FullyRedeemed);
                (await verifyAfterCheckout.VoucherRedemptions.SingleAsync(vr => vr.RentalId == createdRentalId))
                    .Amount.Should().Be(100m);
            }

            calendarHandler.CalendarRequests.Should().ContainSingle(r =>
                r.Method == HttpMethod.Post && GetEventDescription(r.Body).Contains("1× Deska Snowboardowa Burton"));

            // 4. Wyścig współbieżności: druga sesja z tym samym kodem ZIMA20 (MaxUses = 1, już wyczerpanym!)
            //    musi zakończyć się niepowodzeniem z CanAutoRefund == true i 0 osieroconych najemców/wypożyczeń!
            var exhaustedSessionId = Guid.NewGuid();
            var exhaustedPayload = payload with
            {
                IdempotencyKey = $"etap16-exhausted-{exhaustedSessionId:N}",
                Tenants =
                [
                    payload.Tenants[0] with
                    {
                        VoucherCode = null,
                        VoucherAmount = 0m
                    }
                ]
            };
            await using (var seedExhausted = pg.CreateDbContext())
            {
                seedExhausted.CheckoutSessions.Add(new CheckoutSession
                {
                    Id = exhaustedSessionId,
                    IdempotencyKey = exhaustedPayload.IdempotencyKey,
                    PayloadJson = JsonSerializer.Serialize(exhaustedPayload),
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(30),
                    AcceptedTermsVersion = LegalDocumentVersions.Terms,
                    AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy,
                    LegalAcceptedAtUtc = DateTime.UtcNow
                });
                await seedExhausted.SaveChangesAsync();
            }

            using (var exhaustedScope = appFactory.Services.CreateScope())
            {
                var finalizer = exhaustedScope.ServiceProvider.GetRequiredService<CheckoutFinalizationService>();
                var raceFail = await finalizer.PersistRentalsAsync(
                    exhaustedSessionId,
                    "cs_live_sim_etap16_race",
                    "pi_live_sim_etap16_race",
                    paidAmountMinor: 9_000,
                    paidCurrency: "pln",
                    CancellationToken.None);

                raceFail.Success.Should().BeFalse();
                raceFail.CanAutoRefund.Should().BeTrue("wyczerpanie kodu rabatowego przed commitem musi wyzwolić automatyczny zwrot depozytu Stripe");
                raceFail.RentalIds.Should().BeEmpty();
            }

            // 5. GET /api/my-rentals oznacza rezerwację opłaconą voucherem + kaucją online jako CanCancel == true,
            //    a POST /api/rentals/{id}/cancel zwraca depozyt Stripe, przywraca saldo vouchera + licznik kodu i usuwa event Google Calendar!
            using var authReq = new HttpRequestMessage(HttpMethod.Get, "/api/my-rentals");
            authReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", customerJwt);
            var myRentalsResp = await http.SendAsync(authReq);
            myRentalsResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var myRentals = await myRentalsResp.Content.ReadFromJsonAsync<List<MyRentalDto>>();
            myRentals.Should().ContainSingle(r => r.Id == createdRentalId);
            myRentals![0].CanCancel.Should().BeTrue("wynajem opłacony wyłącznie voucherem i zwrotnym depozytem online musi umożliwiać samoobsługowe anulowanie");

            using var cancelReq = new HttpRequestMessage(HttpMethod.Delete, $"/api/rentals/{createdRentalId}");
            cancelReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", customerJwt);
            var cancelHttpResp = await http.SendAsync(cancelReq);
            cancelHttpResp.StatusCode.Should().Be(HttpStatusCode.OK);

            gateway.Calls.Should().ContainSingle(c => c.PaymentIntentId == "pi_live_sim_etap16_1" && c.Amount == 90m);
            calendarHandler.CalendarRequests.Should().Contain(r => r.Method == HttpMethod.Delete);

            await using (var verifyAfterCancel = pg.CreateDbContext())
            {
                verifyAfterCancel.RequireTenant(tenantA);
                var cancelled = await verifyAfterCancel.Rentals.SingleAsync(r => r.Id == createdRentalId);
                cancelled.Status.Should().Be(RentalStatus.Cancelled);
                cancelled.PaidAmount.Should().Be(0m);
                cancelled.PaymentStatus.Should().Be("DepositRefunded");

                var restoredVoucher = await verifyAfterCancel.Vouchers.SingleAsync(v => v.Id == voucher.Id);
                restoredVoucher.RemainingBalance.Should().Be(100m);
                restoredVoucher.Status.Should().Be(VoucherStatus.Active);

                var restoredDiscount = await verifyAfterCancel.DiscountCodes.SingleAsync(d => d.Id == discountId);
                restoredDiscount.UsedCount.Should().Be(0);

                (await verifyAfterCancel.VoucherRedemptions.CountAsync(vr => vr.RentalId == createdRentalId)).Should().Be(0);
                (await verifyAfterCancel.DiscountRedemptions.CountAsync(dr => dr.RentalId == createdRentalId)).Should().Be(0);
                (await verifyAfterCancel.GoogleCalendarEvents.CountAsync(ge => ge.RentalId == createdRentalId)).Should().Be(0);
            }
        }
        finally
        {
            if (Directory.Exists(tempStorageDir))
                Directory.Delete(tempStorageDir, recursive: true);
        }
    }

    [Fact]
    public async Task PostApiRentals_AppliesDiscountAndVoucherAtomically_UsesPolishDstCalendar_AndExcludesDemoReviews()
    {
        await pg.ResetDataAsync();

        // 1. RentalGuards: 100% rabatu promocyjnego (TotalAmount == 0) traktuje najem jako opłacony przy wydaniu sprzętu
        var fullPromoRental = new Rental
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            TotalAmount = 0m,
            PaidAmount = 0m,
            PaymentStatus = "DiscountCovered",
            ContractUrl = "contracts/promo.pdf",
            Status = RentalStatus.Confirmed
        };
        RentalGuards.IsRentalPaid(fullPromoRental).Should().BeTrue();
        RentalGuards.GetIssueBlockReason(fullPromoRental).Should().BeNull();

        var tenantA = Guid.NewGuid();
        var demoTenant = Guid.NewGuid();
        var productA = Guid.NewGuid();
        var demoProduct = Guid.NewGuid();
        var customerA = Guid.NewGuid();
        var demoCustomer = Guid.NewGuid();
        var completedRealRental = Guid.NewGuid();
        var completedDemoRental = Guid.NewGuid();

        var gateway = new RecordingPaymentGateway();
        var calendarHandler = new RecordingGoogleCalendarHandler();

        await using var appFactory = new Etap16WebAppFactory(
            pg.ConnectionString,
            gateway,
            calendarHandler,
            new Dictionary<string, string?>
            {
                ["GoogleOAuth:ClientId"] = "test-client-id.apps.googleusercontent.com",
                ["GoogleOAuth:ClientSecret"] = "test-client-secret"
            });

        // Wyznacz najbliższą przyszłą zmianę czasu jesiennego w Polsce (ostatnia niedziela października: 25h UTC między sobotą 10:00 a niedzielą 10:00)
        static DateTime FindLastSundayOfOctober(int year)
        {
            var d = new DateTime(year, 10, 31);
            while (d.DayOfWeek != DayOfWeek.Sunday)
                d = d.AddDays(-1);
            return d;
        }

        var dstSunday = FindLastSundayOfOctober(PolishTimeZone.Today.Year);
        if (dstSunday.AddDays(-1) <= PolishTimeZone.Today.AddDays(1))
            dstSunday = FindLastSundayOfOctober(PolishTimeZone.Today.Year + 1);

        var dstStartLocal = dstSunday.AddDays(-1).AddHours(10); // Sobota 10:00 CEST (UTC+2)
        var dstEndLocal = dstSunday.AddHours(10);               // Niedziela 10:00 CET (UTC+1) -> 25h w UTC, ale dokładnie 1 doba lokalna!
        var dstStartUtc = PolishTimeZone.ToUtc(dstStartLocal);
        var dstEndUtc = PolishTimeZone.ToUtc(dstEndLocal);
        (dstEndUtc - dstStartUtc).TotalHours.Should().Be(25.0);

        ApplicationUser ownerA;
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
            ownerA = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "owner@karkonosze.example.test",
                Email = "owner@karkonosze.example.test",
                EmailConfirmed = true,
                TenantId = tenantA
            };
            (await userManager.CreateAsync(ownerA, "OwnerPass!2026#9")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(ownerA, RoleNames.Owner);

            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.EnableSystemCrossTenantAccess();
            db.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Karkonosze Ski & Bike", IsDemo = false },
                new Tenant { Id = demoTenant, Name = "Demo Sandbox Shop", IsDemo = true });

            db.Products.AddRange(
                new Product
                {
                    Id = productA,
                    TenantId = tenantA,
                    Name = "Rower E-MTB Trek Rail",
                    Sku = "SKU-TREK-RAIL",
                    Category = "Rowery elektryczne",
                    DailyPrice = 200m,
                    AvailableQuantity = 4,
                    IsActive = true,
                    Available = true
                },
                new Product
                {
                    Id = demoProduct,
                    TenantId = demoTenant,
                    Name = "Kajak Demo",
                    Sku = "SKU-KAJAK-DEMO",
                    Category = "Wodne",
                    DailyPrice = 90m,
                    AvailableQuantity = 4,
                    IsActive = true,
                    Available = true
                });

            db.Customers.AddRange(
                new Customer { Id = customerA, TenantId = tenantA, FullName = "Tomasz Górski", Email = "tomasz@example.test", PhoneNumber = "+48609888777" },
                new Customer { Id = demoCustomer, TenantId = demoTenant, FullName = "Demo Recenzent", Email = "demo.rev@example.test" });

            db.DiscountCodes.Add(new DiscountCode
            {
                Id = Guid.NewGuid(),
                TenantId = tenantA,
                Code = "JESIEN50",
                Type = DiscountType.Percentage,
                Value = 50m,
                MaxUses = 5,
                UsedCount = 0,
                IsActive = true
            });

            var gcalImpl = (GoogleCalendarService)scope.ServiceProvider.GetRequiredService<IGoogleCalendarService>();
            db.GoogleCalendarConfigs.Add(new GoogleCalendarConfig
            {
                Id = Guid.NewGuid(),
                TenantId = tenantA,
                CalendarId = "primary",
                RefreshToken = gcalImpl.ProtectRefreshToken(tenantA, "1//09-post-rentals-gcal"),
                ConnectedEmail = "kalendarz@karkonosze.example.test",
                IsActive = true
            });

            // Zakończone wypożyczenia z opiniami: jedno w realnej wypożyczalni, drugie w tenancie demo
            db.Rentals.AddRange(
                new Rental
                {
                    Id = completedRealRental,
                    TenantId = tenantA,
                    CustomerId = customerA,
                    StartDateUtc = DateTime.UtcNow.AddDays(-5),
                    EndDateUtc = DateTime.UtcNow.AddDays(-3),
                    TotalAmount = 400m,
                    PaidAmount = 400m,
                    PaymentStatus = "Paid",
                    Status = RentalStatus.Completed
                },
                new Rental
                {
                    Id = completedDemoRental,
                    TenantId = demoTenant,
                    CustomerId = demoCustomer,
                    StartDateUtc = DateTime.UtcNow.AddDays(-5),
                    EndDateUtc = DateTime.UtcNow.AddDays(-3),
                    TotalAmount = 180m,
                    PaidAmount = 180m,
                    PaymentStatus = "Paid",
                    Status = RentalStatus.Completed
                });

            db.RentalItems.AddRange(
                new RentalItem { Id = Guid.NewGuid(), RentalId = completedRealRental, ProductId = productA, Quantity = 1, PricePerDay = 200m, Subtotal = 400m },
                new RentalItem { Id = Guid.NewGuid(), RentalId = completedDemoRental, ProductId = demoProduct, Quantity = 1, PricePerDay = 90m, Subtotal = 180m });

            db.RentalReviews.AddRange(
                new RentalReview
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantA,
                    RentalId = completedRealRental,
                    CustomerId = customerA,
                    QualityScore = 10,
                    PriceScore = 10,
                    ServiceScore = 10,
                    Comment = "Świetnie przygotowany rower elektryczny!",
                    CreatedAtUtc = DateTime.UtcNow.AddDays(-2)
                },
                new RentalReview
                {
                    Id = Guid.NewGuid(),
                    TenantId = demoTenant,
                    RentalId = completedDemoRental,
                    CustomerId = demoCustomer,
                    QualityScore = 1,
                    PriceScore = 1,
                    ServiceScore = 1,
                    Comment = "Syntetyczna opinia demo, która nie może wyciekać na marketplace!",
                    CreatedAtUtc = DateTime.UtcNow.AddDays(-1)
                });

            await db.SaveChangesAsync();

            var voucherService = scope.ServiceProvider.GetRequiredService<IVoucherService>();
            voucher = await voucherService.CreateAsync(tenantA, balance: 100m, toName: "Tomasz Górski", toEmail: "tomasz@example.test", expires: null, createdByUserId: ownerA.Id);
        }

        string ownerJwt;
        using (var jwtScope = appFactory.Services.CreateScope())
        {
            var jwt = jwtScope.ServiceProvider.GetRequiredService<JwtTokenService>();
            ownerJwt = jwt.CreateUserToken(ownerA, tenantA, [RoleNames.Owner]).AccessToken;
        }

        using var http = appFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        // 2. POST /api/rentals przez zmianę czasu DST: 1 doba * 200 zł = 200 zł, rabat 50% (-100 zł) -> TotalAmount = 100 zł,
        //    voucher 100 zł pokrywa całość -> Status = Confirmed, PaymentStatus = VoucherPaid, PaidAmount = 100 zł + sync Google Calendar!
        using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/rentals")
        {
            Content = JsonContent.Create(new CreateRentalRequest
            {
                CustomerId = customerA,
                StartDateUtc = dstStartUtc,
                EndDateUtc = dstEndUtc,
                Items = [new CreateRentalItem { ProductId = productA, Quantity = 1 }],
                DiscountCode = "jesien50",
                VoucherCode = voucher.Code,
                IdempotencyKey = $"etap16-post-rental-{Guid.NewGuid():N}"
            })
        };
        createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerJwt);

        var createResp = await http.SendAsync(createReq);
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        using var createdDoc = JsonDocument.Parse(await createResp.Content.ReadAsStringAsync());
        createdDoc.RootElement.GetProperty("totalAmount").GetDecimal().Should().Be(100m, "25h UTC w niedzielę zmiany czasu to dokładnie 1 doba w Europe/Warsaw (200 zł - 50% = 100 zł)");
        createdDoc.RootElement.GetProperty("discountAmount").GetDecimal().Should().Be(100m);
        createdDoc.RootElement.GetProperty("voucherAmount").GetDecimal().Should().Be(100m);
        createdDoc.RootElement.GetProperty("paidAmount").GetDecimal().Should().Be(100m);
        createdDoc.RootElement.GetProperty("status").GetString().Should().Be("Confirmed");
        createdDoc.RootElement.GetProperty("paymentStatus").GetString().Should().Be("VoucherPaid");

        calendarHandler.CalendarRequests.Should().ContainSingle(r =>
            r.Method == HttpMethod.Post && GetEventDescription(r.Body).Contains("1× Rower E-MTB Trek Rail"));

        // 3. Publiczne endpointy opinii zwracają wyłącznie opinie realnych wypożyczalni, całkowicie wykluczając IsDemo = true
        var globalReviewsJson = await (await http.GetAsync("/api/reviews")).Content.ReadAsStringAsync();
        globalReviewsJson.Should().Contain("Świetnie przygotowany rower elektryczny!");
        globalReviewsJson.Should().NotContain("Syntetyczna opinia demo");

        using var summaryDoc = JsonDocument.Parse(await (await http.GetAsync("/api/reviews/summary")).Content.ReadAsStringAsync());
        summaryDoc.RootElement.GetProperty("count").GetInt32().Should().Be(1);
        summaryDoc.RootElement.GetProperty("averageOverall").GetDouble().Should().Be(10.0);

        using var demoTenantReviewsDoc = JsonDocument.Parse(await (await http.GetAsync($"/api/tenants/{demoTenant}/reviews")).Content.ReadAsStringAsync());
        demoTenantReviewsDoc.RootElement.GetArrayLength().Should().Be(0);

        using var demoTenantSummaryDoc = JsonDocument.Parse(await (await http.GetAsync($"/api/tenants/{demoTenant}/reviews/summary")).Content.ReadAsStringAsync());
        demoTenantSummaryDoc.RootElement.GetProperty("count").GetInt32().Should().Be(0);
    }

    private static string GetEventDescription(string jsonBody)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        return doc.RootElement.TryGetProperty("description", out var prop) ? prop.GetString() ?? string.Empty : string.Empty;
    }

    private static string GetEventSummary(string jsonBody)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        return doc.RootElement.TryGetProperty("summary", out var prop) ? prop.GetString() ?? string.Empty : string.Empty;
    }

    private sealed class Etap16WebAppFactory(
        string connectionString,
        IPaymentGateway paymentGateway,
        HttpMessageHandler googleHttpHandler,
        IDictionary<string, string?>? extraConfig = null) : WebApplicationFactory<Program>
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
                    ["Jwt:SigningKey"] = "TestOnlySigningKeyForEtap16PostgresIntegrationSuite_Min32Bytes!",
                    ["Jwt:Issuer"] = "SportRental.Tests",
                    ["Jwt:Audience"] = "SportRental.Tests"
                };
                if (extraConfig != null)
                {
                    foreach (var kv in extraConfig)
                        settings[kv.Key] = kv.Value;
                }
                config.AddInMemoryCollection(settings);
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IPaymentGateway>();
                services.AddSingleton(paymentGateway);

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

    private sealed class FixedTenantProvider(Guid tenantId) : ITenantProvider
    {
        public Guid? GetCurrentTenantId() => tenantId;
    }

    private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed record RecordedCalendarRequest(HttpMethod Method, string Url, string Body);

    private sealed class RecordingGoogleCalendarHandler : HttpMessageHandler
    {
        private int _nextEventSeq;
        public int TokenRefreshCount { get; private set; }
        public List<RecordedCalendarRequest> CalendarRequests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;

            if (url.StartsWith("https://oauth2.googleapis.com/token", StringComparison.Ordinal))
            {
                TokenRefreshCount++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"ya29.etap16.token","expires_in":3600}""", Encoding.UTF8, "application/json")
                };
            }

            if (url.StartsWith("https://www.googleapis.com/calendar/v3/", StringComparison.Ordinal))
            {
                CalendarRequests.Add(new RecordedCalendarRequest(request.Method, url, body));
                if (request.Method == HttpMethod.Delete)
                {
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                var eventId = request.Method == HttpMethod.Post
                    ? $"gcal-evt-{Interlocked.Increment(ref _nextEventSeq)}"
                    : url[(url.LastIndexOf('/') + 1)..];

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":"{{eventId}}"}""", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed record RefundRecord(Guid TenantId, string PaymentIntentId, decimal? Amount, string? Reason, string? IdempotencyKey);

    private sealed class RecordingPaymentGateway : IPaymentGateway
    {
        public List<RefundRecord> Calls { get; } = [];

        public Task<PaymentIntentDto> CreatePaymentIntentAsync(Guid tenantId, decimal amount, decimal depositAmount, string currency, Dictionary<string, string>? metadata = null) =>
            Task.FromResult(new PaymentIntentDto { Id = "pi_etap16", Status = "succeeded", Amount = amount, DepositAmount = depositAmount, Currency = currency });

        public Task<PaymentIntentDto?> GetPaymentIntentAsync(Guid tenantId, string id) =>
            Task.FromResult<PaymentIntentDto?>(new PaymentIntentDto { Id = id, Status = "succeeded" });

        public Task<bool> CapturePaymentAsync(Guid tenantId, string id) => Task.FromResult(true);
        public Task<bool> CancelPaymentAsync(Guid tenantId, string id) => Task.FromResult(true);

        public Task<bool> RefundPaymentAsync(Guid tenantId, string id, decimal? amount = null, string? reason = null, string? idempotencyKey = null)
        {
            Calls.Add(new RefundRecord(tenantId, id, amount, reason, idempotencyKey));
            return Task.FromResult(true);
        }
    }
}
