using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.RegularExpressions;
using System.Web;
using System.Xml.Linq;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using SportRental.Admin.Services.Invoices;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;
using SportRental.Shared.Legal;
using SportRental.Shared.Models;
using SportRental.Shared.Services;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class Etap31DeepQaAndB2bInvoicesPostgresTests(PostgresFixture pg)
{
    private const string TestSigningKey = "etap31-deep-qa-b2b-invoices-jwt-signing-key-32b!!";

    [Fact]
    public async Task StaticSsrAccountRoutes_PersistManagePhoneAndPasswordPost_AndHandleMalformedTokensAndMissing2faWithout500()
    {
        await pg.ResetDataAsync();

        await using var factory = new Etap31WebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://127.0.0.1"),
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        const string email = "owner.ssr.etap31@rentspot.test";
        const string oldPassword = "StareHaslo!2026Etap31";
        const string newPassword = "NoweHaslo!2026Zmienione9";
        var userId = await SeedConfirmedOwnerAsync(factory.Services, email, oldPassword);

        // 1. Brak ciasteczka 2FA na /Account/LoginWith2fa i /Account/LoginWithRecoveryCode -> 302 do /Account/Login (nigdy 500)
        var twoFaResp = await client.GetAsync("/Account/LoginWith2fa");
        twoFaResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        twoFaResp.Headers.Location!.ToString().Should().Contain("/Account/Login");

        var recoveryResp = await client.GetAsync("/Account/LoginWithRecoveryCode");
        recoveryResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        recoveryResp.Headers.Location!.ToString().Should().Contain("/Account/Login");

        // 2. Uszkodzony ciąg Base64Url w ResetPassword / ConfirmEmail / ConfirmEmailChange -> brak FormatException (500)
        var badResetResp = await client.GetAsync("/Account/ResetPassword?code=!!!NOT_VALID_BASE64!!!");
        ((int)badResetResp.StatusCode).Should().BeLessThan(500);

        var badConfirmResp = await client.GetAsync($"/Account/ConfirmEmail?userId={userId:D}&code=!!!NOT_VALID_BASE64!!!");
        ((int)badConfirmResp.StatusCode).Should().BeLessThan(500);

        var badEmailChangeResp = await client.GetAsync($"/Account/ConfirmEmailChange?userId={userId:D}&email=nowy@rentspot.test&code=!!!NOT_VALID_BASE64!!!");
        ((int)badEmailChangeResp.StatusCode).Should().BeLessThan(500);

        // Link z maila prowadzi do logowania, na którym widać, że adres jest potwierdzony.
        string confirmationCode;
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            confirmationCode = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes(
                await users.GenerateEmailConfirmationTokenAsync((await users.FindByEmailAsync(email))!)));
        }
        var confirmed = await client.GetAsync($"/Account/ConfirmEmail?userId={userId:D}&code={confirmationCode}&returnUrl=%2Fdashboard");
        confirmed.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var signIn = confirmed.Headers.Location!.ToString();
        signIn.Should().EndWith("/Account/Login?emailConfirmed=true&ReturnUrl=%2Fdashboard");
        (await client.GetStringAsync(signIn)).Should().Contain("Adres e-mail jest potwierdzony");

        // 3. Logowanie formularzem Static SSR /Account/Login
        var loginGet = await client.GetAsync("/Account/Login");
        loginGet.StatusCode.Should().Be(HttpStatusCode.OK);
        var loginFields = ExtractFormHiddenFields(await loginGet.Content.ReadAsStringAsync(), "login");
        loginFields["Input.Email"] = email;
        loginFields["Input.Password"] = oldPassword;

        var loginPost = await client.PostAsync("/Account/Login", new FormUrlEncodedContent(loginFields));
        loginPost.StatusCode.Should().Be(HttpStatusCode.Redirect);

        // 4. Zapis numeru telefonu na Static SSR POST /Account/Manage (Input.PhoneNumber musi przetrwać bindowanie!)
        var manageGet = await client.GetAsync("/Account/Manage");
        manageGet.StatusCode.Should().Be(HttpStatusCode.OK);
        var manageHtml = await manageGet.Content.ReadAsStringAsync();
        manageHtml.Should().Contain("name=\"Input.PhoneNumber\"");

        var profileFields = ExtractFormHiddenFields(manageHtml, "profile");
        profileFields["Input.PhoneNumber"] = "+48 509 408 307";

        var managePost = await client.PostAsync("/Account/Manage", new FormUrlEncodedContent(profileFields));
        managePost.StatusCode.Should().Be(HttpStatusCode.Redirect);

        await using (var verifyDb = pg.CreateDbContext())
        {
            var persistedUser = await verifyDb.Users.SingleAsync(u => u.Id == userId);
            persistedUser.PhoneNumber.Should().Be("+48 509 408 307");
        }

        // 5. Zmiana hasła na Static SSR POST /Account/Manage/ChangePassword
        var pwGet = await client.GetAsync("/Account/Manage/ChangePassword");
        pwGet.StatusCode.Should().Be(HttpStatusCode.OK);
        var pwHtml = await pwGet.Content.ReadAsStringAsync();
        pwHtml.Should().Contain("name=\"Input.OldPassword\"");
        pwHtml.Should().Contain("name=\"Input.NewPassword\"");

        var pwFields = ExtractFormHiddenFields(pwHtml, "change-password");
        pwFields["Input.OldPassword"] = oldPassword;
        pwFields["Input.NewPassword"] = newPassword;
        pwFields["Input.ConfirmPassword"] = newPassword;

        var pwPost = await client.PostAsync("/Account/Manage/ChangePassword", new FormUrlEncodedContent(pwFields));
        pwPost.StatusCode.Should().Be(HttpStatusCode.Redirect);

        using (var scope = factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var reloaded = await userManager.FindByIdAsync(userId.ToString("D"));
            reloaded.Should().NotBeNull();
            (await userManager.CheckPasswordAsync(reloaded!, newPassword)).Should().BeTrue();
        }
    }

    [Fact]
    public async Task B2bCustomerFlow_GuestSessionAndCustomerApi_GenerateVatInvoicePdf_AndKsefFa3XmlWithBuyerNip_AndFailClosedOnInvalidDbNip()
    {
        await pg.ResetDataAsync();

        var tenantId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var b2bRentalId = Guid.NewGuid();
        var b2cCustomerId = Guid.NewGuid();
        var b2cRentalId = Guid.NewGuid();

        await using (var seedDb = pg.CreateDbContext())
        {
            seedDb.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = "Tatry Ski B2B Sp. z o.o.",
                IsDemo = false
            });
            seedDb.CompanyInfos.Add(new CompanyInfo
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = "Tatry Ski B2B Sp. z o.o.",
                NIP = "5261040828",
                Address = "ul. Krupówki 15",
                PostalCode = "34-500",
                City = "Zakopane",
                Voivodeship = "małopolskie"
            });
            seedDb.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenantId,
                Name = "Narty Skiturowe Dynafit Radical",
                Sku = "SKITOUR-01",
                Category = "Narty",
                DailyPrice = 123.00m,
                AvailableQuantity = 5,
                IsActive = true
            });
            seedDb.Customers.Add(new Customer
            {
                Id = b2cCustomerId,
                TenantId = tenantId,
                FullName = "Anna Konsument",
                Email = "anna.b2c@klient.test",
                PhoneNumber = "+48501111222"
            });
            await seedDb.SaveChangesAsync();
        }

        await using var factory = new Etap31WebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://127.0.0.1"),
            AllowAutoRedirect = false
        });

        // 1. POST /api/auth/guest-session odrzuca błędny NIP (fail-closed 400)
        var invalidNipResp = await client.PostAsJsonAsync("/api/auth/guest-session", new GuestSessionPayload
        {
            FullName = "Piotr Przedsiębiorca",
            Email = "piotr@firma-b2b.test",
            PhoneNumber = "+48600800900",
            CompanyName = "Górska Akademia Narciarska Sp. z o.o.",
            Nip = "1234567890"
        });
        invalidNipResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 2. POST /api/auth/guest-session akceptuje i normalizuje poprawny NIP z prefiksem PL i myślnikami
        var validB2bResp = await client.PostAsJsonAsync("/api/auth/guest-session", new GuestSessionPayload
        {
            FullName = "Piotr Przedsiębiorca",
            Email = "piotr@firma-b2b.test",
            PhoneNumber = "+48600800900",
            Address = "ul. Przemysłowa 8, 30-701 Kraków",
            CompanyName = "  Górska Akademia Narciarska Sp. z o.o.  ",
            Nip = "PL 525-234-40-78"
        });
        validB2bResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var guestBody = await validB2bResp.Content.ReadFromJsonAsync<GuestSessionResult>();
        guestBody.Should().NotBeNull();
        var b2bCustomerId = guestBody!.CustomerId;

        await using (var seedNotesDb = pg.CreateDbContext())
        {
            seedNotesDb.EnableSystemCrossTenantAccess();
            var b2bCustEntity = await seedNotesDb.Customers.IgnoreQueryFilters().SingleAsync(c => c.Id == b2bCustomerId);
            b2bCustEntity.Notes = "Poufna notatka personelu CRM — nigdy nie wysyłać klientowi";
            await seedNotesDb.SaveChangesAsync();
        }

        // 2B. ServerClientHttpHandler (prerender in-process): ukrywa notatki CRM przed klientem i odrzuca odczyt bez customer-id claim
        using (var prerenderScope = factory.Services.CreateScope())
        {
            var httpContextAccessor = prerenderScope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>();
            var customerPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
                new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, b2bCustomerId.ToString("D")),
                    new Claim(ClaimTypes.Email, "piotr@firma-b2b.test"),
                    new Claim("customer-id", b2bCustomerId.ToString("D"))
                },
                "TestCookie"));
            httpContextAccessor.HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
            {
                RequestServices = prerenderScope.ServiceProvider,
                User = customerPrincipal
            };

            var inProcessHandler = prerenderScope.ServiceProvider.GetRequiredService<SportRental.Admin.Services.ClientHosting.ServerClientHttpHandler>();
            using var inProcessClient = new HttpClient(inProcessHandler, disposeHandler: false)
            {
                BaseAddress = new Uri("https://rentspot.local")
            };

            var selfByEmailResp = await inProcessClient.GetAsync("/api/customers/by-email?email=piotr%40firma-b2b.test");
            selfByEmailResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var selfDto = await selfByEmailResp.Content.ReadFromJsonAsync<CustomerDto>();
            selfDto.Should().NotBeNull();
            selfDto!.Nip.Should().Be("5252344078");
            selfDto.Notes.Should().BeNull("notatki wewnętrzne CRM nie mogą wyciekać do sesji klienta w przeglądarce");

            // Brak claimu customer-id (np. niezweryfikowany e-mail) nie może pozwolić na pobranie cudzego rekordu po samym adresie e-mail
            httpContextAccessor.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString("D")),
                    new Claim(ClaimTypes.Email, "anna.b2c@klient.test")
                },
                "TestCookie"));
            var unverifiedEmailResp = await inProcessClient.GetAsync("/api/customers/by-email?email=anna.b2c%40klient.test");
            unverifiedEmailResp.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        await using (var seedRentalsDb = pg.CreateDbContext())
        {
            var persistedB2b = await seedRentalsDb.Customers.IgnoreQueryFilters().SingleAsync(c => c.Id == b2bCustomerId);
            persistedB2b.CompanyName.Should().Be("Górska Akademia Narciarska Sp. z o.o.");
            persistedB2b.Nip.Should().Be("5252344078");

            var nowUtc = DateTime.UtcNow;
            seedRentalsDb.Rentals.AddRange(
                new Rental
                {
                    Id = b2bRentalId,
                    TenantId = tenantId,
                    CustomerId = b2bCustomerId,
                    Status = RentalStatus.Completed,
                    StartDateUtc = nowUtc.AddDays(-3),
                    EndDateUtc = nowUtc.AddDays(-1),
                    TotalAmount = 246.00m,
                    PaidAmount = 246.00m,
                    PaidAtUtc = nowUtc.AddDays(-3),
                    PaymentMethod = "Przelew"
                },
                new Rental
                {
                    Id = b2cRentalId,
                    TenantId = tenantId,
                    CustomerId = b2cCustomerId,
                    Status = RentalStatus.Completed,
                    StartDateUtc = nowUtc.AddDays(-2),
                    EndDateUtc = nowUtc.AddDays(-1),
                    TotalAmount = 123.00m,
                    PaidAmount = 123.00m,
                    PaidAtUtc = nowUtc.AddDays(-2),
                    PaymentMethod = "BLIK"
                });
            seedRentalsDb.RentalItems.AddRange(
                new RentalItem
                {
                    Id = Guid.NewGuid(),
                    RentalId = b2bRentalId,
                    ProductId = productId,
                    Quantity = 1,
                    PricePerDay = 123.00m,
                    Subtotal = 246.00m
                },
                new RentalItem
                {
                    Id = Guid.NewGuid(),
                    RentalId = b2cRentalId,
                    ProductId = productId,
                    Quantity = 1,
                    PricePerDay = 123.00m,
                    Subtotal = 123.00m
                });
            await seedRentalsDb.SaveChangesAsync();
        }

        // 3. Wystawienie faktury VAT dla klienta B2B oraz konsumenta B2C
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintOwnerToken(ownerId, tenantId));

        var createB2bInv = await client.PostAsync($"/api/rentals/{b2bRentalId}/invoice", null);
        createB2bInv.StatusCode.Should().Be(HttpStatusCode.Created);

        var createB2cInv = await client.PostAsync($"/api/rentals/{b2cRentalId}/invoice", null);
        createB2cInv.StatusCode.Should().Be(HttpStatusCode.Created);

        Guid b2bInvoiceId;
        Guid b2cInvoiceId;
        await using (var invDb = pg.CreateDbContext())
        {
            b2bInvoiceId = (await invDb.Invoices.IgnoreQueryFilters().SingleAsync(i => i.RentalId == b2bRentalId)).Id;
            b2cInvoiceId = (await invDb.Invoices.IgnoreQueryFilters().SingleAsync(i => i.RentalId == b2cRentalId)).Id;
        }

        // 4. Pobranie PDF faktury B2B z osadzoną rodziną czcionek Outfit
        var pdfResp = await client.GetAsync($"/api/invoices/{b2bInvoiceId}/pdf");
        pdfResp.StatusCode.Should().Be(HttpStatusCode.OK);
        pdfResp.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        var pdfBytes = await pdfResp.Content.ReadAsByteArrayAsync();
        pdfBytes.Should().StartWith(new byte[] { 0x25, 0x50, 0x44, 0x46 });
        pdfBytes.Length.Should().BeGreaterThan(2_000);

        // 5. Eksport KSeF FA(3) XML dla B2B: <Podmiot2><DaneIdentyfikacyjne><NIP>5252344078</NIP><Nazwa>Firma...</Nazwa>
        XNamespace ns = KsefInvoiceExportService.KsefFa3Namespace;
        var b2bXmlResp = await client.GetAsync($"/api/invoices/{b2bInvoiceId}/ksef-xml");
        b2bXmlResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var b2bDoc = XDocument.Parse(await b2bXmlResp.Content.ReadAsStringAsync());
        var podmiot2B2b = b2bDoc.Root!.Element(ns + "Podmiot2")!.Element(ns + "DaneIdentyfikacyjne")!;
        podmiot2B2b.Element(ns + "NIP")!.Value.Should().Be("5252344078");
        podmiot2B2b.Element(ns + "BrakID").Should().BeNull();
        podmiot2B2b.Element(ns + "Nazwa")!.Value.Should().Be("Górska Akademia Narciarska Sp. z o.o.");

        // 6. Eksport KSeF FA(3) XML dla B2C: <Podmiot2><DaneIdentyfikacyjne><BrakID>1</BrakID><Nazwa>Anna Konsument</Nazwa>
        var b2cXmlResp = await client.GetAsync($"/api/invoices/{b2cInvoiceId}/ksef-xml");
        b2cXmlResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var b2cDoc = XDocument.Parse(await b2cXmlResp.Content.ReadAsStringAsync());
        var podmiot2B2c = b2cDoc.Root!.Element(ns + "Podmiot2")!.Element(ns + "DaneIdentyfikacyjne")!;
        podmiot2B2c.Element(ns + "BrakID")!.Value.Should().Be("1");
        podmiot2B2c.Element(ns + "NIP").Should().BeNull();
        podmiot2B2c.Element(ns + "Nazwa")!.Value.Should().Be("Anna Konsument");

        // 7. Eksport rejestru CSV zawiera kolumny NipNabywcy i NazwaFirmyNabywcy
        var csvResp = await client.GetAsync("/api/invoices/export-csv");
        csvResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var csvText = await csvResp.Content.ReadAsStringAsync();
        csvText.Should().Contain("NumerFaktury;DataWystawienia;TerminPlatnosci");
        csvText.Should().Contain(";NipNabywcy;NazwaFirmyNabywcy");
        csvText.Should().Contain(";5252344078;Górska Akademia Narciarska Sp. z o.o.");

        // 8A. Niezmienność wystawionych faktur VAT (art. 106e): późniejsza zmiana lub wyczyszczenie NIP na profilu Customer
        //     nie może wstecznie zmienić wystawionej faktury B2B ani zamienić wystawionej faktury B2C w B2B.
        await using (var mutateCustomerDb = pg.CreateDbContext())
        {
            var b2bCustomer = await mutateCustomerDb.Customers.IgnoreQueryFilters().SingleAsync(x => x.Id == b2bCustomerId);
            b2bCustomer.CompanyName = null;
            b2bCustomer.Nip = null;

            var b2cCustomer = await mutateCustomerDb.Customers.IgnoreQueryFilters().SingleAsync(x => x.Id == b2cCustomerId);
            b2cCustomer.CompanyName = "Późniejsza Firma Sp. z o.o.";
            b2cCustomer.Nip = "5252344078";

            await mutateCustomerDb.SaveChangesAsync();
        }

        var frozenB2bXmlResp = await client.GetAsync($"/api/invoices/{b2bInvoiceId}/ksef-xml");
        frozenB2bXmlResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var frozenB2bIdent = XDocument.Parse(await frozenB2bXmlResp.Content.ReadAsStringAsync())
            .Root!.Element(ns + "Podmiot2")!.Element(ns + "DaneIdentyfikacyjne")!;
        frozenB2bIdent.Element(ns + "NIP")!.Value.Should().Be("5252344078");
        frozenB2bIdent.Element(ns + "Nazwa")!.Value.Should().Be("Górska Akademia Narciarska Sp. z o.o.");

        var frozenB2cXmlResp = await client.GetAsync($"/api/invoices/{b2cInvoiceId}/ksef-xml");
        frozenB2cXmlResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var frozenB2cIdent = XDocument.Parse(await frozenB2cXmlResp.Content.ReadAsStringAsync())
            .Root!.Element(ns + "Podmiot2")!.Element(ns + "DaneIdentyfikacyjne")!;
        frozenB2cIdent.Element(ns + "BrakID")!.Value.Should().Be("1");
        frozenB2cIdent.Element(ns + "NIP").Should().BeNull();
        frozenB2cIdent.Element(ns + "Nazwa")!.Value.Should().Be("Anna Konsument");

        // 8B. Fail-closed: nieprawidłowy NIP nabywcy zapisany historycznie na fakturze / kliencie zwraca 422 UnprocessableEntity przy eksporcie KSeF
        await using (var corruptDb = pg.CreateDbContext())
        {
            var inv = await corruptDb.Invoices.IgnoreQueryFilters().SingleAsync(x => x.Id == b2bInvoiceId);
            inv.BuyerNip = "1234567890";
            await corruptDb.SaveChangesAsync();
        }

        var corruptedXmlResp = await client.GetAsync($"/api/invoices/{b2bInvoiceId}/ksef-xml");
        corruptedXmlResp.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task GdprPersonalDataAndExternalLogins_ExportWithoutTotpSecret_RenderPolishUi_AndScrubRefreshTokensAndPiiOnDelete()
    {
        await pg.ResetDataAsync();

        await using var factory = new Etap31WebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://127.0.0.1"),
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        const string email = "gdpr.owner.etap40@rentspot.test";
        const string password = "HasloGdpr!2026Etap40";
        var userId = await SeedConfirmedOwnerAsync(factory.Services, email, password);
        var customerId = Guid.NewGuid();
        var rentalId = Guid.NewGuid();

        // Powiąż konto z rekordem Customer, dodaj klucz TOTP, RefreshToken, rozmowę AI i zgłoszenie UserFeedback
        using (var scope = factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = (await userManager.FindByIdAsync(userId.ToString("D")))!;
            await userManager.ResetAuthenticatorKeyAsync(user);
            var totpSecret = await userManager.GetAuthenticatorKeyAsync(user);
            totpSecret.Should().NotBeNullOrWhiteSpace();
            await userManager.AddClaimAsync(user, new Claim("customer-id", customerId.ToString("D")));
        }

        Guid seededTenantId;
        await using (var seedDb = pg.CreateDbContext())
        {
            seedDb.EnableSystemCrossTenantAccess();
            var userRow = await seedDb.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
            seededTenantId = userRow.TenantId!.Value;

            seedDb.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = seededTenantId,
                FullName = "Tomasz Rodo",
                Email = email,
                PhoneNumber = "+48 512 300 400",
                DocumentNumber = "ABC123456",
                CompanyName = "Rodo Watersports Sp. z o.o.",
                Nip = "5261040828",
                Address = "ul. Morska 9, 84-150 Hel",
                ReviewEmailsOptOut = false
            });
            seedDb.Products.Add(new Product
            {
                Id = Guid.NewGuid(),
                TenantId = seededTenantId,
                Name = "Deska RODO Test",
                Sku = "RODO-SUP-1",
                Category = "SUP",
                DailyPrice = 120m,
                AvailableQuantity = 2,
                IsActive = true,
                Available = true
            });
            seedDb.Rentals.Add(new Rental
            {
                Id = rentalId,
                TenantId = seededTenantId,
                CustomerId = customerId,
                StartDateUtc = DateTime.UtcNow.AddDays(-1),
                EndDateUtc = DateTime.UtcNow.AddDays(1),
                Status = RentalStatus.Active,
                RentalType = RentalType.Daily,
                Source = RentalSource.InStore,
                TotalAmount = 240m,
                PaidAmount = 240m,
                PaymentStatus = "Paid",
                CreatedAtUtc = DateTime.UtcNow.AddDays(-1)
            });
            seedDb.RefreshTokens.Add(new RefreshToken
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Token = "rt_gdpr_test_token_0123456789abcdef",
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddDays(7)
            });
            seedDb.ChatConversations.Add(new ChatConversation
            {
                Id = Guid.NewGuid(),
                TenantId = seededTenantId,
                UserId = userId.ToString("D"),
                UserEmail = email,
                UserRole = RoleNames.Owner,
                Source = "chat",
                StartedAtUtc = DateTime.UtcNow
            });
            seedDb.UserFeedbacks.Add(new UserFeedback
            {
                Id = Guid.NewGuid(),
                TenantId = seededTenantId,
                UserId = userId.ToString("D"),
                UserEmail = email,
                UserRole = RoleNames.Owner,
                Type = FeedbackType.Suggestion,
                Message = "Propozycja usprawnienia z konta objętego RODO",
                CreatedAtUtc = DateTime.UtcNow
            });
            await seedDb.SaveChangesAsync();
        }

        // Logowanie SSR
        var loginGet = await client.GetAsync("/Account/Login");
        var loginFields = ExtractFormHiddenFields(await loginGet.Content.ReadAsStringAsync(), "login");
        loginFields["Input.Email"] = email;
        loginFields["Input.Password"] = password;
        (await client.PostAsync("/Account/Login", new FormUrlEncodedContent(loginFields))).StatusCode.Should().Be(HttpStatusCode.Redirect);

        // 1. /Account/Manage/ExternalLogins renderuje polski interfejs MudBlazor z nagłówkiem h2 (zero surowego angielskiego Bootstrapa)
        var extLoginsResp = await client.GetAsync("/Account/Manage/ExternalLogins");
        extLoginsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var extLoginsHtml = await extLoginsResp.Content.ReadAsStringAsync();
        extLoginsHtml.Should().Contain("Zewnętrzne metody logowania");
        extLoginsHtml.Should().NotContain("Manage your external logins");
        extLoginsHtml.Should().NotContain("Registered Logins");

        // 2. POST /Account/Manage/DownloadPersonalData zwraca dane konta i Customer bez wycieku sekretu TOTP Authenticator Key
        var personalGet = await client.GetAsync("/Account/Manage/PersonalData");
        personalGet.StatusCode.Should().Be(HttpStatusCode.OK);
        var personalHtml = await personalGet.Content.ReadAsStringAsync();
        var antiForgeryMatch = Regex.Match(
            personalHtml,
            @"action=""/Account/Manage/DownloadPersonalData"".*?name=""__RequestVerificationToken""\s+type=""hidden""\s+value=""(?<tok>[^""]+)""|action=""/Account/Manage/DownloadPersonalData"".*?value=""(?<tok2>[^""]+)""\s+name=""__RequestVerificationToken""",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        string downloadToken;
        if (antiForgeryMatch.Success)
        {
            downloadToken = HttpUtility.HtmlDecode(
                !string.IsNullOrEmpty(antiForgeryMatch.Groups["tok"].Value)
                    ? antiForgeryMatch.Groups["tok"].Value
                    : antiForgeryMatch.Groups["tok2"].Value);
        }
        else
        {
            var anyTok = Regex.Match(personalHtml, @"name=""__RequestVerificationToken""[^>]*value=""(?<v>[^""]+)""", RegexOptions.IgnoreCase);
            downloadToken = HttpUtility.HtmlDecode(anyTok.Groups["v"].Value);
        }

        var downloadResp = await client.PostAsync(
            "/Account/Manage/DownloadPersonalData",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = downloadToken }));
        downloadResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var exportedJson = await downloadResp.Content.ReadAsStringAsync();
        exportedJson.Should().NotContain("Authenticator Key");
        exportedJson.Should().Contain("\"TwoFactorEnabled\"");
        exportedJson.Should().Contain("Tomasz Rodo");
        exportedJson.Should().Contain("5261040828");

        // 3a. Przy aktywnym wypożyczeniu DeletePersonalData blokuje zamknięcie konta, zachowując użytkownika i dane
        var blockedDeleteGet = await client.GetAsync("/Account/Manage/DeletePersonalData");
        blockedDeleteGet.StatusCode.Should().Be(HttpStatusCode.OK);
        var blockedFields = ExtractFormHiddenFields(await blockedDeleteGet.Content.ReadAsStringAsync(), "delete-user");
        blockedFields["Input.Password"] = password;
        var blockedPost = await client.PostAsync("/Account/Manage/DeletePersonalData", new FormUrlEncodedContent(blockedFields));
        blockedPost.StatusCode.Should().Be(HttpStatusCode.OK);
        var blockedHtml = HttpUtility.HtmlDecode(await blockedPost.Content.ReadAsStringAsync());
        blockedHtml.Should().Contain("nie można usunąć konta podczas trwającego lub oczekującego wypożyczenia");

        await using (var closeRentalDb = pg.CreateDbContext())
        {
            closeRentalDb.EnableSystemCrossTenantAccess();
            (await closeRentalDb.Users.AnyAsync(u => u.Id == userId)).Should().BeTrue();
            await closeRentalDb.Rentals
                .IgnoreQueryFilters()
                .Where(r => r.Id == rentalId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, RentalStatus.Completed)
                    .SetProperty(r => r.ReturnedAtUtc, DateTime.UtcNow));
        }

        // 3b. Po zakończeniu wypożyczenia POST /Account/Manage/DeletePersonalData transakcyjnie anonimizuje Customer,
        // dezaktywuje jednoosobowego tenanta, usuwa TenantUsers + RefreshTokens, anonimizuje ChatConversations + UserFeedbacks i usuwa konto
        var deleteGet = await client.GetAsync("/Account/Manage/DeletePersonalData");
        deleteGet.StatusCode.Should().Be(HttpStatusCode.OK);
        var deleteFields = ExtractFormHiddenFields(await deleteGet.Content.ReadAsStringAsync(), "delete-user");
        deleteFields["Input.Password"] = password;

        var deletePost = await client.PostAsync("/Account/Manage/DeletePersonalData", new FormUrlEncodedContent(deleteFields));
        deletePost.StatusCode.Should().Be(HttpStatusCode.Redirect);

        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.EnableSystemCrossTenantAccess();
            (await verifyDb.Users.AnyAsync(u => u.Id == userId)).Should().BeFalse();
            (await verifyDb.TenantUsers.IgnoreQueryFilters().AnyAsync(tu => tu.UserId == userId)).Should().BeFalse();
            (await verifyDb.RefreshTokens.AnyAsync(rt => rt.UserId == userId)).Should().BeFalse();

            var productAfter = await verifyDb.Products.IgnoreQueryFilters().SingleAsync(p => p.TenantId == seededTenantId);
            productAfter.IsActive.Should().BeFalse();

            var scrubbedCustomer = await verifyDb.Customers.IgnoreQueryFilters().SingleAsync(c => c.Id == customerId);
            scrubbedCustomer.FullName.Should().Be("Konto usunięte (RODO)");
            scrubbedCustomer.Email.Should().BeNull();
            scrubbedCustomer.PhoneNumber.Should().BeNull();
            scrubbedCustomer.DocumentNumber.Should().BeNull();
            scrubbedCustomer.Address.Should().BeNull();
            scrubbedCustomer.CompanyName.Should().BeNull();
            scrubbedCustomer.Nip.Should().BeNull();
            scrubbedCustomer.ReviewEmailsOptOut.Should().BeTrue();

            // Historyczny wynajem pozostaje nienaruszony (brak błędu FK)
            (await verifyDb.Rentals.IgnoreQueryFilters().AnyAsync(r => r.Id == rentalId)).Should().BeTrue();

            var anonChat = await verifyDb.ChatConversations.IgnoreQueryFilters().SingleAsync();
            anonChat.UserId.Should().BeNull();
            anonChat.UserEmail.Should().BeNull();

            var anonFeedback = await verifyDb.UserFeedbacks.IgnoreQueryFilters().SingleAsync();
            anonFeedback.UserId.Should().BeNull();
            anonFeedback.UserEmail.Should().BeNull();
        }
    }

    private static Dictionary<string, string> ExtractFormHiddenFields(string html, string handlerName)
    {
        var formPattern = new Regex(
            @"<form\b[^>]*>(?<body>.*?)</form>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

        foreach (Match formMatch in formPattern.Matches(html))
        {
            var body = formMatch.Groups["body"].Value;
            if (!body.Contains($"value=\"{handlerName}\"", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            var inputPattern = new Regex(
                @"<input\b(?<attrs>[^>]*?)/?>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

            foreach (Match inp in inputPattern.Matches(body))
            {
                var attrs = inp.Groups["attrs"].Value;
                var type = ExtractAttr(attrs, "type");
                if (!string.Equals(type, "hidden", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var name = ExtractAttr(attrs, "name");
                var val = ExtractAttr(attrs, "value") ?? string.Empty;
                if (!string.IsNullOrEmpty(name))
                {
                    fields[name] = HttpUtility.HtmlDecode(val);
                }
            }

            return fields;
        }

        throw new InvalidOperationException($"Nie znaleziono formularza SSR z _handler='{handlerName}'.");
    }

    private static string? ExtractAttr(string attrs, string attrName)
    {
        var m = Regex.Match(
            attrs,
            $@"\b{Regex.Escape(attrName)}\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return m.Success ? m.Groups["v"].Value : null;
    }

    private static async Task<Guid> SeedConfirmedOwnerAsync(IServiceProvider rootServices, string email, string password)
    {
        var tenantId = Guid.NewGuid();
        using var scope = rootServices.CreateScope();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        await Program.EnsureIdentityRolesAsync(roleManager);

        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<SportRental.Infrastructure.Data.ApplicationDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.EnableSystemCrossTenantAccess();
            db.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = "Wypożyczalnia SSR Etap 31",
                IsDemo = false
            });
            await db.SaveChangesAsync();
        }

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            TenantId = tenantId,
            AcceptedTermsVersion = LegalDocumentVersions.Terms,
            AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy,
            LegalAcceptedAtUtc = DateTime.UtcNow
        };
        var res = await userManager.CreateAsync(user, password);
        res.Succeeded.Should().BeTrue();
        await userManager.AddToRoleAsync(user, RoleNames.Owner);
        await userManager.AddClaimAsync(user, new Claim("tenant-id", tenantId.ToString("D")));
        return user.Id;
    }

    private static string MintOwnerToken(Guid userId, Guid tenantId)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString("D")),
            new Claim(ClaimTypes.Email, "owner@etap31.test"),
            new Claim(ClaimTypes.Name, "owner@etap31.test"),
            new Claim(ClaimTypes.Role, RoleNames.Owner),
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

    private sealed class Etap31WebAppFactory(string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["Kombajn:RunId"] = "etap31-deep-qa-run",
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
