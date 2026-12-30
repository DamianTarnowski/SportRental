using System.IdentityModel.Tokens.Jwt;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using SportRental.Admin.Services.Dashboard;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Invoices.Ksef;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Admin.Tests.Services.Invoices;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;
using SportRental.Shared.Models;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class Etap37KsefV2Net11AndAccountingPostgresTests(PostgresFixture pg)
{
    private const string TestSigningKey = "etap37-ksef-v2-net11-accounting-signing-key-32b!!";

    [Fact]
    public async Task KsefV2EndToEnd_EncryptsTokenPerTenant_FreezesSellerSnapshot_SubmitsFa3_ArchivesPrivateUpo_AndRendersPdf()
    {
        await pg.ResetDataAsync();
        await using var ksefServer = await LoopbackKsefV2Server.StartAsync();

        var storageRoot = Path.Combine(Path.GetTempPath(), $"sr-ksef-storage-{Guid.NewGuid():N}");
        var dpKeysRoot = Path.Combine(Path.GetTempPath(), $"sr-ksef-dpkeys-{Guid.NewGuid():N}");
        Directory.CreateDirectory(storageRoot);
        Directory.CreateDirectory(dpKeysRoot);

        try
        {
            // 1. Weryfikacja modelu EF Core pod kątem KsefConfigs (0 ostrzeżeń EF 10622)
            var strictOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql(pg.ConnectionString)
                .EnableServiceProviderCaching(false)
                .ConfigureWarnings(w => w.Throw(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning))
                .Options;
            await using (var strictDb = new ApplicationDbContext(strictOptions))
            {
                strictDb.EnableSystemCrossTenantAccess();
                (await strictDb.KsefConfigs.CountAsync()).Should().Be(0);
            }

            var tenantA = Guid.NewGuid();
            var tenantB = Guid.NewGuid();
            var customerA = Guid.NewGuid();
            var productA = Guid.NewGuid();
            var rentalA = Guid.NewGuid();
            var now = DateTime.UtcNow;

            await using (var seedDb = pg.CreateDbContext())
            {
                seedDb.EnableSystemCrossTenantAccess();
                seedDb.Tenants.AddRange(
                    new Tenant { Id = tenantA, Name = "Alpin Sport A", IsDemo = false, CreatedAtUtc = now },
                    new Tenant { Id = tenantB, Name = "Narty B", IsDemo = false, CreatedAtUtc = now });
                seedDb.CompanyInfos.AddRange(
                    new CompanyInfo
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantA,
                        Name = "Alpin Sport A Sp. z o.o.",
                        NIP = "5261040828",
                        Address = "ul. Górska 12",
                        PostalCode = "34-500",
                        City = "Zakopane",
                        Email = "biuro@alpinsport-a.test",
                        PhoneNumber = "+48 18 201 00 00"
                    },
                    new CompanyInfo
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantB,
                        Name = "Narty B Sp. z o.o.",
                        NIP = "5252344078",
                        Address = "ul. Krupówki 99",
                        PostalCode = "34-500",
                        City = "Zakopane"
                    });
                seedDb.Customers.Add(new Customer
                {
                    Id = customerA,
                    TenantId = tenantA,
                    FullName = "Firma Klienta B2B Sp. z o.o.",
                    CompanyName = "Firma Klienta B2B Sp. z o.o.",
                    Nip = "5252344078",
                    Address = "ul. Marszałkowska 1, 00-001 Warszawa",
                    Email = "faktury@klient-b2b.test",
                    CreatedAtUtc = now
                });
                seedDb.Products.Add(new Product
                {
                    Id = productA,
                    TenantId = tenantA,
                    Name = "Narty Skitourowe Pro",
                    Sku = "SKI-PRO-1",
                    DailyPrice = 246m,
                    AvailableQuantity = 4,
                    Available = true,
                    IsActive = true
                });
                seedDb.Rentals.Add(new Rental
                {
                    Id = rentalA,
                    TenantId = tenantA,
                    CustomerId = customerA,
                    StartDateUtc = now.AddDays(-2),
                    EndDateUtc = now,
                    TotalAmount = 492m,
                    PaidAmount = 492m,
                    PaymentStatus = "Paid",
                    PaymentMethod = "Card",
                    PaidAtUtc = now.AddHours(-1),
                    Status = RentalStatus.Completed,
                    Items =
                    [
                        new RentalItem
                        {
                            Id = Guid.NewGuid(),
                            RentalId = rentalA,
                            ProductId = productA,
                            Quantity = 2,
                            PricePerDay = 246m,
                            Subtotal = 492m
                        }
                    ]
                });
                await seedDb.SaveChangesAsync();
            }

            await using var factory = new Etap37WebAppFactory(pg.ConnectionString, ksefServer.BaseUrl, storageRoot, dpKeysRoot);
            using var clientA = factory.CreateClient();
            clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintStaffToken(Guid.NewGuid(), tenantA, RoleNames.Owner));

            using var clientB = factory.CreateClient();
            clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintStaffToken(Guid.NewGuid(), tenantB, RoleNames.Owner));

            // 2. Zapis konfiguracji KSeF 2.0 (szyfrowanie enc:v1:...) i izolacja wielotenantowa
            var saveResp = await clientA.PutAsJsonAsync("/api/ksef/config", new SaveKsefConfigRequest(
                Environment: "Test",
                Token: ksefServer.ExpectedToken,
                ClearToken: false,
                AutoSendOnIssue: false));
            saveResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var savedCfg = await saveResp.Content.ReadFromJsonAsync<KsefConfigSummaryDto>();
            savedCfg.Should().NotBeNull();
            savedCfg!.Environment.Should().Be("Test");
            savedCfg.HasToken.Should().BeTrue();
            savedCfg.TokenMaskedPreview.Should().NotBeNullOrWhiteSpace();
            savedCfg.TokenMaskedPreview.Should().NotContain(ksefServer.ExpectedToken);
            savedCfg.SellerNipValid.Should().BeTrue();

            // Surowy token nie istnieje w bazie ani w odpowiedzi GET /api/ksef/config
            var getRawJson = await clientA.GetStringAsync("/api/ksef/config");
            getRawJson.Should().NotContain(ksefServer.ExpectedToken);

            await using (var checkDb = pg.CreateDbContext())
            {
                checkDb.RequireTenant(tenantA);
                var dbCfg = await checkDb.KsefConfigs.SingleAsync();
                dbCfg.EncryptedToken.Should().StartWith("enc:v1:");
                dbCfg.EncryptedToken.Should().NotContain(ksefServer.ExpectedToken);
            }

            // Tenant B nie widzi konfiguracji Tenanta A (izolacja EF Core query filter)
            var cfgB = await clientB.GetFromJsonAsync<KsefConfigSummaryDto>("/api/ksef/config");
            cfgB.Should().NotBeNull();
            cfgB!.Environment.Should().Be("Disabled");
            cfgB.HasToken.Should().BeFalse();

            // 3. Test połączenia KSeF 2.0 (certyfikaty MF + challenge + pełne RSA-OAEP auth)
            var testConnResp = await clientA.PostAsync("/api/ksef/test-connection", null);
            testConnResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var testConn = await testConnResp.Content.ReadFromJsonAsync<KsefConnectionTestResultDto>();
            testConn!.Success.Should().BeTrue();
            testConn.PublicKeysLoaded.Should().BeTrue();
            testConn.ChallengeReceived.Should().BeTrue();
            testConn.TokenAuthenticated.Should().BeTrue();

            // 4. Wystawienie faktury VAT -> zamrożenie danych sprzedawcy (Seller*)
            var issueResp = await clientA.PostAsync($"/api/rentals/{rentalA}/invoice", null);
            issueResp.StatusCode.Should().Be(HttpStatusCode.Created);
            using var issueDoc = JsonDocument.Parse(await issueResp.Content.ReadAsStringAsync());
            var invoiceId = issueDoc.RootElement.GetProperty("id").GetGuid();

            // Zmiana danych firmy PO wystawieniu faktury — zamrożona faktura NIE może się zmienić!
            await using (var mutateDb = pg.CreateDbContext())
            {
                mutateDb.RequireTenant(tenantA);
                var ci = await mutateDb.CompanyInfos.SingleAsync();
                ci.Name = "NOWA ZMIENIONA NAZWA SPÓŁKI S.A.";
                ci.NIP = "5252344078";
                ci.Address = "ul. Nowa 999";
                await mutateDb.SaveChangesAsync();
            }

            // 5. Wysyłka faktury do KSeF 2.0 -> serwer odszyfrowuje FA(3) XML i weryfikuje zamrożone dane sprzedawcy
            var sendResp = await clientA.PostAsync($"/api/invoices/{invoiceId}/ksef-send", null);
            sendResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var sendDto = await sendResp.Content.ReadFromJsonAsync<KsefSubmissionResultDto>();
            sendDto.Should().NotBeNull();
            sendDto!.Status.Should().Be("Accepted");
            sendDto.KsefNumber.Should().StartWith("5261040828-20261119-");
            sendDto.HasUpo.Should().BeTrue();

            ksefServer.TotalSubmissionCount.Should().Be(1);
            var receivedXml = ksefServer.ReceivedFa3Xmls.Should().ContainSingle().Subject;
            receivedXml.Should().Contain("Alpin Sport A Sp. z o.o.");
            receivedXml.Should().Contain("<NIP>5261040828</NIP>");
            receivedXml.Should().NotContain("NOWA ZMIENIONA NAZWA SPÓŁKI S.A.");

            // 6. Pobranie UPO XML przez autoryzowany endpoint + blokada /files/_private/ (404) + PDF faktury
            var upoResp = await clientA.GetAsync($"/api/invoices/{invoiceId}/ksef-upo");
            upoResp.StatusCode.Should().Be(HttpStatusCode.OK);
            upoResp.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
            var upoXml = await upoResp.Content.ReadAsStringAsync();
            upoXml.Should().Contain("<Potwierdzenie").And.Contain(sendDto.KsefNumber!);

            var leakedPrivateResp = await clientA.GetAsync($"/files/_private/ksef-upo/{tenantA:N}/{invoiceId:N}.xml");
            leakedPrivateResp.StatusCode.Should().Be(HttpStatusCode.NotFound);

            var pdfResp = await clientA.GetAsync($"/api/invoices/{invoiceId}/pdf");
            pdfResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var pdfBytes = await pdfResp.Content.ReadAsByteArrayAsync();
            Encoding.ASCII.GetString(pdfBytes, 0, 5).Should().Be("%PDF-");

            // 7. Idempotencja wysyłki: ponowne wywołanie ksef-send zwraca istniejący numer bez duplikacji w KSeF
            var resendResp = await clientA.PostAsync($"/api/invoices/{invoiceId}/ksef-send", null);
            resendResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var resendDto = await resendResp.Content.ReadFromJsonAsync<KsefSubmissionResultDto>();
            resendDto!.KsefNumber.Should().Be(sendDto.KsefNumber);
            ksefServer.TotalSubmissionCount.Should().Be(1);
        }
        finally
        {
            TryDeleteDir(storageRoot);
            TryDeleteDir(dpKeysRoot);
        }
    }

    [Fact]
    public async Task KsefV2Lifecycle_HandlesPendingPolling_UpoSelfHealing_RejectionRetry_AutoSendOnIssue_AndDemoRefusal()
    {
        await pg.ResetDataAsync();
        await using var ksefServer = await LoopbackKsefV2Server.StartAsync();

        var storageRoot = Path.Combine(Path.GetTempPath(), $"sr-ksef-life-{Guid.NewGuid():N}");
        var dpKeysRoot = Path.Combine(Path.GetTempPath(), $"sr-ksef-life-dp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(storageRoot);
        Directory.CreateDirectory(dpKeysRoot);

        try
        {
            var tenantProd = Guid.NewGuid();
            var tenantDemo = Guid.NewGuid();
            var customerProd = Guid.NewGuid();
            var customerDemo = Guid.NewGuid();
            var productProd = Guid.NewGuid();
            var rentalPending = Guid.NewGuid();
            var rentalAutoSend = Guid.NewGuid();
            var rentalCancelledInv = Guid.NewGuid();
            var rentalDemo = Guid.NewGuid();
            var now = DateTime.UtcNow;

            await using (var seedDb = pg.CreateDbContext())
            {
                seedDb.EnableSystemCrossTenantAccess();
                seedDb.Tenants.AddRange(
                    new Tenant { Id = tenantProd, Name = "Baza KSeF Prod", IsDemo = false, CreatedAtUtc = now },
                    new Tenant { Id = tenantDemo, Name = "Piaskownica Demo", IsDemo = true, CreatedAtUtc = now });
                seedDb.CompanyInfos.AddRange(
                    new CompanyInfo
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantProd,
                        Name = "Baza KSeF Prod Sp. z o.o.",
                        NIP = "5261040828",
                        Address = "ul. Sportowa 10",
                        PostalCode = "00-100",
                        City = "Warszawa"
                    },
                    new CompanyInfo
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantDemo,
                        Name = "Demo Wypożyczalnia",
                        NIP = "5261040828",
                        Address = "ul. Demo 1",
                        PostalCode = "00-001",
                        City = "Warszawa"
                    });
                seedDb.Customers.AddRange(
                    new Customer { Id = customerProd, TenantId = tenantProd, FullName = "Klient Prod", Email = "prod@test.invalid", CreatedAtUtc = now },
                    new Customer { Id = customerDemo, TenantId = tenantDemo, FullName = "Klient Demo", Email = "demo@test.invalid", CreatedAtUtc = now });
                seedDb.Products.Add(new Product
                {
                    Id = productProd,
                    TenantId = tenantProd,
                    Name = "Rower Enduro",
                    Sku = "END-1",
                    DailyPrice = 200m,
                    AvailableQuantity = 5,
                    Available = true,
                    IsActive = true
                });

                seedDb.Rentals.AddRange(
                    new Rental
                    {
                        Id = rentalPending,
                        TenantId = tenantProd,
                        CustomerId = customerProd,
                        StartDateUtc = now.AddDays(-1),
                        EndDateUtc = now,
                        TotalAmount = 200m,
                        PaidAmount = 200m,
                        PaymentStatus = "Paid",
                        Status = RentalStatus.Completed,
                        Items = [new RentalItem { Id = Guid.NewGuid(), RentalId = rentalPending, ProductId = productProd, Quantity = 1, PricePerDay = 200m, Subtotal = 200m }]
                    },
                    new Rental
                    {
                        Id = rentalAutoSend,
                        TenantId = tenantProd,
                        CustomerId = customerProd,
                        StartDateUtc = now.AddDays(-1),
                        EndDateUtc = now,
                        TotalAmount = 400m,
                        PaidAmount = 400m,
                        PaymentStatus = "Paid",
                        Status = RentalStatus.Completed,
                        Items = [new RentalItem { Id = Guid.NewGuid(), RentalId = rentalAutoSend, ProductId = productProd, Quantity = 2, PricePerDay = 200m, Subtotal = 400m }]
                    },
                    new Rental
                    {
                        Id = rentalCancelledInv,
                        TenantId = tenantProd,
                        CustomerId = customerProd,
                        StartDateUtc = now.AddDays(-1),
                        EndDateUtc = now,
                        TotalAmount = 200m,
                        PaidAmount = 200m,
                        PaymentStatus = "Paid",
                        Status = RentalStatus.Completed,
                        Items = [new RentalItem { Id = Guid.NewGuid(), RentalId = rentalCancelledInv, ProductId = productProd, Quantity = 1, PricePerDay = 200m, Subtotal = 200m }]
                    },
                    new Rental
                    {
                        Id = rentalDemo,
                        TenantId = tenantDemo,
                        CustomerId = customerDemo,
                        StartDateUtc = now.AddDays(-1),
                        EndDateUtc = now,
                        TotalAmount = 150m,
                        PaidAmount = 150m,
                        PaymentStatus = "Paid",
                        Status = RentalStatus.Completed
                    });

                await seedDb.SaveChangesAsync();
            }

            await using var factory = new Etap37WebAppFactory(pg.ConnectionString, ksefServer.BaseUrl, storageRoot, dpKeysRoot);
            using var prodClient = factory.CreateClient();
            prodClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintStaffToken(Guid.NewGuid(), tenantProd, RoleNames.Owner));

            using var demoClient = factory.CreateClient();
            demoClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintStaffToken(Guid.NewGuid(), tenantDemo, RoleNames.Owner));

            // 1. Fail-closed dla tenanta Demo (403 ksef.demo.forbidden, 0 zapytań do bramki)
            var demoSave = await demoClient.PutAsJsonAsync("/api/ksef/config", new SaveKsefConfigRequest("Test", ksefServer.ExpectedToken, false, true));
            demoSave.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await demoSave.Content.ReadAsStringAsync()).Should().Contain("ksef.demo.forbidden");

            var demoTest = await demoClient.PostAsync("/api/ksef/test-connection", null);
            demoTest.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            ksefServer.CertificateRequestCount.Should().Be(0);

            // 2. Próba wysyłki przed konfiguracją -> 409 ksef.not_configured
            var invPendingResp = await prodClient.PostAsync($"/api/rentals/{rentalPending}/invoice", null);
            invPendingResp.StatusCode.Should().Be(HttpStatusCode.Created);
            var invPendingId = JsonDocument.Parse(await invPendingResp.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

            var unconfResp = await prodClient.PostAsync($"/api/invoices/{invPendingId}/ksef-send", null);
            unconfResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await unconfResp.Content.ReadAsStringAsync()).Should().Contain("ksef.not_configured");

            // 3. Konfiguracja KSeF 2.0 (bez auto-send najpierw) + test odrzucenia (450) i ponowienia + Pending -> Polling + samonaprawa UPO
            (await prodClient.PutAsJsonAsync("/api/ksef/config", new SaveKsefConfigRequest("Test", ksefServer.ExpectedToken, false, false)))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            // Symulacja odrzucenia semantycznego 450 -> Rejected z komunikatem błędu
            ksefServer.NextInvoiceStatusCode = 450;
            ksefServer.NextInvoiceStatusDescription = "Błąd weryfikacji semantyki dokumentu faktury";
            var rejResp = await prodClient.PostAsync($"/api/invoices/{invPendingId}/ksef-send", null);
            rejResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var rejDto = await rejResp.Content.ReadFromJsonAsync<KsefSubmissionResultDto>();
            rejDto!.Status.Should().Be("Rejected");
            rejDto.LastStatusCode.Should().Be(450);
            rejDto.LastError.Should().Contain("semantyki");

            // Ponowienie po korekcie -> najpierw 150 (Pending), potem polling w tle przechodzi na 200 (Accepted) z chwilowym błędem UPO (503),
            // a drugi przebieg pollingu samonaprawczo pobiera brakujące UPO!
            ksefServer.NextInvoiceStatusCode = 150;
            ksefServer.NextInvoiceStatusDescription = "Trwa przetwarzanie";
            var pendingResp = await prodClient.PostAsync($"/api/invoices/{invPendingId}/ksef-send", null);
            pendingResp.StatusCode.Should().Be(HttpStatusCode.OK);
            (await pendingResp.Content.ReadFromJsonAsync<KsefSubmissionResultDto>())!.Status.Should().Be("Pending");

            ksefServer.NextInvoiceStatusCode = 200;
            ksefServer.NextInvoiceStatusDescription = "Sukces";
            ksefServer.FailUpoDownloadOnce = true;

            using (var scope = factory.Services.CreateScope())
            {
                var ksefSvc = scope.ServiceProvider.GetRequiredService<IKsefSubmissionService>();
                var transitioned = await ksefSvc.PollPendingInvoicesAsync();
                transitioned.Should().Be(1);
            }

            await using (var afterPoll1Db = pg.CreateDbContext())
            {
                afterPoll1Db.RequireTenant(tenantProd);
                var invAfter1 = await afterPoll1Db.Invoices.SingleAsync(i => i.Id == invPendingId);
                invAfter1.KsefStatus.Should().Be(KsefSubmissionStatus.Accepted);
                invAfter1.KsefNumber.Should().NotBeNullOrWhiteSpace();
                invAfter1.KsefUpoStoragePath.Should().BeNull();
            }

            // Drugi przebieg pollingu pobiera zaległe UPO dla zaakceptowanej faktury!
            using (var scope = factory.Services.CreateScope())
            {
                var ksefSvc = scope.ServiceProvider.GetRequiredService<IKsefSubmissionService>();
                var recovered = await ksefSvc.PollPendingInvoicesAsync();
                recovered.Should().Be(1);
            }

            var recoveredUpo = await prodClient.GetAsync($"/api/invoices/{invPendingId}/ksef-upo");
            recoveredUpo.StatusCode.Should().Be(HttpStatusCode.OK);
            (await recoveredUpo.Content.ReadAsStringAsync()).Should().Contain("<Potwierdzenie");

            // 4. Anulowana faktura -> 409 ksef.cancelled_invoice
            var invCancResp = await prodClient.PostAsync($"/api/rentals/{rentalCancelledInv}/invoice", null);
            var invCancId = JsonDocument.Parse(await invCancResp.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            await using (var cancelDb = pg.CreateDbContext())
            {
                cancelDb.RequireTenant(tenantProd);
                var inv = await cancelDb.Invoices.SingleAsync(i => i.Id == invCancId);
                inv.Status = InvoiceStatus.Cancelled;
                await cancelDb.SaveChangesAsync();
            }

            var sendCancResp = await prodClient.PostAsync($"/api/invoices/{invCancId}/ksef-send", null);
            sendCancResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await sendCancResp.Content.ReadAsStringAsync()).Should().Contain("ksef.cancelled_invoice");

            // 5. AutoSendOnIssue = true -> POST /api/rentals/{id}/invoice automatycznie wysyła do KSeF i zwraca ksefNumber
            (await prodClient.PutAsJsonAsync("/api/ksef/config", new SaveKsefConfigRequest("Test", null, false, AutoSendOnIssue: true)))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            var autoResp = await prodClient.PostAsync($"/api/rentals/{rentalAutoSend}/invoice", null);
            autoResp.StatusCode.Should().Be(HttpStatusCode.Created);
            using var autoDoc = JsonDocument.Parse(await autoResp.Content.ReadAsStringAsync());
            autoDoc.RootElement.GetProperty("ksefStatus").GetString().Should().Be("Accepted");
            autoDoc.RootElement.GetProperty("ksefNumber").GetString().Should().StartWith("5261040828-20261119-");

            // 6. C1 + H1: Równoczesna podwójna wysyłka (atomowy claim -> 1 wysyłka do KSeF, 409 dla drugiego wątku) + odzysk duplikatu 440 z UPO
            (await prodClient.PutAsJsonAsync("/api/ksef/config", new SaveKsefConfigRequest("Test", null, false, AutoSendOnIssue: false)))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            var rentalConc = Guid.NewGuid();
            var rentalDup440 = Guid.NewGuid();
            await using (var extraDb = pg.CreateDbContext())
            {
                extraDb.RequireTenant(tenantProd);
                extraDb.Rentals.AddRange(
                    new Rental
                    {
                        Id = rentalConc,
                        TenantId = tenantProd,
                        CustomerId = customerProd,
                        StartDateUtc = now.AddDays(-1),
                        EndDateUtc = now,
                        TotalAmount = 200m,
                        PaidAmount = 200m,
                        PaymentStatus = "Paid",
                        Status = RentalStatus.Completed,
                        Items = [new RentalItem { Id = Guid.NewGuid(), RentalId = rentalConc, ProductId = productProd, Quantity = 1, PricePerDay = 200m, Subtotal = 200m }]
                    },
                    new Rental
                    {
                        Id = rentalDup440,
                        TenantId = tenantProd,
                        CustomerId = customerProd,
                        StartDateUtc = now.AddDays(-1),
                        EndDateUtc = now,
                        TotalAmount = 200m,
                        PaidAmount = 200m,
                        PaymentStatus = "Paid",
                        Status = RentalStatus.Completed,
                        Items = [new RentalItem { Id = Guid.NewGuid(), RentalId = rentalDup440, ProductId = productProd, Quantity = 1, PricePerDay = 200m, Subtotal = 200m }]
                    });
                await extraDb.SaveChangesAsync();
            }

            var invConcId = JsonDocument.Parse(await (await prodClient.PostAsync($"/api/rentals/{rentalConc}/invoice", null)).Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            var countBeforeConc = ksefServer.TotalSubmissionCount;
            ksefServer.SubmitDelayMs = 300;
            var t1 = prodClient.PostAsync($"/api/invoices/{invConcId}/ksef-send", null);
            var t2 = prodClient.PostAsync($"/api/invoices/{invConcId}/ksef-send", null);
            var concurrentResponses = await Task.WhenAll(t1, t2);
            ksefServer.SubmitDelayMs = 0;

            ksefServer.TotalSubmissionCount.Should().Be(countBeforeConc + 1);
            concurrentResponses.Count(r => r.StatusCode == HttpStatusCode.OK).Should().BeGreaterThanOrEqualTo(1);
            concurrentResponses.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK || r.StatusCode == HttpStatusCode.Conflict);

            // H1: Status 440 (Duplikat faktury) z originalKsefNumber + originalSessionReferenceNumber -> Accepted + UPO XML!
            var invDupId = JsonDocument.Parse(await (await prodClient.PostAsync($"/api/rentals/{rentalDup440}/invoice", null)).Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
            ksefServer.NextInvoiceStatusCode = 440;
            ksefServer.NextInvoiceStatusDescription = "Duplikat faktury";
            ksefServer.NextInvoiceStatusExtensions = new Dictionary<string, string>
            {
                ["originalKsefNumber"] = "5261040828-20261119-ORIG440AAAA-99",
                ["originalSessionReferenceNumber"] = "20261119-SO-ORIGSESSION440000000"
            };
            var dupResp = await prodClient.PostAsync($"/api/invoices/{invDupId}/ksef-send", null);
            dupResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var dupDto = await dupResp.Content.ReadFromJsonAsync<KsefSubmissionResultDto>();
            dupDto!.Status.Should().Be("Accepted");
            dupDto.KsefNumber.Should().Be("5261040828-20261119-ORIG440AAAA-99");
            dupDto.HasUpo.Should().BeTrue();
            var dupUpo = await prodClient.GetStringAsync($"/api/invoices/{invDupId}/ksef-upo");
            dupUpo.Should().Contain("5261040828-20261119-ORIG440AAAA-99");

            // L1 + L2: niezaszyfrowany / uszkodzony token w bazie -> fail-closed 422 ksef.token_unreadable (zero 500)
            await using (var corruptDb = pg.CreateDbContext())
            {
                corruptDb.RequireTenant(tenantProd);
                var cfgRow = await corruptDb.KsefConfigs.SingleAsync();
                cfgRow.EncryptedToken = "RAW-PLAINTEXT-NOT-ALLOWED";
                var invForUnreadable = await corruptDb.Invoices.SingleAsync(i => i.Id == invPendingId);
                invForUnreadable.KsefUpoStoragePath = null; // wymusza wejście w odświeżenie i odczyt tokenu
                await corruptDb.SaveChangesAsync();
            }
            var unreadableResp = await prodClient.PostAsync($"/api/invoices/{invPendingId}/ksef-refresh", null);
            unreadableResp.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await unreadableResp.Content.ReadAsStringAsync()).Should().Contain("ksef.token_unreadable");
        }
        finally
        {
            TryDeleteDir(storageRoot);
            TryDeleteDir(dpKeysRoot);
        }
    }

    [Fact]
    public async Task Net11ZstandardResponseCompression_CompressesResponsesWhenClientNegotiatesZstd()
    {
        await pg.ResetDataAsync();
        await using var ksefServer = await LoopbackKsefV2Server.StartAsync();
        var storageRoot = Path.Combine(Path.GetTempPath(), $"sr-zstd-storage-{Guid.NewGuid():N}");
        var dpKeysRoot = Path.Combine(Path.GetTempPath(), $"sr-zstd-dpkeys-{Guid.NewGuid():N}");
        Directory.CreateDirectory(storageRoot);
        Directory.CreateDirectory(dpKeysRoot);

        try
        {
            await using var factory = new Etap37WebAppFactory(pg.ConnectionString, ksefServer.BaseUrl, storageRoot, dpKeysRoot);
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false
            });

            using var req = new HttpRequestMessage(HttpMethod.Get, "/terms");
            req.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("zstd"));
            using var resp = await client.SendAsync(req);

            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Content.Headers.ContentEncoding.Should().Contain("zstd");

            var compressedBytes = await resp.Content.ReadAsByteArrayAsync();
            compressedBytes.Length.Should().BeGreaterThan(16);
            // Zstandard magic number (RFC 8878): 0x28 0xB5 0x2F 0xFD
            compressedBytes[0].Should().Be(0x28);
            compressedBytes[1].Should().Be(0xB5);
            compressedBytes[2].Should().Be(0x2F);
            compressedBytes[3].Should().Be(0xFD);

            using var compressedStream = new MemoryStream(compressedBytes);
            await using var zstd = new ZstandardStream(compressedStream, CompressionMode.Decompress);
            using var reader = new StreamReader(zstd, Encoding.UTF8);
            var decompressedHtml = await reader.ReadToEndAsync();
            decompressedHtml.Should().Contain("Regulamin");

            // M6 (BREACH defense-in-depth): endpointy uwierzytelniania (/api/auth/*) NIE podlegają kompresji HTTP
            using var authReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/status");
            authReq.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("zstd"));
            using var authResp = await client.SendAsync(authReq);
            authResp.StatusCode.Should().Be(HttpStatusCode.OK);
            authResp.Content.Headers.ContentEncoding.Should().BeEmpty();
        }
        finally
        {
            TryDeleteDir(storageRoot);
            TryDeleteDir(dpKeysRoot);
        }
    }

    [Fact]
    public async Task DashboardMetricsService_MatchesPaymentsViewParity_ForDepositPaid_Refunded_DepositRefunded_AndDamageCharge()
    {
        await pg.ResetDataAsync();

        var tenantId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var nowUtc = DateTime.UtcNow;
        var todayLocal = PolishTimeZone.Today;
        var todayStartUtc = PolishTimeZone.ToUtc(todayLocal);
        var tomorrowStartUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(1));
        var todayNoonUtc = PolishTimeZone.ToUtc(todayLocal.AddHours(12));
        var todayEarlyPastUtc = todayStartUtc.AddSeconds(1);
        var todayLateFutureUtc = tomorrowStartUtc.AddSeconds(-1);

        Rental[] seeded;
        await using (var db = pg.CreateDbContext())
        {
            db.EnableSystemCrossTenantAccess();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "Parity Shop", CreatedAtUtc = nowUtc });
            db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, FullName = "Klient Parity", CreatedAtUtc = nowUtc });

            seeded =
            [
                // 1) DepositPaid (kaucja online pobrana, czynsz 400 zł NIE opłacony!) — start dzisiaj o 00:00:01 (zawsze due today + overdue + unpaid)
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = todayEarlyPastUtc,
                    EndDateUtc = tomorrowStartUtc,
                    TotalAmount = 400m,
                    DepositAmount = 150m,
                    PaidAmount = 0m,
                    DepositPaidAtUtc = nowUtc.AddDays(-1),
                    PaymentStatus = "DepositPaid",
                    Status = RentalStatus.Confirmed
                },
                // 2) Refunded na aktywnym wynajmie (PaidAmount miał starą wartość 300, ale PaymentStatus=Refunded -> GetPaidAmount == 0, outstanding == 300)
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = nowUtc.AddDays(-2),
                    EndDateUtc = tomorrowStartUtc,
                    TotalAmount = 300m,
                    PaidAmount = 300m,
                    PaidAtUtc = todayNoonUtc,
                    PaymentStatus = "Refunded",
                    Status = RentalStatus.Active
                },
                // 3) Częściowo opłacony z naliczoną szkodą DamageCharge = 120 zł (brak kaucji -> outstanding = 200 + 120 = 320 zł)
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = todayLateFutureUtc,
                    EndDateUtc = tomorrowStartUtc,
                    TotalAmount = 500m,
                    PaidAmount = 300m,
                    PaidAtUtc = todayNoonUtc,
                    DamageCharge = 120m,
                    PaymentStatus = "Partial",
                    Status = RentalStatus.Confirmed
                },
                // 4) DepositRefunded po pełnym opłaceniu czynszu (Completed) -> całkowicie opłacony, NIE wchodzi do Unpaid/Due/Overdue
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = todayNoonUtc,
                    EndDateUtc = todayNoonUtc.AddHours(2),
                    TotalAmount = 250m,
                    DepositAmount = 100m,
                    PaidAmount = 250m,
                    ReturnDepositRefund = 100m,
                    PaidAtUtc = todayNoonUtc,
                    PaymentStatus = "DepositRefunded",
                    Status = RentalStatus.Completed
                },
                // 5) M5: Czynsz w pełni opłacony (200/200), ale otwarta szkoda DamageCharge = 85 zł -> musi trafić do DueTodayAmount i OverdueAmount!
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = todayEarlyPastUtc,
                    EndDateUtc = tomorrowStartUtc,
                    TotalAmount = 200m,
                    PaidAmount = 200m,
                    PaidAtUtc = todayEarlyPastUtc,
                    DamageCharge = 85m,
                    PaymentStatus = "Paid",
                    Status = RentalStatus.Active
                }
            ];

            db.Rentals.AddRange(seeded);
            await db.SaveChangesAsync();
        }

        var metricsService = new DashboardMetricsService(new SimplePostgresFactory(pg));
        var metrics = await metricsService.GetAsync(tenantId);

        var expectedUnpaid = seeded.Count(r =>
            r.Status is RentalStatus.Pending or RentalStatus.Confirmed or RentalStatus.Active
            && !RentalGuards.IsRentalPaid(r));
        var expectedDueToday = seeded
            .Where(r => r.Status is not (RentalStatus.Cancelled or RentalStatus.Draft)
                        && RentalGuards.GetOutstandingAmount(r) > 0m
                        && r.StartDateUtc >= todayStartUtc && r.StartDateUtc < tomorrowStartUtc)
            .Sum(RentalGuards.GetOutstandingAmount);
        var expectedOverdue = seeded
            .Where(r => r.Status is not (RentalStatus.Cancelled or RentalStatus.Draft or RentalStatus.Completed)
                        && RentalGuards.GetOutstandingAmount(r) > 0m
                        && r.StartDateUtc < nowUtc)
            .Sum(RentalGuards.GetOutstandingAmount);

        expectedUnpaid.Should().Be(3); // DepositPaid + Refunded + Partial (nr 5 ma opłacony czynsz, ale ma otwartą szkodę 85 zł)
        metrics.UnpaidRentals.Should().Be(expectedUnpaid);
        metrics.DueTodayAmount.Should().Be(expectedDueToday); // 400 + 320 + 85 = 805 zł
        metrics.OverdueAmount.Should().Be(expectedOverdue);   // 400 + 300 + 85 = 785 zł
        metrics.PaidTodayAmount.Should().Be(750m); // 300 (Partial) + 250 (DepositRefunded) + 200 (Active with damage)
    }

    [Fact]
    public async Task DashboardMetricsService_GetTodayTimelineAsync_ConsolidatesPickupsReturnsAndOverdueInSingleQuery()
    {
        var tenantId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var todayLocal = PolishTimeZone.Today;
        var pickupStartUtc = PolishTimeZone.ToUtc(todayLocal.AddHours(10));
        var pickupEndUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(2).AddHours(17));
        var returnStartUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(-2).AddHours(9));
        var returnEndUtc = PolishTimeZone.ToUtc(todayLocal.AddHours(15));
        var overdueStartUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(-4).AddHours(9));
        var overdueEndUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(-1).AddHours(16));

        var pickupRentalId = Guid.NewGuid();
        var returnRentalId = Guid.NewGuid();
        var overdueRentalId = Guid.NewGuid();

        await using (var db = pg.CreateDbContext())
        {
            db.EnableSystemCrossTenantAccess();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "Timeline Test Shop", IsDemo = false, CreatedAtUtc = DateTime.UtcNow });
            db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, FullName = "Anna Kowalska", Email = "anna@timeline.test" });
            db.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenantId,
                Name = "Narty All-Mountain",
                Sku = "TL-001",
                DailyPrice = 100m,
                AvailableQuantity = 5,
                IsActive = true
            });

            var rentals = new List<Rental>
            {
                // 1) Dzisiejsze wydanie (jeszcze niewydane)
                new()
                {
                    Id = pickupRentalId,
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = pickupStartUtc,
                    EndDateUtc = pickupEndUtc,
                    Status = RentalStatus.Confirmed,
                    TotalAmount = 200m
                },
                // 2) Dzisiejszy zwrot (jeszcze niezwrócony)
                new()
                {
                    Id = returnRentalId,
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = returnStartUtc,
                    EndDateUtc = returnEndUtc,
                    IssuedAtUtc = returnStartUtc,
                    Status = RentalStatus.Active,
                    TotalAmount = 300m
                },
                // 3) Spóźniony aktywny wynajem sprzed północy
                new()
                {
                    Id = overdueRentalId,
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = overdueStartUtc,
                    EndDateUtc = overdueEndUtc,
                    IssuedAtUtc = overdueStartUtc,
                    Status = RentalStatus.Active,
                    TotalAmount = 400m
                },
                // 4) Anulowany i Draft w tym samym oknie — muszą zostać wykluczone
                new()
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = pickupStartUtc,
                    EndDateUtc = returnEndUtc,
                    Status = RentalStatus.Cancelled,
                    TotalAmount = 150m
                },
                new()
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = pickupStartUtc,
                    EndDateUtc = returnEndUtc,
                    Status = RentalStatus.Draft,
                    TotalAmount = 150m
                }
            };

            db.Rentals.AddRange(rentals);
            db.RentalItems.AddRange(
                new RentalItem { Id = Guid.NewGuid(), RentalId = pickupRentalId, ProductId = productId, Quantity = 2, PricePerDay = 100m, Subtotal = 200m },
                new RentalItem { Id = Guid.NewGuid(), RentalId = returnRentalId, ProductId = productId, Quantity = 3, PricePerDay = 100m, Subtotal = 300m },
                new RentalItem { Id = Guid.NewGuid(), RentalId = overdueRentalId, ProductId = productId, Quantity = 1, PricePerDay = 100m, Subtotal = 400m }
            );
            await db.SaveChangesAsync();
        }

        var metricsService = new DashboardMetricsService(new SimplePostgresFactory(pg));
        var events = await metricsService.GetTodayTimelineAsync(tenantId);

        events.Should().HaveCount(3);
        events.Should().BeInAscendingOrder(e => e.LocalTime);

        var overdueEvt = events.Single(e => e.Type == TimelineEventType.Overdue);
        overdueEvt.RentalId.Should().Be(overdueRentalId);
        overdueEvt.CustomerName.Should().Be("Anna Kowalska");
        overdueEvt.Summary.Should().StartWith("Spóźniony zwrot");

        var pickupEvt = events.Single(e => e.Type == TimelineEventType.Pickup);
        pickupEvt.RentalId.Should().Be(pickupRentalId);
        pickupEvt.Summary.Should().Be("Wydanie · 2 szt.");

        var returnEvt = events.Single(e => e.Type == TimelineEventType.Return);
        returnEvt.RentalId.Should().Be(returnRentalId);
        returnEvt.Summary.Should().Be("Zwrot · 3 szt.");
    }

    private static string MintStaffToken(Guid userId, Guid tenantId, string role)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString("D")),
            new Claim(ClaimTypes.Email, "owner@etap37.test"),
            new Claim(ClaimTypes.Name, "owner@etap37.test"),
            new Claim(ClaimTypes.Role, role),
            new Claim("tenant-id", tenantId.ToString("D"))
        };

        var jwt = new JwtSecurityToken(
            issuer: "SportRental",
            audience: "SportRental.Client",
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(30),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private sealed class SimplePostgresFactory(PostgresFixture pg) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => pg.CreateUnscopedDbContext();
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(pg.CreateUnscopedDbContext());
    }

    private sealed class Etap37WebAppFactory(
        string connectionString,
        string ksefTestBaseUrl,
        string storageRoot,
        string dpKeysRoot) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["Kombajn:RunId"] = "etap37-ksef-net11-run",
                    ["Kombajn:QaMode"] = "false",
                    ["Jwt:SigningKey"] = TestSigningKey,
                    ["Jwt:Issuer"] = "SportRental",
                    ["Jwt:Audience"] = "SportRental.Client",
                    ["Email:Smtp:Enabled"] = "false",
                    ["Sms:Provider"] = "Console",
                    ["BackgroundServices:Enabled"] = "false",
                    ["Storage:Provider"] = "AppData",
                    ["Storage:RootPath"] = storageRoot,
                    ["DataProtection:KeysDirectory"] = dpKeysRoot,
                    ["Ksef:TestBaseUrl"] = ksefTestBaseUrl
                });
            });
        }
    }
}
