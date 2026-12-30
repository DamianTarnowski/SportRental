using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using SportRental.Admin.Payments;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Calendar;
using SportRental.Admin.Services.Invoices;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;
using SportRental.Shared.Legal;
using SportRental.Shared.Models;
using Stripe.Checkout;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class Etap24PlatformFeaturesPostgresTests(PostgresFixture pg)
{
    private const string TestSigningKey = "etap24-platform-features-jwt-signing-key-min-32-bytes!!";

    [Fact]
    public async Task AuthStatusEndpoint_Returns200ForAnonymousGuest_Returns200ForJwtCookie_AndAutoRefreshesFromIdentitySession()
    {
        await pg.ResetDataAsync();

        await using var factory = new Etap24WebAppFactory(pg.ConnectionString);
        using var anonClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://127.0.0.1"),
            AllowAutoRedirect = false,
            HandleCookies = false
        });

        // 1. Anonimowy gość otrzymuje HTTP 200 OK (zero błędów 401 w konsoli przeglądarki)
        var guestStatus = await anonClient.GetAsync("/api/auth/status");
        guestStatus.StatusCode.Should().Be(HttpStatusCode.OK);
        var guestBody = await guestStatus.Content.ReadFromJsonAsync<AuthStatusResponse>();
        guestBody.Should().NotBeNull();
        guestBody!.Authenticated.Should().BeFalse();
        guestBody.User.Should().BeNull();

        // 2. Zarejestrowany i potwierdzony klient loguje się przez POST /api/auth/login -> cookie JWT + Identity
        const string email = "klient.etap24@rentspot.test";
        const string password = "BezpieczneHaslo!2026Etap24";
        await SeedConfirmedClientAsync(factory.Services, email, password);

        var loginResp = await anonClient.PostAsJsonAsync("/api/auth/login", new { Email = email, Password = password });
        loginResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var setCookies = loginResp.Headers.TryGetValues("Set-Cookie", out var rawCookies)
            ? rawCookies.ToList()
            : [];
        setCookies.Should().NotBeEmpty();

        var jwtCookiePair = ExtractCookiePair(setCookies, "__Host-sr_access_token")
                            ?? ExtractCookiePair(setCookies, "sr_access_token");
        var identityCookiePair = ExtractCookiePair(setCookies, ".AspNetCore.Identity.Application");
        jwtCookiePair.Should().NotBeNullOrWhiteSpace();
        identityCookiePair.Should().NotBeNullOrWhiteSpace();

        // 2a. Żądanie z samym cookie JWT zwraca 200 OK + Authenticated=true
        using (var reqWithJwt = new HttpRequestMessage(HttpMethod.Get, "/api/auth/status"))
        {
            reqWithJwt.Headers.Add("Cookie", jwtCookiePair!);
            using var respWithJwt = await anonClient.SendAsync(reqWithJwt);
            respWithJwt.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await respWithJwt.Content.ReadFromJsonAsync<AuthStatusResponse>();
            body!.Authenticated.Should().BeTrue();
            body.User!.Email.Should().Be(email);
            body.User.CustomerId.Should().NotBeNull();
            body.User.Roles.Should().Contain(RoleNames.Client);
        }

        // 2b. Gdy krótkotrwały JWT wygasł (brak cookie JWT), a sesja Identity trwa — /api/auth/status odnawia JWT w jednym żądaniu!
        using (var reqIdentityOnly = new HttpRequestMessage(HttpMethod.Get, "/api/auth/status"))
        {
            reqIdentityOnly.Headers.Add("Cookie", identityCookiePair!);
            using var respIdentityOnly = await anonClient.SendAsync(reqIdentityOnly);
            respIdentityOnly.StatusCode.Should().Be(HttpStatusCode.OK);
            respIdentityOnly.Headers.TryGetValues("Set-Cookie", out var renewedCookies).Should().BeTrue();
            renewedCookies!.Should().Contain(c => c.Contains("sr_access_token", StringComparison.Ordinal));

            var body = await respIdentityOnly.Content.ReadFromJsonAsync<AuthStatusResponse>();
            body!.Authenticated.Should().BeTrue();
            body.User!.Email.Should().Be(email);
        }
    }

    [Fact]
    public async Task StripeCheckoutOptionsBuilder_EnablesPolishBlikAndP24ForPln_AppliesConnectRouting_AndBlocksDemoOrMultiTenant()
    {
        await pg.ResetDataAsync();

        var realTenantId = Guid.NewGuid();
        var demoTenantId = Guid.NewGuid();

        await using (var db = pg.CreateDbContext())
        {
            db.Tenants.AddRange(
                new Tenant
                {
                    Id = realTenantId,
                    Name = "Ski Connect Zakopane",
                    IsDemo = false,
                    StripeConnectedAccountId = "acct_1PqR2sT3uV4wX5yZ",
                    PlatformFeePercent = 7.50m
                },
                new Tenant
                {
                    Id = demoTenantId,
                    Name = "Demo Connect",
                    IsDemo = true,
                    StripeConnectedAccountId = "acct_1DemoBlocked9999",
                    PlatformFeePercent = 10.00m
                });
            await db.SaveChangesAsync();
        }

        StripeCheckoutOptionsBuilder.IsValidConnectedAccountId("acct_1PqR2sT3uV4wX5yZ").Should().BeTrue();
        StripeCheckoutOptionsBuilder.IsValidConnectedAccountId("cus_1PqR2sT3uV4wX5yZ").Should().BeFalse();
        StripeCheckoutOptionsBuilder.IsValidConnectedAccountId("acct_short").Should().BeFalse();

        var lineItems = new List<SessionLineItemOptions>
        {
            new()
            {
                Quantity = 1,
                PriceData = new SessionLineItemPriceDataOptions
                {
                    Currency = "pln",
                    UnitAmount = 20_000, // 200,00 PLN
                    ProductData = new SessionLineItemPriceDataProductDataOptions { Name = "Depozyt" }
                }
            }
        };

        var metadata = new Dictionary<string, string>();
        var singleRealOptions = StripeCheckoutOptionsBuilder.BuildSessionCreateOptions(
            successUrl: "https://rentspot.test/checkout/success",
            cancelUrl: "https://rentspot.test/checkout/cancel",
            customerEmail: "klient@rentspot.test",
            currency: "pln",
            enablePolishPaymentMethods: true,
            lineItems: lineItems,
            metadata: metadata,
            totalMinorUnits: 20_000,
            tenantRoutings: [new TenantStripeConnectRouting(realTenantId, false, "acct_1PqR2sT3uV4wX5yZ", 7.50m)],
            expiresAtUtc: DateTime.UtcNow.AddMinutes(35));

        singleRealOptions.PaymentMethodTypes.Should().Equal("card", "blik", "p24");
        singleRealOptions.PaymentIntentData.TransferData.Should().NotBeNull();
        singleRealOptions.PaymentIntentData.TransferData.Destination.Should().Be("acct_1PqR2sT3uV4wX5yZ");
        singleRealOptions.PaymentIntentData.ApplicationFeeAmount.Should().Be(1_500); // 7.5% z 200,00 PLN = 15,00 PLN
        metadata["connected_account_id"].Should().Be("acct_1PqR2sT3uV4wX5yZ");
        metadata["platform_fee_grosze"].Should().Be("1500");

        // Konto Demo nigdy nie może kierować środków na zewnętrzne konto połączone Stripe Connect
        var demoMeta = new Dictionary<string, string>();
        var demoOptions = StripeCheckoutOptionsBuilder.BuildSessionCreateOptions(
            successUrl: "https://rentspot.test/checkout/success",
            cancelUrl: "https://rentspot.test/checkout/cancel",
            customerEmail: "demo@rentspot.test",
            currency: "pln",
            enablePolishPaymentMethods: true,
            lineItems: lineItems,
            metadata: demoMeta,
            totalMinorUnits: 20_000,
            tenantRoutings: [new TenantStripeConnectRouting(demoTenantId, true, "acct_1DemoBlocked9999", 10.00m)],
            expiresAtUtc: DateTime.UtcNow.AddMinutes(35));

        demoOptions.PaymentIntentData.TransferData.Should().BeNull();
        demoOptions.PaymentIntentData.ApplicationFeeAmount.Should().BeNull();

        // Koszyk wielotenantowy rozlicza się przez rachunek operatora (brak pojedynczego Destination)
        var multiOptions = StripeCheckoutOptionsBuilder.BuildSessionCreateOptions(
            successUrl: "https://rentspot.test/checkout/success",
            cancelUrl: "https://rentspot.test/checkout/cancel",
            customerEmail: "multi@rentspot.test",
            currency: "eur",
            enablePolishPaymentMethods: true,
            lineItems: lineItems,
            metadata: new Dictionary<string, string>(),
            totalMinorUnits: 20_000,
            tenantRoutings:
            [
                new TenantStripeConnectRouting(realTenantId, false, "acct_1PqR2sT3uV4wX5yZ", 7.50m),
                new TenantStripeConnectRouting(Guid.NewGuid(), false, "acct_2AbC3dE4fG5hI6jK", 5.00m)
            ],
            expiresAtUtc: DateTime.UtcNow.AddMinutes(35));

        multiOptions.PaymentMethodTypes.Should().Equal("card");
        multiOptions.PaymentIntentData.TransferData.Should().BeNull();
    }

    [Fact]
    public async Task KsefFa3XmlAndCsvExport_FailsClosedOnInvalidNip_GeneratesValidFa3Xml_SanitizesCsvFormulas_AndIsolatesTenants()
    {
        await pg.ResetDataAsync();

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var rentalId = Guid.NewGuid();

        await using (var seedDb = pg.CreateDbContext())
        {
            seedDb.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Tatrzański Sport & Ski Sp. z o.o.", IsDemo = false },
                new Tenant { Id = tenantB, Name = "Obca Wypożyczalnia Mazury", IsDemo = false });

            seedDb.CompanyInfos.Add(new CompanyInfo
            {
                Id = Guid.NewGuid(),
                TenantId = tenantA,
                Name = "Tatrzański Sport & Ski Sp. z o.o.",
                NIP = "1234567890", // celowo błędna suma kontrolna na starcie
                Address = "ul. Krupówki 12/4",
                PostalCode = "34-500",
                City = "Zakopane",
                Voivodeship = "małopolskie"
            });

            seedDb.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = tenantA,
                FullName = "=CMD|'/C calc'!A0 <Jan & Syn>",
                Email = "jan.ksef@rentspot.test",
                Address = "ul. Długa 5, 31-147 Kraków"
            });

            seedDb.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenantA,
                Sku = "NARTY-G9-01",
                Name = "Narty Atomic Redster <G9> & Wiązania",
                Category = "Narty",
                DailyPrice = 123.00m,
                AvailableQuantity = 5,
                IsActive = true
            });

            seedDb.Rentals.Add(new Rental
            {
                Id = rentalId,
                TenantId = tenantA,
                CustomerId = customerId,
                StartDateUtc = new DateTime(2026, 2, 10, 8, 0, 0, DateTimeKind.Utc),
                EndDateUtc = new DateTime(2026, 2, 12, 16, 0, 0, DateTimeKind.Utc),
                TotalAmount = 246.00m,
                PaidAmount = 246.00m,
                DepositAmount = 300.00m,
                PaymentStatus = "Paid",
                PaymentMethod = "BLIK",
                PaidAtUtc = new DateTime(2026, 2, 10, 8, 5, 0, DateTimeKind.Utc),
                Status = RentalStatus.Completed,
                Items =
                [
                    new RentalItem
                    {
                        Id = Guid.NewGuid(),
                        RentalId = rentalId,
                        ProductId = productId,
                        Quantity = 2,
                        PricePerDay = 123.00m,
                        Subtotal = 246.00m
                    }
                ]
            });

            await seedDb.SaveChangesAsync();
        }

        await using var factory = new Etap24WebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://127.0.0.1"),
            AllowAutoRedirect = false
        });

        Invoice createdInvoice;
        using (var scope = factory.Services.CreateScope())
        {
            var invoiceService = scope.ServiceProvider.GetRequiredService<IInvoiceService>();
            createdInvoice = await invoiceService.CreateForRentalAsync(rentalId, tenantA);
        }

        // 1. Błędny NIP sprzedawcy -> 422 UnprocessableEntity (fail-closed, zero niepoprawnego XML)
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintStaffToken(ownerA, tenantA, RoleNames.Owner));
        var invalidNipResp = await client.GetAsync($"/api/invoices/{createdInvoice.Id}/ksef-xml");
        invalidNipResp.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        // 2. Aktualizujemy NIP na prawidłowy 10-cyfrowy polski NIP z poprawną sumą kontrolną (526-104-08-28)
        await using (var fixDb = pg.CreateDbContext())
        {
            var ci = await fixDb.CompanyInfos.IgnoreQueryFilters().SingleAsync(c => c.TenantId == tenantA);
            ci.NIP = "PL 526-104-08-28";
            await fixDb.SaveChangesAsync();
        }

        var xmlResp = await client.GetAsync($"/api/invoices/{createdInvoice.Id}/ksef-xml");
        xmlResp.StatusCode.Should().Be(HttpStatusCode.OK);
        xmlResp.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");

        var xmlText = await xmlResp.Content.ReadAsStringAsync();
        var doc = XDocument.Parse(xmlText);
        XNamespace ns = KsefInvoiceExportService.KsefFa3Namespace;
        doc.Root!.Name.Should().Be(ns + "Faktura");

        var kodFormularza = doc.Root.Element(ns + "Naglowek")!.Element(ns + "KodFormularza")!;
        kodFormularza.Value.Should().Be("FA");
        kodFormularza.Attribute("kodSystemowy")!.Value.Should().Be("FA (3)");
        kodFormularza.Attribute("wersjaSchemy")!.Value.Should().Be("1-0E");

        doc.Root.Element(ns + "Podmiot1")!.Element(ns + "DaneIdentyfikacyjne")!.Element(ns + "NIP")!.Value
            .Should().Be("5261040828");

        var fa = doc.Root.Element(ns + "Fa")!;
        fa.Element(ns + "P_2")!.Value.Should().Be(createdInvoice.Number);
        fa.Element(ns + "P_13_1")!.Value.Should().Be("200.00");
        fa.Element(ns + "P_14_1")!.Value.Should().Be("46.00");
        fa.Element(ns + "P_15")!.Value.Should().Be("246.00");

        var wiersz = fa.Element(ns + "FaWiersz")!;
        wiersz.Element(ns + "P_7")!.Value.Should().Contain("Narty Atomic Redster <G9> & Wiązania");
        wiersz.Element(ns + "P_11")!.Value.Should().Be("200.00");
        wiersz.Element(ns + "P_11Vat")!.Value.Should().Be("46.00");
        wiersz.Element(ns + "P_12")!.Value.Should().Be("23");

        // 3. Obcy tenant nie może pobrać cudzej faktury KSeF XML (404 NotFound — brak IDOR)
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintStaffToken(ownerB, tenantB, RoleNames.Owner));
        var crossTenantXml = await client.GetAsync($"/api/invoices/{createdInvoice.Id}/ksef-xml");
        crossTenantXml.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // 4. Eksport CSV neutralizuje formuły arkusza kalkulacyjnego (=CMD...) i zapisuje ślad w AuditLogs
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintStaffToken(ownerA, tenantA, RoleNames.Owner));
        var csvResp = await client.GetAsync("/api/invoices/export-csv");
        csvResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var csvBytes = await csvResp.Content.ReadAsByteArrayAsync();
        csvBytes.Take(3).Should().Equal(0xEF, 0xBB, 0xBF); // UTF-8 BOM dla Excela / systemów księgowych

        var csvText = Encoding.UTF8.GetString(csvBytes);
        csvText.Should().Contain(createdInvoice.Number);
        csvText.Should().Contain("'=CMD|'/C calc'!A0 <Jan & Syn>");
        csvText.Should().Contain("200.00;46.00;246.00;BLIK");

        await using var verifyDb = pg.CreateDbContext();
        var auditActions = await verifyDb.AuditLogs
            .IgnoreQueryFilters()
            .Where(a => a.TenantId == tenantA)
            .Select(a => a.Action)
            .ToListAsync();
        auditActions.Should().Contain("Invoice.ExportedKsefXml");
        auditActions.Should().Contain("Invoice.ExportedAccountingCsv");
    }

    [Fact]
    public async Task IcalCalendarFeed_RendersRfc5545FoldedCalendar_MasksCustomerSensitiveData_ExcludesCancelled_AndRevokesTokenOnRotation()
    {
        await pg.ResetDataAsync();

        var tenantId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var activeRentalId = Guid.NewGuid();
        var cancelledRentalId = Guid.NewGuid();
        var nowUtc = DateTime.UtcNow;

        await using (var seedDb = pg.CreateDbContext())
        {
            seedDb.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = "Kajaki Dunajec — Szczawnica",
                IsDemo = false,
                IcalFeedVersion = 1
            });

            seedDb.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = tenantId,
                FullName = "Małgorzata Żółć-Kowalska",
                Email = "malgorzata.tajne@rentspot.test",
                PhoneNumber = "+48509888777",
                DocumentNumber = "SERIA-DOK-998877"
            });

            seedDb.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenantId,
                Sku = "KAJAK-DUN-01",
                Name = "Kajak dwuosobowy pneumatyczny z wiosłami węglowymi i kamizelkami asekuracyjnymi",
                Category = "Kajaki",
                DailyPrice = 140m,
                AvailableQuantity = 4,
                IsActive = true
            });

            seedDb.Rentals.AddRange(
                new Rental
                {
                    Id = activeRentalId,
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = nowUtc.AddDays(2),
                    EndDateUtc = nowUtc.AddDays(4),
                    TotalAmount = 280m,
                    Status = RentalStatus.Confirmed,
                    Items =
                    [
                        new RentalItem
                        {
                            Id = Guid.NewGuid(),
                            RentalId = activeRentalId,
                            ProductId = productId,
                            Quantity = 2,
                            PricePerDay = 140m,
                            Subtotal = 280m
                        }
                    ]
                },
                new Rental
                {
                    Id = cancelledRentalId,
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = nowUtc.AddDays(5),
                    EndDateUtc = nowUtc.AddDays(6),
                    TotalAmount = 140m,
                    Status = RentalStatus.Cancelled
                });

            await seedDb.SaveChangesAsync();
        }

        await using var factory = new Etap24WebAppFactory(pg.ConnectionString);
        using var anonClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://127.0.0.1"),
            AllowAutoRedirect = false
        });

        string initialToken;
        using (var scope = factory.Services.CreateScope())
        {
            var ical = scope.ServiceProvider.GetRequiredService<IIcalCalendarFeedService>();
            initialToken = await ical.GetSubscriptionTokenAsync(tenantId);
        }

        var icsResp = await anonClient.GetAsync($"/api/calendar/ical/{initialToken}.ics");
        icsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        icsResp.Content.Headers.ContentType!.MediaType.Should().Be("text/calendar");
        icsResp.Headers.CacheControl!.NoStore.Should().BeTrue();

        var icsBytes = await icsResp.Content.ReadAsByteArrayAsync();
        var icsText = Encoding.UTF8.GetString(icsBytes);
        icsText.Should().StartWith("BEGIN:VCALENDAR\r\n");
        icsText.Should().Contain("X-WR-TIMEZONE:Europe/Warsaw\r\n");

        // RFC 5545 sekcja 3.1: każda fizyczna linia między CRLF ma maksymalnie 75 oktetów UTF-8
        var physicalLines = icsText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in physicalLines)
        {
            Encoding.UTF8.GetByteCount(line).Should().BeLessThanOrEqualTo(75, $"linia '{line}' musi spełniać limit 75 oktetów RFC 5545");
        }

        // Rozwinięcie zawiniętych linii do weryfikacji merytorycznej i ochrony PII
        var unfolded = icsText.Replace("\r\n ", string.Empty, StringComparison.Ordinal);
        unfolded.Should().Contain($"UID:rental-{activeRentalId:D}@rentspot.pl");
        unfolded.Should().NotContain($"UID:rental-{cancelledRentalId:D}@rentspot.pl");
        unfolded.Should().Contain("Małgorzata Ż.");
        unfolded.Should().NotContain("Żółć-Kowalska");
        unfolded.Should().NotContain("SERIA-DOK-998877");
        unfolded.Should().NotContain("malgorzata.tajne@rentspot.test");
        unfolded.Should().NotContain("509888777");

        // Rotacja klucza subskrypcji natychmiast unieważnia poprzedni link (404) i wydaje nowy działający (200)
        string rotatedToken;
        using (var scope = factory.Services.CreateScope())
        {
            var ical = scope.ServiceProvider.GetRequiredService<IIcalCalendarFeedService>();
            rotatedToken = await ical.RotateSubscriptionTokenAsync(tenantId, ownerId, "owner@rentspot.test");
        }

        rotatedToken.Should().NotBe(initialToken);
        (await anonClient.GetAsync($"/api/calendar/ical/{initialToken}.ics")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anonClient.GetAsync($"/api/calendar/ical/{rotatedToken}.ics")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task StripeConnectRefund_SetsReverseTransferOnlyForDestinationCharges_AndKsefExemptAndUnevenMultiUnitReconcile()
    {
        // 1. Zwrot dla Destination Charge Stripe Connect ustawia ReverseTransfer = true; zwykła płatność bez transferu nie ustawia tej flagi
        var connectPi = new Stripe.PaymentIntent
        {
            Id = "pi_connect_test_123",
            Status = "succeeded",
            TransferData = new Stripe.PaymentIntentTransferData
            {
                DestinationId = "acct_1PqR2sT3uV4wX5yZ"
            }
        };
        var connectRefundOpts = StripeCheckoutOptionsBuilder.BuildRefundCreateOptions(connectPi, amount: 123.45m, reason: "requested_by_customer");
        connectRefundOpts.PaymentIntent.Should().Be("pi_connect_test_123");
        connectRefundOpts.Amount.Should().Be(12_345L);
        connectRefundOpts.ReverseTransfer.Should().BeTrue();

        var directPi = new Stripe.PaymentIntent
        {
            Id = "pi_direct_test_456",
            Status = "succeeded"
        };
        var directRefundOpts = StripeCheckoutOptionsBuilder.BuildRefundCreateOptions(directPi, amount: 50.00m, reason: "duplicate");
        directRefundOpts.ReverseTransfer.Should().BeNull();
        directRefundOpts.Reason.Should().Be("duplicate");

        // 2. Faktura zwolniona z VAT ('zw') z niepodzielną kwotą 100.00 PLN dla 3 szt. generuje <P_19> + <P_19A> oraz spójne P_8B * P_9B == 100.00,
        //    a rola Employee może wystawić fakturę przez POST /api/rentals/{id}/invoice
        await pg.ResetDataAsync();

        var tenantId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var rentalId = Guid.NewGuid();

        await using (var seedDb = pg.CreateDbContext())
        {
            seedDb.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = "Wypożyczalnia Zwolniona z VAT",
                IsDemo = false
            });
            seedDb.CompanyInfos.Add(new CompanyInfo
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = "Wypożyczalnia Zwolniona z VAT",
                NIP = "5261040828",
                Address = "ul. Kajakowa 5",
                PostalCode = "34-460",
                City = "Szczawnica",
                Voivodeship = "małopolskie"
            });
            seedDb.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = tenantId,
                FullName = "Katarzyna Nowak",
                Email = "katarzyna@nowak.test"
            });
            seedDb.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenantId,
                Sku = "SUP-03",
                Name = "Deska SUP Touring",
                Category = "SUP",
                DailyPrice = 35m,
                AvailableQuantity = 5,
                IsActive = true
            });
            seedDb.Rentals.Add(new Rental
            {
                Id = rentalId,
                TenantId = tenantId,
                CustomerId = customerId,
                Status = RentalStatus.Completed,
                StartDateUtc = DateTime.UtcNow.AddDays(-2),
                EndDateUtc = DateTime.UtcNow.AddDays(-1),
                TotalAmount = 100.00m,
                PaidAtUtc = DateTime.UtcNow.AddDays(-2),
                PaymentMethod = "Karta"
            });
            seedDb.RentalItems.Add(new RentalItem
            {
                Id = Guid.NewGuid(),
                RentalId = rentalId,
                ProductId = productId,
                Quantity = 3,
                PricePerDay = 33.33m,
                Subtotal = 100.00m
            });
            await seedDb.SaveChangesAsync();
        }

        await using var factory = new Etap24WebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://127.0.0.1"),
            AllowAutoRedirect = false
        });

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintStaffToken(employeeId, tenantId, RoleNames.Employee));
        var createResp = await client.PostAsync($"/api/rentals/{rentalId}/invoice", null);
        createResp.StatusCode.Should().Be(HttpStatusCode.Created, "pracownik obsługi na ladzie (Employee) musi móc wystawić fakturę VAT dla wynajmu");

        Guid invoiceId;
        await using (var updateDb = pg.CreateDbContext())
        {
            var inv = await updateDb.Invoices.IgnoreQueryFilters().SingleAsync(i => i.RentalId == rentalId);
            invoiceId = inv.Id;
            inv.VatRate = "zw";
            inv.NetAmount = 100.00m;
            inv.VatAmount = 0.00m;
            inv.GrossAmount = 100.00m;
            await updateDb.SaveChangesAsync();
        }

        var xmlResp = await client.GetAsync($"/api/invoices/{invoiceId}/ksef-xml");
        xmlResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var doc = XDocument.Parse(await xmlResp.Content.ReadAsStringAsync());
        XNamespace ns = KsefInvoiceExportService.KsefFa3Namespace;

        var fa = doc.Root!.Element(ns + "Fa")!;
        fa.Element(ns + "P_13_7")!.Value.Should().Be("100.00");
        var zwolnienie = fa.Element(ns + "Adnotacje")!.Element(ns + "Zwolnienie")!;
        zwolnienie.Element(ns + "P_19")!.Value.Should().Be("1");
        zwolnienie.Element(ns + "P_19A")!.Value.Should().Contain("art. 113");

        var wiersz = fa.Element(ns + "FaWiersz")!;
        wiersz.Element(ns + "P_7")!.Value.Should().Contain("(3 szt.)");
        wiersz.Element(ns + "P_8A")!.Value.Should().Be("usł.");
        wiersz.Element(ns + "P_8B")!.Value.Should().Be("1");
        wiersz.Element(ns + "P_9B")!.Value.Should().Be("100.00");
        wiersz.Element(ns + "P_12")!.Value.Should().Be("zw");
    }

    private static async Task SeedConfirmedClientAsync(IServiceProvider rootServices, string email, string password)
    {
        using var scope = rootServices.CreateScope();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        await Program.EnsureIdentityRolesAsync(roleManager);

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            AcceptedTermsVersion = LegalDocumentVersions.Terms,
            AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy,
            LegalAcceptedAtUtc = DateTime.UtcNow
        };
        var res = await userManager.CreateAsync(user, password);
        res.Succeeded.Should().BeTrue();
        await userManager.AddToRoleAsync(user, RoleNames.Client);
    }

    private static string? ExtractCookiePair(IEnumerable<string> setCookieHeaders, string cookieName)
    {
        foreach (var header in setCookieHeaders)
        {
            var firstPart = header.Split(';', 2)[0].Trim();
            if (firstPart.StartsWith(cookieName + "=", StringComparison.Ordinal))
            {
                return firstPart;
            }
        }

        return null;
    }

    private static string MintStaffToken(Guid userId, Guid tenantId, string role)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var email = $"{role.ToLowerInvariant()}@etap24.test";
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString("D")),
            new Claim(ClaimTypes.Email, email),
            new Claim(ClaimTypes.Name, email),
            new Claim(ClaimTypes.Role, role),
            new Claim("tenant-id", tenantId.ToString("D"))
        };

        var token = new JwtSecurityToken(
            issuer: "SportRental",
            audience: "SportRental.Client",
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(30),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private sealed class Etap24WebAppFactory(string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["Kombajn:RunId"] = "etap24-platform-run",
                    ["Kombajn:QaMode"] = "false",
                    ["Jwt:SigningKey"] = TestSigningKey,
                    ["Jwt:Issuer"] = "SportRental",
                    ["Jwt:Audience"] = "SportRental.Client",
                    ["Email:Smtp:Enabled"] = "false",
                    ["Sms:Provider"] = "Console",
                    ["BackgroundServices:Enabled"] = "false",
                    ["Legal:OperatorName"] = "RentSpot Operator Test Sp. z o.o.",
                    ["Legal:OperatorAddress"] = "ul. Testowa 1, 00-001 Warszawa",
                    ["Legal:OperatorNip"] = "PL5250000000",
                    ["Legal:OperatorEmail"] = "kontakt@rentspot.example.test",
                    ["Legal:OperatorPhone"] = "+48 22 000 00 00",
                    ["Legal:PrivacyEmail"] = "iod@rentspot.example.test"
                });
            });
        }
    }
}
