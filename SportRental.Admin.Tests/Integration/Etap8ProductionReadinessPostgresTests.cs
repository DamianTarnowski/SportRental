using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SportRental.Admin.Hubs;
using SportRental.Admin.Payments;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Auth;
using SportRental.Admin.Services.Dashboard;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Reports;
using SportRental.Admin.Services.Storage;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;
using SportRental.Shared.Identity;
using SportRental.Shared.Models;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

/// <summary>
/// Testy integracyjne Etapów 8–11 wykonywane wyłącznie na prawdziwym PostgreSQL 17 i potoku HTTP ASP.NET Core (zero mocków):
/// - atomowa numeracja faktur VAT (<c>INSERT ... ON CONFLICT DO UPDATE RETURNING</c>) dla 2+ i 10 równoległych faktur oraz izolacja tenantów
/// - izolacja prywatnych PDF (<c>_private</c>), blokada path-traversal i wygasanie podpisanych tokenów <c>/api/private-files/{token}</c>
/// - szyfrowanie <c>GoogleCalendarConfig.RefreshToken</c> w spoczynku (<c>enc:v1:</c>), kompatybilność wsteczna i globalne <c>HasQueryFilter</c>
/// - zaufane proxy Azure App Service (<c>169.254.0.0/16</c>) z partycjonowaniem rate-limitera <c>auth</c> po <c>X-Forwarded-For</c> i odrzuceniem spoofingu
/// - spójność księgowa i strefy <c>Europe/Warsaw</c> w <see cref="DashboardMetricsService"/> oraz <see cref="TenantReportsService"/>
/// - rzeczywisty zwrot Stripe w <see cref="RentalLifecycleService.RefundPaymentAsync"/> poza transakcją DB + synchronizacja <see cref="MarketplaceOrder"/>
/// - blokada przejęcia obcego tenanta nagłówkiem <c>X-Tenant-Id</c> na <c>/Account/Register</c> oraz blokada eskalacji uprawnień na <c>/setup</c>
/// - publiczne endpointy SEO (<c>/robots.txt</c>, <c>/sitemap.xml</c>) bez wycieku produktów tenantów demo.
/// </summary>
[Collection("postgres")]
public sealed class Etap8ProductionReadinessPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task InvoiceService_AllocatesSequentialAndConcurrentInvoiceNumbers_WithoutUniqueConstraintFailure_AndEnforcesTenantIsolation()
    {
        await pg.ResetDataAsync();
        var factory = new RealPostgresDbContextFactory(pg);
        var tempStorageDir = Path.Combine(Path.GetTempPath(), $"sr-invoices-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStorageDir);

        try
        {
            var storageConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Storage:RootPath"] = tempStorageDir
                })
                .Build();
            var storage = new AppDataFileStorage(storageConfig);

            var tenantA = Guid.NewGuid();
            var tenantB = Guid.NewGuid();
            var customerA = Guid.NewGuid();
            var customerB = Guid.NewGuid();
            var productA = Guid.NewGuid();
            var rentalIdsA = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();
            var rentalIdB = Guid.NewGuid();

            await using (var seed = pg.CreateDbContext())
            {
                seed.Tenants.AddRange(
                    new Tenant { Id = tenantA, Name = "Beskid Ski Rent" },
                    new Tenant { Id = tenantB, Name = "Mazury Kayak Pro" });
                seed.CompanyInfos.Add(new CompanyInfo
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantA,
                    Name = "Beskid Ski Rent Sp. z o.o.",
                    NIP = "5470001122",
                    Address = "ul. Górska 12",
                    PostalCode = "43-370",
                    City = "Szczyrk",
                    Email = "biuro@beskid.example.test",
                    CreatedAtUtc = DateTime.UtcNow,
                    UpdatedAtUtc = DateTime.UtcNow
                });
                seed.CompanyInfos.Add(new CompanyInfo
                {
                    Id = Guid.NewGuid(), TenantId = tenantB, Name = "Mazury Kayak Pro Sp. z o.o.", NIP = "8450003344", Address = "ul. Portowa 3"
                });
                seed.Customers.AddRange(
                    new Customer { Id = customerA, TenantId = tenantA, FullName = "Piotr Nowak", Email = "piotr@example.test", DocumentNumber = "ABC123456" },
                    new Customer { Id = customerB, TenantId = tenantB, FullName = "Ewa Lis", Email = "ewa@example.test" });
                seed.Products.Add(new Product
                {
                    Id = productA,
                    TenantId = tenantA,
                    Name = "Narty Fischer RC4",
                    Sku = "FIS-RC4",
                    DailyPrice = 123m,
                    AvailableQuantity = 20
                });

                foreach (var rid in rentalIdsA)
                {
                    seed.Rentals.Add(new Rental
                    {
                        Id = rid,
                        TenantId = tenantA,
                        CustomerId = customerA,
                        StartDateUtc = DateTime.UtcNow.AddDays(-1),
                        EndDateUtc = DateTime.UtcNow.AddDays(1),
                        TotalAmount = 246m,
                        PaidAmount = 246m,
                        PaymentStatus = "Paid",
                        PaidAtUtc = DateTime.UtcNow,
                        Status = RentalStatus.Confirmed
                    });
                    seed.RentalItems.Add(new RentalItem
                    {
                        Id = Guid.NewGuid(),
                        RentalId = rid,
                        ProductId = productA,
                        Quantity = 1,
                        PricePerDay = 123m,
                        Subtotal = 246m
                    });
                }

                seed.Rentals.Add(new Rental
                {
                    Id = rentalIdB,
                    TenantId = tenantB,
                    CustomerId = customerB,
                    StartDateUtc = DateTime.UtcNow.AddDays(-1),
                    EndDateUtc = DateTime.UtcNow.AddDays(1),
                    TotalAmount = 100m,
                    PaidAmount = 100m,
                    PaymentStatus = "Paid",
                    PaidAtUtc = DateTime.UtcNow,
                    Status = RentalStatus.Confirmed
                });

                await seed.SaveChangesAsync();
            }

            var invoiceService = new InvoiceService(factory, storage, NullLogger<InvoiceService>.Instance);
            var expectedYear = PolishTimeZone.Now.Year;

            // 1. Sekwencyjne dwie pierwsze faktury (wcześniej druga rzucała 23505 unique_violation!) + idempotentność per RentalId
            var first = await invoiceService.CreateForRentalAsync(rentalIdsA[0], tenantA);
            var firstRepeat = await invoiceService.CreateForRentalAsync(rentalIdsA[0], tenantA);
            var second = await invoiceService.CreateForRentalAsync(rentalIdsA[1], tenantA);

            first.Number.Should().Be($"FV/{expectedYear}/0001");
            firstRepeat.Id.Should().Be(first.Id);
            second.Number.Should().Be($"FV/{expectedYear}/0002");

            // 2. Równoległe wystawienie pozostałych 8 faktur (FV/{YYYY}/0003..0010) bez duplikatów ani luk
            var remainingTasks = rentalIdsA.Skip(2)
                .Select(rid => invoiceService.CreateForRentalAsync(rid, tenantA))
                .ToArray();
            var remainingInvoices = await Task.WhenAll(remainingTasks);

            var allNumbers = new[] { first.Number, second.Number }
                .Concat(remainingInvoices.Select(i => i.Number))
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();

            allNumbers.Should().Equal(
                Enumerable.Range(1, 10).Select(n => $"FV/{expectedYear}/{n:D4}"));

            // 3. Drugi tenant ma niezależny licznik od 0001, a cross-tenant dostęp rzuca UnauthorizedAccessException
            Func<Task> crossTenantCreate = () => invoiceService.CreateForRentalAsync(rentalIdB, tenantA);
            await crossTenantCreate.Should().ThrowAsync<UnauthorizedAccessException>();

            var tenantBFirst = await invoiceService.CreateForRentalAsync(rentalIdB, tenantB);
            tenantBFirst.Number.Should().Be($"FV/{expectedYear}/0001");

            var crossTenantRead = await invoiceService.GetByIdAsync(first.Id, tenantB);
            crossTenantRead.Should().BeNull();

            // 4. Wygenerowany PDF faktury jest prawdziwym dokumentem PDF (%PDF-)
            var pdfBytes = await invoiceService.GeneratePdfAsync(first.Id, tenantA);
            pdfBytes.Length.Should().BeGreaterThan(1000);
            Encoding.ASCII.GetString(pdfBytes, 0, 5).Should().Be("%PDF-");
        }
        finally
        {
            if (Directory.Exists(tempStorageDir))
                Directory.Delete(tempStorageDir, recursive: true);
        }
    }

    [Fact]
    public async Task PrivateFileStorage_BlocksPathTraversal_IsolatesPrivatePdfsFromStaticFiles_AndExpiresSignedTokens()
    {
        await pg.ResetDataAsync();
        var tempStorageDir = Path.Combine(Path.GetTempPath(), $"sr-priv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStorageDir);

        try
        {
            await using var appFactory = new ProductionHardeningWebAppFactory(pg.ConnectionString, new Dictionary<string, string?>
            {
                ["Storage:Provider"] = "AppData",
                ["Storage:RootPath"] = tempStorageDir
            });

            var storage = appFactory.Services.GetRequiredService<IFileStorage>();
            storage.Should().BeOfType<AppDataFileStorage>();

            // 1. Blokada path-traversal oraz zapisu do _private przez publiczne SaveAsync
            foreach (var malicious in new[] { "../escape.txt", "..\\escape.txt", "images/../../escape.txt", "_private/leak.pdf" })
            {
                Func<Task> actSave = () => storage.SaveAsync(malicious, "bad"u8.ToArray());
                await actSave.Should().ThrowAsync<ArgumentException>($"ścieżka '{malicious}' musi zostać odrzucona");
            }

            // 2. Publiczny wariant zdjęcia ma Cache-Control: public, max-age=604800
            var publicUrl = await storage.SaveAsync("images/prod-1/thumb.webp", "RIFFWEBP"u8.ToArray());
            publicUrl.Should().Be("/files/images/prod-1/thumb.webp");

            // 3. Prywatny PDF umowy ląduje w _private i NIE jest dostępny pod /files/*
            var pdfPayload = "%PDF-1.7 confidential pesel 90010112345"u8.ToArray();
            var contractRef = await storage.SavePrivateAsync("contracts/umowa-test.pdf", pdfPayload);
            contractRef.Should().Be("contracts/umowa-test.pdf");
            File.Exists(Path.Combine(tempStorageDir, "_private", "contracts", "umowa-test.pdf")).Should().BeTrue();
            File.Exists(Path.Combine(tempStorageDir, "contracts", "umowa-test.pdf")).Should().BeFalse();

            using var client = appFactory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"),
                AllowAutoRedirect = false
            });

            var imgResp = await client.GetAsync(publicUrl);
            imgResp.StatusCode.Should().Be(HttpStatusCode.OK);
            imgResp.Headers.CacheControl?.Public.Should().BeTrue();
            imgResp.Headers.CacheControl?.MaxAge.Should().Be(TimeSpan.FromDays(7));

            (await client.GetAsync("/files/_private/contracts/umowa-test.pdf")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/files/contracts/umowa-test.pdf")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            // Warianty z podwójnym/potrójnym slashem oraz backslashem (%5C) również muszą zwracać 404 (nie mogą ominąć middleware StartsWithSegments)
            (await client.GetAsync("/files//_private/contracts/umowa-test.pdf")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/files///_private/contracts/umowa-test.pdf")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/files//contracts/umowa-test.pdf")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/files/_private%5Ccontracts/umowa-test.pdf")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/files%5C_private/contracts/umowa-test.pdf")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await client.GetAsync("/files/%5C_private/contracts/umowa-test.pdf")).StatusCode.Should().Be(HttpStatusCode.NotFound);

            // 4. Ważny podpisany URL zwraca PDF z Cache-Control: private, no-store
            var validSignedUrl = await storage.GetPrivateReadUrlAsync(contractRef, TimeSpan.FromMinutes(5));
            validSignedUrl.Should().StartWith("/api/private-files/");

            var validResp = await client.GetAsync(validSignedUrl);
            validResp.StatusCode.Should().Be(HttpStatusCode.OK);
            validResp.Headers.CacheControl?.NoStore.Should().BeTrue();
            validResp.Headers.CacheControl?.Private.Should().BeTrue();
            (await validResp.Content.ReadAsByteArrayAsync()).Should().Equal(pdfPayload);

            // 5. Wygasły oraz sfałszowany token zwracają 403 Forbidden
            var dp = appFactory.Services.GetRequiredService<IDataProtectionProvider>();
            var protector = dp.CreateProtector("SportRental.PrivateFileStorage.SignedUrl.v1").ToTimeLimitedDataProtector();
            var alreadyExpiredPayload = protector.Protect(contractRef, DateTimeOffset.UtcNow.AddMinutes(-1));
            var expiredToken = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(alreadyExpiredPayload));

            (await client.GetAsync($"/api/private-files/{expiredToken}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await client.GetAsync("/api/private-files/sfałszowany-token-123")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            if (Directory.Exists(tempStorageDir))
                Directory.Delete(tempStorageDir, recursive: true);
        }
    }

    [Fact]
    public async Task GoogleCalendarService_EncryptsRefreshTokenAtRest_DecryptsOnSyncAndRevoke_AndEnforcesGlobalQueryFilters()
    {
        await pg.ResetDataAsync();
        var factory = new RealPostgresDbContextFactory(pg);
        var dp = DataProtectionProvider.Create("SportRental.GoogleCalendar.Tests");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GoogleOAuth:ClientId"] = "client-id.apps.googleusercontent.com",
                ["GoogleOAuth:ClientSecret"] = "client-secret-test"
            })
            .Build();

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var customerA = Guid.NewGuid();
        var rentalA = Guid.NewGuid();
        const string rawSecretA = "1//09-super-secret-oauth-refresh-token-tenant-a";
        const string legacyPlainSecretB = "1//09-legacy-plaintext-refresh-token-tenant-b";

        await using (var seed = pg.CreateDbContext())
        {
            seed.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Kalendarz Tenant A" },
                new Tenant { Id = tenantB, Name = "Kalendarz Tenant B" });
            seed.Customers.Add(new Customer { Id = customerA, TenantId = tenantA, FullName = "Marek Kalendarz", Email = "marek@example.test" });
            seed.Rentals.Add(new Rental
            {
                Id = rentalA,
                TenantId = tenantA,
                CustomerId = customerA,
                StartDateUtc = DateTime.UtcNow.AddHours(2),
                EndDateUtc = DateTime.UtcNow.AddDays(1),
                TotalAmount = 199m,
                Status = RentalStatus.Confirmed
            });
            seed.GoogleCalendarConfigs.Add(new GoogleCalendarConfig
            {
                Id = Guid.NewGuid(),
                TenantId = tenantB,
                RefreshToken = legacyPlainSecretB,
                ConnectedEmail = "legacy@tenantb.example.test",
                IsActive = true
            });
            await seed.SaveChangesAsync();
        }

        var oauthHandler = new StubGoogleOAuthHandler(rawSecretA);
        var service = new GoogleCalendarService(
            factory,
            new SingleHandlerHttpClientFactory(oauthHandler),
            config,
            NullLogger<GoogleCalendarService>.Instance,
            dp);

        await service.ConnectTenantAsync(tenantA, "auth-code-xyz", "https://localhost/api/google-calendar/callback");

        // 1. W bazie PostgreSQL RefreshToken musi być zaszyfrowany (prefiks enc:v1:), nigdy plaintext
        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.EnableSystemCrossTenantAccess();
            var rowA = await verifyDb.GoogleCalendarConfigs.SingleAsync(c => c.TenantId == tenantA);
            rowA.RefreshToken.Should().StartWith("enc:v1:");
            rowA.RefreshToken.Should().NotContain(rawSecretA);
            rowA.ConnectedEmail.Should().Be("owner-a@calendar.example.test");
        }

        // 2. Globalny filtr HasQueryFilter izoluje GoogleCalendarConfigs pomiędzy tenantami
        await using (var scopedB = await factory.CreateTenantDbContextAsync(tenantB))
        {
            var visibleToB = await scopedB.GoogleCalendarConfigs.ToListAsync();
            visibleToB.Should().ContainSingle(c => c.TenantId == tenantB);
        }

        // 3. GetConfigAsync czyści RefreshToken przed zwróceniem modelu do warstwy UI
        var uiCfg = await service.GetConfigAsync(tenantA);
        uiCfg.Should().NotBeNull();
        uiCfg!.RefreshToken.Should().BeEmpty();

        // 4. SyncRentalAsync odszyfrowuje RefreshToken w locie i wysyła oryginalny sekret do endpointu /token
        await service.SyncRentalAsync(rentalA);
        oauthHandler.ReceivedRefreshTokens.Should().Contain(rawSecretA);

        // 5. Kompatybilność wsteczna: rekord historyczny plaintext dla tenantB działa podczas DisconnectTenantAsync
        await service.DisconnectTenantAsync(tenantB);
        oauthHandler.RevokedTokens.Should().Contain(legacyPlainSecretB);
    }

    [Fact]
    public async Task ForwardedHeaders_TrustsAzureLinkLocalProxy_PartitionsAuthRateLimiterByForwardedIp_AndIgnoresUntrustedSpoofing()
    {
        await pg.ResetDataAsync();

        // Scenariusz 1: połączenie z zaufanego proxy Azure App Service Linux (169.254.130.1 w 169.254.0.0/16)
        await using (var azureProxyApp = new ProductionHardeningWebAppFactory(
                         pg.ConnectionString,
                         remoteIpOverride: IPAddress.Parse("169.254.130.1")))
        {
            using var client = azureProxyApp.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"),
                AllowAutoRedirect = false
            });

            // 5 prób logowania z IP klienta A (203.0.113.10) zwraca 400, szósta próba -> 429 TooManyRequests
            for (var i = 0; i < 5; i++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
                {
                    Content = JsonContent.Create(new { Email = "nobody@example.test", Password = "WrongPassword123!" })
                };
                req.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.10");
                req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
                var resp = await client.SendAsync(req);
                resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }

            using (var sixthClientA = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { Email = "nobody@example.test", Password = "WrongPassword123!" })
            })
            {
                sixthClientA.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.10");
                var limitedResp = await client.SendAsync(sixthClientA);
                limitedResp.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
                limitedResp.Headers.RetryAfter.Should().NotBeNull();
                var limitedJson = await limitedResp.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
                limitedJson.GetProperty("error").GetString().Should().NotBeNullOrWhiteSpace();
            }

            // Niezależny klient B (203.0.113.20) za tym samym reverse proxy ma własny budżet i NIE dostaje 429!
            using (var firstClientB = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { Email = "nobody@example.test", Password = "WrongPassword123!" })
            })
            {
                firstClientB.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.20");
                (await client.SendAsync(firstClientB)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }
        }

        // Scenariusz 2: bezpośrednie połączenie z niezaufanego publicznego IP (198.51.100.77) nie może ominąć limitu rotując X-Forwarded-For
        await using (var untrustedDirectApp = new ProductionHardeningWebAppFactory(
                         pg.ConnectionString,
                         remoteIpOverride: IPAddress.Parse("198.51.100.77")))
        {
            using var client = untrustedDirectApp.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"),
                AllowAutoRedirect = false
            });

            for (var i = 0; i < 5; i++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
                {
                    Content = JsonContent.Create(new { Email = "nobody@example.test", Password = "WrongPassword123!" })
                };
                req.Headers.TryAddWithoutValidation("X-Forwarded-For", $"192.0.2.{10 + i}");
                (await client.SendAsync(req)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }

            using var spoofedSixth = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { Email = "nobody@example.test", Password = "WrongPassword123!" })
            };
            spoofedSixth.Headers.TryAddWithoutValidation("X-Forwarded-For", "192.0.2.99");
            (await client.SendAsync(spoofedSixth)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }
    }

    [Fact]
    public async Task DashboardMetricsService_ComputesPolishMidnightBoundaries_IncludesDepositRefunded_AndExcludesCancelledRevenue()
    {
        await pg.ResetDataAsync();
        var factory = new RealPostgresDbContextFactory(pg);
        var tenantId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var todayLocal = PolishTimeZone.Today;
        var todayNoonUtc = PolishTimeZone.ToUtc(todayLocal.AddHours(12));
        var yesterdayLateUtc = PolishTimeZone.ToUtc(todayLocal).AddMinutes(-15); // 23:45 dnia poprzedniego w Europe/Warsaw

        await using (var seed = pg.CreateDbContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Dashboard Shop" });
            seed.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, FullName = "Klient Dashboard", Email = "dash@example.test" });
            seed.Products.Add(new Product
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = "Rower Gravel",
                Sku = "GRV-1",
                DailyPrice = 150m,
                AvailableQuantity = 3,
                IsActive = true
            });

            seed.Rentals.AddRange(
                // 1. Dzisiejszy ukończony wynajem ze zwróconą kaucją (DepositRefunded) — musi liczyć się jako opłacony!
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = todayNoonUtc,
                    EndDateUtc = todayNoonUtc.AddHours(6),
                    TotalAmount = 300m,
                    PaidAmount = 300m,
                    DepositAmount = 200m,
                    ReturnDepositRefund = 200m,
                    PaymentStatus = "DepositRefunded",
                    PaidAtUtc = todayNoonUtc,
                    IssuedAtUtc = todayNoonUtc,
                    ReturnedAtUtc = todayNoonUtc.AddHours(5),
                    ContractUrl = "contracts/ok.pdf",
                    Status = RentalStatus.Completed
                },
                // 2. Dzisiejszy anulowany wynajem — NIE może zawyżać TodayRevenue ani MonthRevenue
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = todayNoonUtc,
                    EndDateUtc = todayNoonUtc.AddDays(2),
                    TotalAmount = 999m,
                    PaidAmount = 0m,
                    PaymentStatus = "Refunded",
                    Status = RentalStatus.Cancelled
                },
                // 3. Wynajem z 23:45 czasu polskiego wczoraj — NIE może wpaść do TodayRevenue
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = yesterdayLateUtc,
                    EndDateUtc = yesterdayLateUtc.AddHours(2),
                    TotalAmount = 180m,
                    PaidAmount = 180m,
                    PaymentStatus = "Paid",
                    PaidAtUtc = yesterdayLateUtc,
                    IssuedAtUtc = yesterdayLateUtc,
                    ReturnedAtUtc = yesterdayLateUtc.AddHours(2),
                    ContractUrl = "contracts/yest.pdf",
                    Status = RentalStatus.Completed
                });

            await seed.SaveChangesAsync();
        }

        var svc = new DashboardMetricsService(factory);
        var metrics = await svc.GetAsync(tenantId);

        metrics.AvailableProducts.Should().Be(1);
        metrics.TodayRevenue.Should().Be(300m);
        metrics.PaidTodayAmount.Should().Be(300m);
        metrics.UnpaidRentals.Should().Be(0);
    }

    [Fact]
    public async Task TenantReportsService_ExcludesCancelledAndDraftFromRevenueAndRankings_AndClampsUtilizationPercent()
    {
        await pg.ResetDataAsync();
        var factory = new RealPostgresDbContextFactory(pg);
        var tenantId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var productActive = Guid.NewGuid();
        var productCancelledOnly = Guid.NewGuid();
        var todayLocal = PolishTimeZone.Today;
        var createdUtc = PolishTimeZone.ToUtc(todayLocal.AddHours(10));

        await using (var seed = pg.CreateDbContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Raporty Shop" });
            seed.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, FullName = "Klient Raportowy", Email = "raport@example.test", CreatedAtUtc = createdUtc });
            seed.Products.AddRange(
                new Product { Id = productActive, TenantId = tenantId, Name = "Deska SUP Touring", Sku = "SUP-1", Category = "SUP", DailyPrice = 100m, AvailableQuantity = 2 },
                new Product { Id = productCancelledOnly, TenantId = tenantId, Name = "Namiot Ekspedycyjny", Sku = "TENT-1", Category = "Kemping", DailyPrice = 500m, AvailableQuantity = 1 });

            var completedRentalId = Guid.NewGuid();
            var cancelledRentalId = Guid.NewGuid();
            var draftRentalId = Guid.NewGuid();

            seed.Rentals.AddRange(
                new Rental
                {
                    Id = completedRentalId,
                    TenantId = tenantId,
                    CustomerId = customerId,
                    CreatedAtUtc = createdUtc,
                    StartDateUtc = createdUtc,
                    EndDateUtc = createdUtc.AddDays(10), // dłuższy niż 1-dniowe okno raportu -> test klamrowania 0..100%
                    TotalAmount = 400m,
                    PaidAmount = 400m,
                    PaymentStatus = "Paid",
                    Status = RentalStatus.Completed
                },
                new Rental
                {
                    Id = cancelledRentalId,
                    TenantId = tenantId,
                    CustomerId = customerId,
                    CreatedAtUtc = createdUtc,
                    StartDateUtc = createdUtc,
                    EndDateUtc = createdUtc.AddDays(3),
                    TotalAmount = 1500m,
                    PaymentStatus = "Refunded",
                    Status = RentalStatus.Cancelled
                },
                new Rental
                {
                    Id = draftRentalId,
                    TenantId = tenantId,
                    CustomerId = customerId,
                    CreatedAtUtc = createdUtc,
                    StartDateUtc = createdUtc,
                    EndDateUtc = createdUtc.AddDays(1),
                    TotalAmount = 250m,
                    PaymentStatus = "Pending",
                    Status = RentalStatus.Draft
                });

            seed.RentalItems.AddRange(
                new RentalItem { Id = Guid.NewGuid(), RentalId = completedRentalId, ProductId = productActive, Quantity = 2, PricePerDay = 100m, Subtotal = 400m },
                new RentalItem { Id = Guid.NewGuid(), RentalId = cancelledRentalId, ProductId = productCancelledOnly, Quantity = 1, PricePerDay = 500m, Subtotal = 1500m },
                new RentalItem { Id = Guid.NewGuid(), RentalId = draftRentalId, ProductId = productCancelledOnly, Quantity = 1, PricePerDay = 250m, Subtotal = 250m });

            await seed.SaveChangesAsync();
        }

        var reportsSvc = new TenantReportsService(factory);
        var report = await reportsSvc.GenerateAsync(tenantId, todayLocal, todayLocal);

        report.TotalRentals.Should().Be(3);
        report.BillableRentals.Should().Be(1);
        report.TotalRevenue.Should().Be(400m);
        report.AverageRentalValue.Should().Be(400m);
        report.TopCategory.Should().Be("SUP");
        report.TopProducts.Should().ContainSingle(p => p.ProductName == "Deska SUP Touring" && p.Revenue == 400m);
        report.ProductUtilization.Should().OnlyContain(u => u.UtilizationPercent >= 0 && u.UtilizationPercent <= 100.0);
    }

    [Fact]
    public async Task RentalLifecycleService_RefundPaymentAsync_CallsStripeOutsideDbLock_SyncsMarketplaceOrder_AndPreservesHeldDepositWhenReversingShopFee()
    {
        await pg.ResetDataAsync();
        var factory = new RealPostgresDbContextFactory(pg);
        var tenantId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var checkoutSessionId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var onlineDepositRentalId = Guid.NewGuid();
        var mixedShopPaidRentalId = Guid.NewGuid();

        await using (var seed = pg.CreateDbContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Stripe Refund Shop" });
            seed.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, FullName = "Klient Zwrot", Email = "zwrot@example.test" });
            seed.CheckoutSessions.Add(new CheckoutSession
            {
                Id = checkoutSessionId,
                IdempotencyKey = "idem-refund-1",
                PayloadJson = "{}",
                StripeSessionId = "cs_refund_1",
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                IsProcessed = true
            });
            seed.MarketplaceOrders.Add(new MarketplaceOrder
            {
                Id = orderId,
                OrderNumber = "RS-REF-0001",
                CustomerId = customerId,
                CheckoutSessionId = checkoutSessionId,
                IdempotencyKey = "idem-refund-1",
                StripeSessionId = "cs_refund_1",
                PaymentIntentId = "pi_online_deposit_1",
                TotalAmount = 200m,
                DepositAmount = 300m,
                Currency = "PLN",
                Status = "Confirmed",
                PaymentStatus = "DepositPaid",
                PaidAtUtc = DateTime.UtcNow
            });
            seed.Rentals.AddRange(
                // 1. Wynajem z samą kaucją opłaconą online w Stripe (DepositPaid, PaidAmount == 0)
                new Rental
                {
                    Id = onlineDepositRentalId,
                    TenantId = tenantId,
                    CustomerId = customerId,
                    MarketplaceOrderId = orderId,
                    StartDateUtc = DateTime.UtcNow.AddDays(1),
                    EndDateUtc = DateTime.UtcNow.AddDays(3),
                    TotalAmount = 200m,
                    DepositAmount = 300m,
                    PaidAmount = 0m,
                    PaymentStatus = "DepositPaid",
                    DepositPaidAtUtc = DateTime.UtcNow,
                    PaymentIntentId = "pi_online_deposit_1",
                    Status = RentalStatus.Confirmed
                },
                // 2. Wynajem z kaucją opłaconą online w Stripe ORAZ czynszem przyjętym gotówką na miejscu (Cash)
                new Rental
                {
                    Id = mixedShopPaidRentalId,
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = DateTime.UtcNow.AddDays(1),
                    EndDateUtc = DateTime.UtcNow.AddDays(2),
                    TotalAmount = 150m,
                    DepositAmount = 250m,
                    PaidAmount = 150m,
                    PaymentMethod = "Cash",
                    PaymentStatus = "Paid",
                    PaidAtUtc = DateTime.UtcNow,
                    DepositPaidAtUtc = DateTime.UtcNow,
                    PaymentIntentId = "pi_held_deposit_2",
                    Status = RentalStatus.Confirmed
                });
            await seed.SaveChangesAsync();
        }

        var gateway = new RecordingLockProbingGateway(pg.ConnectionString, onlineDepositRentalId);
        var auditLogger = new DatabaseAuditLogger(
            factory,
            new FixedTenantProvider(tenantId),
            httpContextAccessor: null!,
            userManager: null!,
            NullLogger<DatabaseAuditLogger>.Instance);
        var notificationSvc = new RentalNotificationService(hubContext: null!, NullLogger<RentalNotificationService>.Instance);
        var lifecycle = new RentalLifecycleService(
            factory,
            gateway,
            new CustomerTrustCalculator(factory),
            auditLogger,
            notificationSvc,
            NullLogger<RentalLifecycleService>.Instance);

        // Przypadek 1: zwrot kaucji online wywołuje Stripe poza blokadą DB i aktualizuje MarketplaceOrder
        var resOnline = await lifecycle.RefundPaymentAsync(new RentalRefundPaymentCommand(tenantId, onlineDepositRentalId, null, "OwnerTest"));
        resOnline.Succeeded.Should().BeTrue();
        resOnline.Refunded.Should().BeTrue();
        gateway.WasRowUnlockedDuringStripeCall.Should().BeTrue("wywołanie HTTP Stripe nie może trzymać blokady wiersza w PostgreSQL");
        gateway.Calls.Should().ContainSingle(c => c.PaymentIntentId == "pi_online_deposit_1" && c.Amount == 300m);

        // Przypadek 2: cofnięcie czynszu gotówkowego NIE obciąża Stripe i przywraca status DepositPaid dla nadal trzymanej kaucji online
        var resMixed = await lifecycle.RefundPaymentAsync(new RentalRefundPaymentCommand(tenantId, mixedShopPaidRentalId, null, "OwnerTest"));
        resMixed.Succeeded.Should().BeTrue();
        gateway.Calls.Should().HaveCount(1, "cofnięcie opłaty gotówkowej w lokalu nie może wywoływać zwrotu kaucji Stripe");

        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.EnableSystemCrossTenantAccess();
            var r1 = await verifyDb.Rentals.SingleAsync(r => r.Id == onlineDepositRentalId);
            r1.PaymentStatus.Should().Be("DepositRefunded");
            r1.ReturnDepositRefund.Should().Be(300m);

            var order = await verifyDb.MarketplaceOrders.SingleAsync(o => o.Id == orderId);
            order.RefundedDepositAmount.Should().Be(300m);

            var r2 = await verifyDb.Rentals.SingleAsync(r => r.Id == mixedShopPaidRentalId);
            r2.PaidAmount.Should().Be(0m);
            r2.PaymentStatus.Should().Be("DepositPaid");
            r2.DepositPaidAtUtc.Should().NotBeNull();
        }
    }

    [Fact]
    public async Task PartnerRegistrationAndSetup_BlockSpoofedTenantHeaderTakeover_AndRestrictSetupToSuperAdmin()
    {
        await pg.ResetDataAsync();
        var victimTenantId = Guid.NewGuid();

        await using (var seed = pg.CreateDbContext())
        {
            seed.Tenants.Add(new Tenant { Id = victimTenantId, Name = "Ofiara Spoofingu Sp. z o.o." });
            foreach (var roleName in new[] { RoleNames.SuperAdmin, RoleNames.Owner, RoleNames.Employee, RoleNames.Client })
            {
                seed.Roles.Add(new IdentityRole<Guid>
                {
                    Id = Guid.NewGuid(),
                    Name = roleName,
                    NormalizedName = roleName.ToUpperInvariant(),
                    ConcurrencyStamp = Guid.NewGuid().ToString()
                });
            }
            await seed.SaveChangesAsync();
        }

        await using var appFactory = new ProductionHardeningWebAppFactory(pg.ConnectionString, new Dictionary<string, string?>
        {
            ["Features:AllowOwnerSelfRegistration"] = "true"
        });

        using var handler = new CookieContainerHandler(appFactory.Server.CreateHandler());
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };

        static string ExtractAntiforgeryToken(string html)
        {
            var match = Regex.Match(html, @"<input[^>]*name=""__RequestVerificationToken""[^>]*value=""([^""]+)""", RegexOptions.IgnoreCase);
            if (!match.Success)
                match = Regex.Match(html, @"<input[^>]*value=""([^""]+)""[^>]*name=""__RequestVerificationToken""", RegexOptions.IgnoreCase);
            match.Success.Should().BeTrue("formularz musi zawierać token anty-CSRF __RequestVerificationToken");
            return match.Groups[1].Value;
        }

        // 1. P0 #1: GET + POST /Account/Register ze sfałszowanym X-Tenant-Id NIGDY nie przypisuje konta do istniejącego victimTenantId!
        var getReg = await client.GetAsync("/Account/Register");
        getReg.StatusCode.Should().Be(HttpStatusCode.OK);
        var regHtml = await getReg.Content.ReadAsStringAsync();
        var regToken = ExtractAntiforgeryToken(regHtml);

        const string attackerEmail = "attacker-spoof@example.test";
        const string attackerPassword = "StrongPass!2026#Xy";
        using var postReq = new HttpRequestMessage(HttpMethod.Post, "/Account/Register")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = regToken,
                ["_handler"] = "register",
                ["Input.Email"] = attackerEmail,
                ["Input.Password"] = attackerPassword,
                ["Input.ConfirmPassword"] = attackerPassword
            })
        };
        postReq.Headers.TryAddWithoutValidation("X-Tenant-Id", victimTenantId.ToString());

        var postResp = await client.SendAsync(postReq);
        ((int)postResp.StatusCode).Should().BeInRange(200, 399);

        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.EnableSystemCrossTenantAccess();
            var victimMembers = await verifyDb.TenantUsers
                .IgnoreQueryFilters()
                .Where(tu => tu.TenantId == victimTenantId)
                .ToListAsync();
            victimMembers.Should().BeEmpty("anonimowy użytkownik nie może dołączyć jako Owner do cudzego tenanta przez nagłówek X-Tenant-Id");

            var createdUser = await verifyDb.Users.SingleOrDefaultAsync(u => u.Email == attackerEmail);
            createdUser.Should().NotBeNull();
            var attackerMemberships = await verifyDb.TenantUsers
                .IgnoreQueryFilters()
                .Where(tu => tu.UserId == createdUser!.Id)
                .ToListAsync();
            attackerMemberships.Should().ContainSingle();
            attackerMemberships[0].TenantId.Should().NotBe(victimTenantId);

            // Potwierdź e-mail i zaloguj jako świeży Owner, aby zweryfikować granicę RBAC na /setup
            createdUser!.EmailConfirmed = true;
            await verifyDb.SaveChangesAsync();
        }

        var getLogin = await client.GetAsync("/Account/Login");
        getLogin.StatusCode.Should().Be(HttpStatusCode.OK);
        var loginToken = ExtractAntiforgeryToken(await getLogin.Content.ReadAsStringAsync());

        using var loginReq = new HttpRequestMessage(HttpMethod.Post, "/Account/Login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = loginToken,
                ["_handler"] = "login",
                ["Input.Email"] = attackerEmail,
                ["Input.Password"] = attackerPassword,
                ["Input.RememberMe"] = "false"
            })
        };
        var loginResp = await client.SendAsync(loginReq);
        ((int)loginResp.StatusCode).Should().BeInRange(200, 399);

        // 2. P0 #2: Zalogowany użytkownik (nawet Owner własnego tenanta, ale nie SuperAdmin) ma zablokowany dostęp do /setup!
        var setupResp = await client.GetAsync("/setup");
        var blocked = setupResp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Redirect or HttpStatusCode.Found;
        if (setupResp.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found)
        {
            setupResp.Headers.Location?.ToString().Should().Contain("AccessDenied");
        }
        else
        {
            blocked.Should().BeTrue();
        }
    }

    [Fact]
    public async Task PublicSeoEndpoints_ServeRobotsTxtAndDynamicSitemap_WithoutLeakingDemoTenantProducts()
    {
        await pg.ResetDataAsync();
        var realTenantId = Guid.NewGuid();
        var demoTenantId = Guid.NewGuid();
        var realProductId = Guid.NewGuid();
        var demoProductId = Guid.NewGuid();

        await using (var seed = pg.CreateDbContext())
        {
            seed.Tenants.AddRange(
                new Tenant { Id = realTenantId, Name = "Prawdziwa Wypożyczalnia", IsDemo = false },
                new Tenant { Id = demoTenantId, Name = "Demo Wypożyczalnia", IsDemo = true });
            seed.Products.AddRange(
                new Product { Id = realProductId, TenantId = realTenantId, Name = "Rower Szosowy Trek", Sku = "TRK-1", DailyPrice = 140m, AvailableQuantity = 2, IsActive = true },
                new Product { Id = demoProductId, TenantId = demoTenantId, Name = "Produkt Demo Ukryty", Sku = "DEMO-1", DailyPrice = 99m, AvailableQuantity = 2, IsActive = true });
            await seed.SaveChangesAsync();
        }

        await using var appFactory = new ProductionHardeningWebAppFactory(pg.ConnectionString);
        using var client = appFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        var robotsResp = await client.GetAsync("/robots.txt");
        robotsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var robotsTxt = await robotsResp.Content.ReadAsStringAsync();
        robotsTxt.Should().Contain("Disallow: /admin/");
        robotsTxt.Should().Contain("Disallow: /files/_private/");
        robotsTxt.Should().Contain("Sitemap:");

        var sitemapResp = await client.GetAsync("/sitemap.xml");
        sitemapResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var sitemapXml = await sitemapResp.Content.ReadAsStringAsync();
        sitemapXml.Should().Contain($"/products/{realProductId}</loc>");
        sitemapXml.Should().NotContain(demoProductId.ToString(), "produkty tenantów demo nie mogą wyciekać do publicznego sitemap.xml");
    }

    private sealed class ProductionHardeningWebAppFactory(
        string connectionString,
        Dictionary<string, string?>? extraConfig = null,
        IPAddress? remoteIpOverride = null) : WebApplicationFactory<Program>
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
                    ["GoogleOAuth:ClientId"] = "test-google-client-id.apps.googleusercontent.com",
                    ["GoogleOAuth:ClientSecret"] = "test-google-client-secret"
                };
                if (extraConfig != null)
                {
                    foreach (var kv in extraConfig)
                        settings[kv.Key] = kv.Value;
                }
                config.AddInMemoryCollection(settings);
            });

            if (remoteIpOverride != null)
            {
                builder.ConfigureServices(services =>
                {
                    services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter>(new RemoteIpSimulationStartupFilter(remoteIpOverride)));
                });
            }
        }
    }

    private sealed class RemoteIpSimulationStartupFilter(IPAddress remoteIp) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((ctx, nxt) =>
            {
                ctx.Connection.RemoteIpAddress = remoteIp;
                return nxt();
            });
            next(app);
        };
    }

    private sealed class CookieContainerHandler : DelegatingHandler
    {
        private readonly CookieContainer _cookies = new();

        public CookieContainerHandler(HttpMessageHandler inner) : base(inner) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri != null)
            {
                var cookieHeader = _cookies.GetCookieHeader(request.RequestUri);
                if (!string.IsNullOrEmpty(cookieHeader))
                    request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri != null && response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                foreach (var sc in setCookies)
                    _cookies.SetCookies(request.RequestUri, sc);
            }

            return response;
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

    private sealed class StubGoogleOAuthHandler(string refreshTokenToIssue) : HttpMessageHandler
    {
        public List<string> ReceivedRefreshTokens { get; } = [];
        public List<string> RevokedTokens { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;

            if (url.StartsWith("https://oauth2.googleapis.com/token", StringComparison.Ordinal))
            {
                var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : string.Empty;
                var parsed = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(body);
                if (parsed.TryGetValue("grant_type", out var grantType) && grantType == "refresh_token")
                {
                    ReceivedRefreshTokens.Add(parsed["refresh_token"].ToString());
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"access_token":"ya29.refreshed","expires_in":3600}""", Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"access_token":"ya29.initial","refresh_token":"{{refreshTokenToIssue}}","expires_in":3600}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (url.StartsWith("https://www.googleapis.com/oauth2/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"email":"owner-a@calendar.example.test"}""", Encoding.UTF8, "application/json")
                };
            }

            if (url.StartsWith("https://www.googleapis.com/calendar/v3/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"gcal-evt-123"}""", Encoding.UTF8, "application/json")
                };
            }

            if (url.StartsWith("https://oauth2.googleapis.com/revoke", StringComparison.Ordinal))
            {
                var q = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri?.Query ?? string.Empty);
                if (q.TryGetValue("token", out var tok))
                    RevokedTokens.Add(tok.ToString());
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed record RefundCall(Guid TenantId, string PaymentIntentId, decimal? Amount, string? Reason, string? IdempotencyKey);

    private sealed class RecordingLockProbingGateway(string connectionString, Guid probedRentalId) : IPaymentGateway
    {
        public bool WasRowUnlockedDuringStripeCall { get; private set; }
        public List<RefundCall> Calls { get; } = [];

        public Task<PaymentIntentDto> CreatePaymentIntentAsync(Guid tenantId, decimal amount, decimal depositAmount, string currency, Dictionary<string, string>? metadata = null) =>
            Task.FromResult(new PaymentIntentDto { Id = "pi_probe", Status = "succeeded", Amount = amount, DepositAmount = depositAmount, Currency = currency });

        public Task<PaymentIntentDto?> GetPaymentIntentAsync(Guid tenantId, string id) =>
            Task.FromResult<PaymentIntentDto?>(new PaymentIntentDto { Id = id, Status = "succeeded" });

        public Task<bool> CapturePaymentAsync(Guid tenantId, string id) => Task.FromResult(true);
        public Task<bool> CancelPaymentAsync(Guid tenantId, string id) => Task.FromResult(true);

        public async Task<bool> RefundPaymentAsync(Guid tenantId, string id, decimal? amount = null, string? reason = null, string? idempotencyKey = null)
        {
            Calls.Add(new RefundCall(tenantId, id, amount, reason, idempotencyKey));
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
