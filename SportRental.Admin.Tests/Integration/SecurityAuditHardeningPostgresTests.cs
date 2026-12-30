using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SportRental.Admin.Api;
using SportRental.Admin.Services.Auth;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

/// <summary>
/// Testy regresyjne dla audytu bezpieczeństwa (2026-12-26) wykonywane na prawdziwym PostgreSQL 17
/// i pełnym potoku HTTP ASP.NET Core:
/// - <c>EmployeesController</c>: blokada przejęcia istniejącego konta klienta marketplace (<c>TenantId = null</c>),
///   blokada nadpisania e-maila konta Identity przez <c>PUT /api/employees/{id}</c> oraz blokada mutacji dla tenanta demo
/// - <c>DeletePersonalData.razor</c>: zawężenie anonimizacji <c>Employees</c> wyłącznie do <c>UserId == userGuid</c>
/// - <c>ChatEndpoints</c> / <c>RealtimeEndpoints</c>: fail-closed demo-gate dla nieistniejącego/usuniętego tenanta
///   oraz brak <c>tenant-id</c> w tokenie <c>GuestCustomer</c> i wymaganie ról personelu na PDF umów i faktur
/// - legacy <c>/api/sms/incoming</c>: wymuszenie sekretu webhooka oraz fail-closed pominięcie tenanta demo.
/// </summary>
[Collection("postgres")]
public sealed class SecurityAuditHardeningPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task EmployeesController_BlocksMarketplaceClientTakeover_EmailReassignment_AndDemoTenantMutations()
    {
        await pg.ResetDataAsync();
        var tenantB = Guid.NewGuid();
        var demoTenantId = Guid.NewGuid();

        await using var appFactory = new SecurityAuditWebAppFactory(pg.ConnectionString);
        ApplicationUser marketplaceClient;
        ApplicationUser ownerB;
        ApplicationUser demoOwner;

        using (var scope = appFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.EnableSystemCrossTenantAccess();
            db.Tenants.AddRange(
                new Tenant { Id = tenantB, Name = "Regular Shop B", IsDemo = false },
                new Tenant { Id = demoTenantId, Name = "Demo Shop", IsDemo = true });
            await db.SaveChangesAsync();

            var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            await Program.EnsureIdentityRolesAsync(roleManager);

            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

            marketplaceClient = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "victim.client@market.example.test",
                Email = "victim.client@market.example.test",
                EmailConfirmed = true,
                TenantId = null
            };
            (await userManager.CreateAsync(marketplaceClient, "StrongPass!2026#Vc")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(marketplaceClient, RoleNames.Client);

            ownerB = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "owner.b@shop.example.test",
                Email = "owner.b@shop.example.test",
                EmailConfirmed = true,
                TenantId = tenantB
            };
            (await userManager.CreateAsync(ownerB, "StrongPass!2026#Ob")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(ownerB, RoleNames.Owner);

            demoOwner = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "owner.demo@shop.example.test",
                Email = "owner.demo@shop.example.test",
                EmailConfirmed = true,
                TenantId = demoTenantId
            };
            (await userManager.CreateAsync(demoOwner, "StrongPass!2026#Do")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(demoOwner, RoleNames.Owner);
        }

        string ownerBToken;
        string demoOwnerToken;
        using (var jwtScope = appFactory.Services.CreateScope())
        {
            var jwt = jwtScope.ServiceProvider.GetRequiredService<JwtTokenService>();
            ownerBToken = jwt.CreateUserToken(ownerB, tenantB, [RoleNames.Owner]).AccessToken;
            demoOwnerToken = jwt.CreateUserToken(demoOwner, demoTenantId, [RoleNames.Owner]).AccessToken;
        }

        using var http = appFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        // 1. Próba przejęcia istniejącego konta klienta marketplace (TenantId == null) -> 409 Conflict
        using (var takeoverReq = new HttpRequestMessage(HttpMethod.Post, "/api/employees")
        {
            Content = JsonContent.Create(new CreateEmployeeRequest
            {
                FullName = "Próba Przejęcia Klienta",
                Email = marketplaceClient.Email!,
                City = "Warszawa",
                Telephone = "+48500100200",
                Position = "Pracownik",
                Role = EmployeeRole.Pracownik
            })
        })
        {
            takeoverReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerBToken);
            var takeoverResp = await http.SendAsync(takeoverReq);
            takeoverResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        }

        using (var verifyScope = appFactory.Services.CreateScope())
        {
            var userManager = verifyScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var reloadedClient = await userManager.FindByIdAsync(marketplaceClient.Id.ToString());
            reloadedClient.Should().NotBeNull();
            reloadedClient!.TenantId.Should().BeNull("konto klienta marketplace nie może zostać przypięte do obcej wypożyczalni");
            (await userManager.IsInRoleAsync(reloadedClient, RoleNames.Employee)).Should().BeFalse();
        }

        // 2. Nowy pracownik jest tworzony poprawnie, ale PUT NIE może podmienić adresu e-mail konta Identity
        Guid createdEmployeeId;
        const string initialEmail = "staff.fresh@shop-b.example.test";
        using (var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/employees")
        {
            Content = JsonContent.Create(new CreateEmployeeRequest
            {
                FullName = "Marek Nowy",
                Email = initialEmail,
                City = "Poznań",
                Telephone = "+48500300400",
                Position = "Obsługa",
                Role = EmployeeRole.Pracownik
            })
        })
        {
            createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerBToken);
            var createResp = await http.SendAsync(createReq);
            createResp.StatusCode.Should().Be(HttpStatusCode.Created);
            var createdJson = await createResp.Content.ReadFromJsonAsync<JsonElement>();
            createdEmployeeId = createdJson.GetProperty("id").GetGuid();
        }

        using (var emailChangePut = new HttpRequestMessage(HttpMethod.Put, $"/api/employees/{createdEmployeeId}")
        {
            Content = JsonContent.Create(new UpdateEmployeeRequest
            {
                FullName = "Marek Nowy",
                Email = "hijacked.mailbox@attacker.example.test",
                City = "Poznań",
                Telephone = "+48500300400",
                Position = "Obsługa",
                Role = EmployeeRole.Pracownik
            })
        })
        {
            emailChangePut.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerBToken);
            var emailChangeResp = await http.SendAsync(emailChangePut);
            emailChangeResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        }

        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.EnableSystemCrossTenantAccess();
            var emp = await verifyDb.Employees.IgnoreQueryFilters().SingleAsync(e => e.Id == createdEmployeeId);
            emp.Email.Should().Be(initialEmail);
            var identityUser = await verifyDb.Users.SingleAsync(u => u.Id == emp.UserId!.Value);
            identityUser.Email.Should().Be(initialEmail);
            identityUser.UserName.Should().Be(initialEmail);
        }

        // 3. Właściciel piaskownicy demo nie może tworzyć kont Identity przez /api/employees (403 Forbidden)
        using (var demoReq = new HttpRequestMessage(HttpMethod.Post, "/api/employees")
        {
            Content = JsonContent.Create(new CreateEmployeeRequest
            {
                FullName = "Pre-Hijack Demo",
                Email = "future.user@example.test",
                City = "Gdańsk",
                Telephone = "+48500900100",
                Position = "Pracownik",
                Role = EmployeeRole.Pracownik
            })
        })
        {
            demoReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", demoOwnerToken);
            var demoResp = await http.SendAsync(demoReq);
            demoResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.EnableSystemCrossTenantAccess();
            (await verifyDb.Users.AnyAsync(u => u.Email == "future.user@example.test")).Should().BeFalse();
        }
    }

    [Fact]
    public async Task DeletePersonalData_ScopesEmployeeAnonymizationToOwnUserId_PreservingOtherTenantsEmployees()
    {
        await pg.ResetDataAsync();
        const string sharedEmail = "shared.staff@example.test";
        const string password = "StrongPassword!2026#Rodo";
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var tenantAEmployeeId = Guid.NewGuid();
        var tenantBEmployeeId = Guid.NewGuid();

        await using var appFactory = new SecurityAuditWebAppFactory(pg.ConnectionString);

        using (var scope = appFactory.Services.CreateScope())
        {
            var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            await Program.EnsureIdentityRolesAsync(roleManager);

            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.EnableSystemCrossTenantAccess();
            db.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Victim Shop A", IsDemo = false },
                new Tenant { Id = tenantB, Name = "Deleting Owner Shop B", IsDemo = false });
            await db.SaveChangesAsync();

            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var ownerB = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = sharedEmail,
                Email = sharedEmail,
                EmailConfirmed = true,
                TenantId = tenantB
            };
            (await userManager.CreateAsync(ownerB, password)).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(ownerB, RoleNames.Owner);
            await userManager.AddToRoleAsync(ownerB, RoleNames.Client);

            db.TenantUsers.Add(new TenantUser
            {
                Id = Guid.NewGuid(),
                TenantId = tenantB,
                UserId = ownerB.Id,
                DisplayName = "Owner B",
                Role = RoleNames.Owner
            });

            // Niepowiązany rekord pracownika z tenanta A o tym samym adresie e-mail (UserId == null)
            db.Employees.Add(new Employee
            {
                Id = tenantAEmployeeId,
                TenantId = tenantA,
                UserId = null,
                FullName = "Prawdziwy Pracownik A",
                Email = sharedEmail,
                City = "Kraków",
                Telephone = "+48600111222",
                Position = "Kierownik",
                Role = EmployeeRole.Kierownik,
                CreatedAtUtc = DateTime.UtcNow
            });

            // Własny rekord pracownika usuwanego użytkownika w tenancie B (UserId == ownerB.Id)
            db.Employees.Add(new Employee
            {
                Id = tenantBEmployeeId,
                TenantId = tenantB,
                UserId = ownerB.Id,
                FullName = "Własny Profil B",
                Email = sharedEmail,
                City = "Warszawa",
                Telephone = "+48600333444",
                Position = "Właściciel",
                Role = EmployeeRole.Manager,
                CreatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var handler = new CookieJarHandler(appFactory.Server.CreateHandler());
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://localhost") };

        // Logowanie jako ownerB
        var loginGet = await client.GetAsync("/Account/Login");
        loginGet.StatusCode.Should().Be(HttpStatusCode.OK);
        var loginFields = ExtractFormHiddenFields(await loginGet.Content.ReadAsStringAsync(), "login");
        loginFields["Input.Email"] = sharedEmail;
        loginFields["Input.Password"] = password;
        var loginPost = await client.PostAsync("/Account/Login", new FormUrlEncodedContent(loginFields));
        loginPost.StatusCode.Should().Be(HttpStatusCode.Redirect);

        // Usunięcie własnych danych RODO
        var deleteGet = await client.GetAsync("/Account/Manage/DeletePersonalData");
        deleteGet.StatusCode.Should().Be(HttpStatusCode.OK);
        var deleteFields = ExtractFormHiddenFields(await deleteGet.Content.ReadAsStringAsync(), "delete-user");
        deleteFields["Input.Password"] = password;
        var deletePost = await client.PostAsync("/Account/Manage/DeletePersonalData", new FormUrlEncodedContent(deleteFields));
        deletePost.StatusCode.Should().Be(HttpStatusCode.Redirect);

        await using var verifyDb = pg.CreateDbContext();
        verifyDb.EnableSystemCrossTenantAccess();

        var ownEmployee = await verifyDb.Employees.IgnoreQueryFilters().SingleAsync(e => e.Id == tenantBEmployeeId);
        ownEmployee.IsDeleted.Should().BeTrue();
        ownEmployee.FullName.Should().Be("Konto usunięte (RODO)");
        ownEmployee.UserId.Should().BeNull();

        var victimEmployee = await verifyDb.Employees.IgnoreQueryFilters().SingleAsync(e => e.Id == tenantAEmployeeId);
        victimEmployee.IsDeleted.Should().BeFalse("usuwanie konta z tenanta B nie może niszczyć pracownika tenanta A po samym adresie e-mail");
        victimEmployee.FullName.Should().Be("Prawdziwy Pracownik A");
        victimEmployee.Email.Should().Be(sharedEmail);
        victimEmployee.Telephone.Should().Be("+48600111222");
    }

    [Fact]
    public async Task ChatAndRealtimeDemoGate_FailsClosedWhenTenantIsMissing_AndGuestTokensOmitTenantIdForStaffPdfEndpoints()
    {
        await pg.ResetDataAsync();
        var tenantA = Guid.NewGuid();
        var missingTenantId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var rentalId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var rawGuestToken = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var tokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawGuestToken))).ToLowerInvariant();

        await using var appFactory = new SecurityAuditWebAppFactory(
            pg.ConnectionString,
            new Dictionary<string, string?>
            {
                ["OpenAI:Endpoint"] = "https://placeholder-offline.openai.azure.com",
                ["OpenAI:ApiKey"] = "test-placeholder-api-key-123456",
                ["OpenAI:RealtimeDeployment"] = "gpt-realtime-test"
            });

        string orphanOwnerJwt;
        using (var scope = appFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.EnableSystemCrossTenantAccess();
            db.Tenants.Add(new Tenant { Id = tenantA, Name = "Shop A", IsDemo = false });
            db.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = tenantA, // historyczny klient z niepustym TenantId
                FullName = "Gość Historyczny",
                Email = "legacy.guest@example.test",
                CreatedAtUtc = DateTime.UtcNow
            });
            var checkoutSessionId = Guid.NewGuid();
            db.CheckoutSessions.Add(new CheckoutSession
            {
                Id = checkoutSessionId,
                IdempotencyKey = "idem-sec-audit-guest",
                PayloadJson = "{}",
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });
            db.MarketplaceOrders.Add(new MarketplaceOrder
            {
                Id = orderId,
                OrderNumber = "RS-20261226-ABCD1234",
                CustomerId = customerId,
                CustomerEmailSnapshot = "legacy.guest@example.test",
                CheckoutSessionId = checkoutSessionId,
                IdempotencyKey = "idem-sec-audit-guest",
                TotalAmount = 100m,
                DepositAmount = 50m,
                Currency = "PLN",
                Status = "Confirmed",
                PaymentStatus = "DepositPaid",
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            });
            db.GuestOrderAccessTokens.Add(new GuestOrderAccessToken
            {
                Id = Guid.NewGuid(),
                CustomerId = customerId,
                MarketplaceOrderId = orderId,
                TokenHash = tokenHash,
                CreatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(15)
            });
            db.Rentals.Add(new Rental
            {
                Id = rentalId,
                TenantId = tenantA,
                CustomerId = customerId,
                MarketplaceOrderId = orderId,
                StartDateUtc = DateTime.UtcNow.AddDays(1),
                EndDateUtc = DateTime.UtcNow.AddDays(2),
                TotalAmount = 100m,
                DepositAmount = 50m,
                Status = RentalStatus.Confirmed,
                ContractUrl = "contracts/sample-test.pdf",
                CreatedAtUtc = DateTime.UtcNow
            });
            db.Invoices.Add(new Invoice
            {
                Id = invoiceId,
                TenantId = tenantA,
                RentalId = rentalId,
                CustomerId = customerId,
                Number = "FV/2026/12/0001",
                IssuedAtUtc = DateTime.UtcNow,
                DueAtUtc = DateTime.UtcNow.AddDays(14),
                NetAmount = 81.30m,
                VatAmount = 18.70m,
                GrossAmount = 100.00m,
                VatRate = "23%",
                Status = InvoiceStatus.Issued
            });
            await db.SaveChangesAsync();

            var jwt = scope.ServiceProvider.GetRequiredService<JwtTokenService>();
            var orphanUser = new ApplicationUser { Id = Guid.NewGuid(), Email = "deleted.demo@example.test" };
            orphanOwnerJwt = jwt.CreateUserToken(orphanUser, missingTenantId, [RoleNames.Owner]).AccessToken;
        }

        using var http = appFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        // 1. Usunięty/nieistniejący tenant -> fail-closed jako demo dla /api/chat/send i /api/realtime/session
        using (var chatReq = new HttpRequestMessage(HttpMethod.Post, "/api/chat/send")
        {
            Content = JsonContent.Create(new { message = "Cześć" })
        })
        {
            chatReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", orphanOwnerJwt);
            var chatResp = await http.SendAsync(chatReq);
            chatResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var chatJson = await chatResp.Content.ReadFromJsonAsync<JsonElement>();
            chatJson.GetProperty("error").GetString().Should().Be("demo_sandbox_disabled");
        }

        using (var rtReq = new HttpRequestMessage(HttpMethod.Post, "/api/realtime/session")
        {
            Content = JsonContent.Create(new { currentPage = "/dashboard" })
        })
        {
            rtReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", orphanOwnerJwt);
            var rtResp = await http.SendAsync(rtReq);
            rtResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        // 2. Redeem tokenu gościa dla historycznego klienta z TenantId = tenantA musi wydać tenant-id = Guid.Empty
        // i NIE może mieć dostępu do endpointów personelu (/api/contracts/{id}, /api/invoices/{id}/pdf)
        var redeemResp = await http.PostAsJsonAsync("/api/auth/guest-order-access/redeem", new { token = rawGuestToken });
        redeemResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var setCookies = redeemResp.Headers.GetValues("Set-Cookie").ToList();
        var accessCookie = setCookies.First(c => c.StartsWith($"{Endpoints.AccessTokenCookieName}=", StringComparison.Ordinal));
        var rawJwt = accessCookie[(Endpoints.AccessTokenCookieName.Length + 1)..].Split(';')[0];
        var parsedJwt = new JwtSecurityTokenHandler().ReadJwtToken(rawJwt);
        parsedJwt.Claims.First(c => c.Type == "tenant-id").Value.Should().Be(Guid.Empty.ToString());

        using (var contractReq = new HttpRequestMessage(HttpMethod.Get, $"/api/contracts/{rentalId}"))
        {
            contractReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawJwt);
            (await http.SendAsync(contractReq)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        using (var invoiceReq = new HttpRequestMessage(HttpMethod.Get, $"/api/invoices/{invoiceId}/pdf"))
        {
            invoiceReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", rawJwt);
            (await http.SendAsync(invoiceReq)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task LegacySmsIncomingWebhook_RequiresSecret_AndSkipsDemoTenantsFailClosed()
    {
        await pg.ResetDataAsync();
        const string secret = "test-sms-webhook-secret-998877";
        var demoTenantId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var rentalId = Guid.NewGuid();
        var confirmationId = Guid.NewGuid();

        await using var appFactory = new SecurityAuditWebAppFactory(
            pg.ConnectionString,
            new Dictionary<string, string?>
            {
                ["Sms:LegacyReplyConfirmationEnabled"] = "true",
                ["Sms:IncomingWebhookSecret"] = secret
            });

        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            seed.Tenants.Add(new Tenant { Id = demoTenantId, Name = "Demo SMS Shop", IsDemo = true });
            seed.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = demoTenantId,
                FullName = "Demo Klient",
                PhoneNumber = "+48501234567",
                CreatedAtUtc = DateTime.UtcNow
            });
            seed.Rentals.Add(new Rental
            {
                Id = rentalId,
                TenantId = demoTenantId,
                CustomerId = customerId,
                StartDateUtc = DateTime.UtcNow.AddDays(1),
                EndDateUtc = DateTime.UtcNow.AddDays(2),
                TotalAmount = 80m,
                PaidAmount = 80m,
                Status = RentalStatus.Pending,
                PaymentStatus = "Paid",
                IsSmsConfirmed = false,
                CreatedAtUtc = DateTime.UtcNow
            });
            seed.SmsConfirmations.Add(new SmsConfirmation
            {
                Id = confirmationId,
                TenantId = demoTenantId,
                RentalId = rentalId,
                PhoneNumber = "+48501234567",
                Code = "hashed-placeholder",
                IsConfirmed = false,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(24)
            });
            await seed.SaveChangesAsync();
        }

        using var http = appFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        // Brak sekretu lub zły sekret -> 403 Forbidden
        (await http.GetAsync("/api/sms/incoming?numer=48501234567&wiadomosc=TAK"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using (var badSecretReq = new HttpRequestMessage(HttpMethod.Get, "/api/sms/incoming?numer=48501234567&wiadomosc=TAK"))
        {
            badSecretReq.Headers.Add("X-Sms-Webhook-Secret", "wrong-secret");
            (await http.SendAsync(badSecretReq)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        // Poprawny sekret, ale tenant jest demo -> fail-closed: nie potwierdza wynajmu ani nie wysyła SMS
        using (var validSecretReq = new HttpRequestMessage(HttpMethod.Get, "/api/sms/incoming?numer=48501234567&wiadomosc=TAK"))
        {
            validSecretReq.Headers.Add("X-Sms-Webhook-Secret", secret);
            var okResp = await http.SendAsync(validSecretReq);
            okResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using var verifyDb = pg.CreateDbContext();
        verifyDb.EnableSystemCrossTenantAccess();
        var rentalAfter = await verifyDb.Rentals.IgnoreQueryFilters().SingleAsync(r => r.Id == rentalId);
        rentalAfter.IsSmsConfirmed.Should().BeFalse();
        var confirmationAfter = await verifyDb.SmsConfirmations.IgnoreQueryFilters().SingleAsync(c => c.Id == confirmationId);
        confirmationAfter.IsConfirmed.Should().BeFalse();
    }

    [Fact]
    public async Task EmployeeOffboarding_RevokesRoleTenantRefreshTokensAndActiveJwts_AndPasswordResetInvalidatesJwt()
    {
        await pg.ResetDataAsync();
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();
        var employeeId = Guid.NewGuid();
        var ownerEmployeeCardId = Guid.NewGuid();
        var crossTenantCardId = Guid.NewGuid();

        await using var appFactory = new SecurityAuditWebAppFactory(pg.ConnectionString);
        ApplicationUser ownerUser;
        ApplicationUser employeeUser;
        ApplicationUser otherTenantUser;
        ApplicationUser customerUser;

        using (var scope = appFactory.Services.CreateScope())
        {
            var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            await Program.EnsureIdentityRolesAsync(roleManager);

            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.EnableSystemCrossTenantAccess();
            db.Tenants.AddRange(
                new Tenant { Id = tenantId, Name = "Offboarding Test Shop A", IsDemo = false },
                new Tenant { Id = otherTenantId, Name = "Offboarding Test Shop B", IsDemo = false });
            await db.SaveChangesAsync();

            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            ownerUser = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "owner.shop.a@shop.example.test",
                Email = "owner.shop.a@shop.example.test",
                EmailConfirmed = true,
                TenantId = tenantId
            };
            (await userManager.CreateAsync(ownerUser, "StrongPass!2026#Own")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(ownerUser, RoleNames.Owner);
            await userManager.AddClaimAsync(ownerUser, new System.Security.Claims.Claim("tenant-id", tenantId.ToString()));

            employeeUser = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "fired.staff@shop.example.test",
                Email = "fired.staff@shop.example.test",
                EmailConfirmed = true,
                TenantId = tenantId
            };
            (await userManager.CreateAsync(employeeUser, "StrongPass!2026#Emp")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(employeeUser, RoleNames.Employee);
            await userManager.AddToRoleAsync(employeeUser, RoleNames.Client);
            await userManager.AddClaimAsync(employeeUser, new System.Security.Claims.Claim("tenant-id", tenantId.ToString()));

            otherTenantUser = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "moved.staff@shopb.example.test",
                Email = "moved.staff@shopb.example.test",
                EmailConfirmed = true,
                TenantId = otherTenantId
            };
            (await userManager.CreateAsync(otherTenantUser, "StrongPass!2026#EmpB")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(otherTenantUser, RoleNames.Employee);
            await userManager.AddClaimAsync(otherTenantUser, new System.Security.Claims.Claim("tenant-id", otherTenantId.ToString()));

            db.Employees.AddRange(
                new Employee
                {
                    Id = employeeId,
                    TenantId = tenantId,
                    UserId = employeeUser.Id,
                    FullName = "Piotr Zwolniony",
                    Email = employeeUser.Email!,
                    City = "Gdańsk",
                    Telephone = "+48501000111",
                    Position = "Pracownik",
                    Role = EmployeeRole.Pracownik,
                    CreatedAtUtc = DateTime.UtcNow
                },
                new Employee
                {
                    Id = ownerEmployeeCardId,
                    TenantId = tenantId,
                    UserId = ownerUser.Id,
                    FullName = "Jan Właściciel",
                    Email = ownerUser.Email!,
                    City = "Gdańsk",
                    Telephone = "+48501000222",
                    Position = "Właściciel",
                    Role = EmployeeRole.Kierownik,
                    CreatedAtUtc = DateTime.UtcNow
                },
                new Employee
                {
                    Id = crossTenantCardId,
                    TenantId = tenantId,
                    UserId = otherTenantUser.Id,
                    FullName = "Katarzyna Przeniesiona",
                    Email = otherTenantUser.Email!,
                    City = "Gdynia",
                    Telephone = "+48501000333",
                    Position = "Pracownik",
                    Role = EmployeeRole.Pracownik,
                    CreatedAtUtc = DateTime.UtcNow
                });
            db.TenantUsers.AddRange(
                new TenantUser
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    UserId = ownerUser.Id,
                    DisplayName = "Jan Właściciel",
                    Role = RoleNames.Owner
                },
                new TenantUser
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    UserId = employeeUser.Id,
                    DisplayName = "Piotr Zwolniony",
                    Role = RoleNames.Employee
                },
                new TenantUser
                {
                    Id = Guid.NewGuid(),
                    TenantId = otherTenantId,
                    UserId = otherTenantUser.Id,
                    DisplayName = "Katarzyna Przeniesiona",
                    Role = RoleNames.Employee
                });
            db.EmployeeInvitations.Add(new EmployeeInvitation
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Email = employeeUser.Email!,
                FullName = "Piotr Zwolniony",
                Token = "pending-inv-token-offboard-001",
                ExpiresAtUtc = DateTime.UtcNow.AddDays(3),
                IsUsed = false,
                CreatedAtUtc = DateTime.UtcNow
            });
            db.RefreshTokens.AddRange(
                new RefreshToken
                {
                    Id = Guid.NewGuid(),
                    UserId = employeeUser.Id,
                    Token = "revocation-test-token-hash-001",
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddDays(7)
                },
                new RefreshToken
                {
                    Id = Guid.NewGuid(),
                    UserId = ownerUser.Id,
                    Token = "owner-refresh-token-hash-002",
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddDays(7)
                },
                new RefreshToken
                {
                    Id = Guid.NewGuid(),
                    UserId = otherTenantUser.Id,
                    Token = "other-tenant-refresh-token-hash-003",
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddDays(7)
                });

            customerUser = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "reset.customer@example.test",
                Email = "reset.customer@example.test",
                EmailConfirmed = true,
                TenantId = null
            };
            (await userManager.CreateAsync(customerUser, "StrongPass!2026#Cust1")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(customerUser, RoleNames.Client);

            await db.SaveChangesAsync();
        }

        string ownerJwt;
        string employeeJwt;
        string otherTenantJwt;
        string customerJwt;
        using (var jwtScope = appFactory.Services.CreateScope())
        {
            var jwt = jwtScope.ServiceProvider.GetRequiredService<JwtTokenService>();
            ownerJwt = jwt.CreateUserToken(ownerUser, tenantId, [RoleNames.Owner]).AccessToken;
            employeeJwt = jwt.CreateUserToken(employeeUser, tenantId, [RoleNames.Employee, RoleNames.Client]).AccessToken;
            otherTenantJwt = jwt.CreateUserToken(otherTenantUser, otherTenantId, [RoleNames.Employee]).AccessToken;
            customerJwt = jwt.CreateUserToken(customerUser, Guid.Empty, [RoleNames.Client]).AccessToken;
        }

        using var http = appFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        // 1. Przed usunięciem pracownika jego aktywny JWT działa
        using (var beforeReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me"))
        {
            beforeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", employeeJwt);
            (await http.SendAsync(beforeReq)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 2. Offboarding przez rzeczywisty endpoint HTTP DELETE /api/employees/{id} (autoryzacja Ownera)
        using (var delReq = new HttpRequestMessage(HttpMethod.Delete, $"/api/employees/{employeeId}"))
        {
            delReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerJwt);
            (await http.SendAsync(delReq)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 3. Wcześniej wydany JWT pracownika zostaje natychmiast odrzucony (401 Unauthorized)
        using (var afterReq = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me"))
        {
            afterReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", employeeJwt);
            (await http.SendAsync(afterReq)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using (var verifyScope = appFactory.Services.CreateScope())
        {
            var userManager = verifyScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var reloaded = await userManager.FindByIdAsync(employeeUser.Id.ToString());
            reloaded.Should().NotBeNull();
            reloaded!.TenantId.Should().BeNull();
            (await userManager.IsInRoleAsync(reloaded, RoleNames.Employee)).Should().BeFalse();
            (await userManager.GetClaimsAsync(reloaded)).Should().NotContain(c => c.Type == "tenant-id");
        }

        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.EnableSystemCrossTenantAccess();
            (await verifyDb.Employees.IgnoreQueryFilters().SingleAsync(e => e.Id == employeeId)).IsDeleted.Should().BeTrue();
            (await verifyDb.TenantUsers.IgnoreQueryFilters().AnyAsync(tu => tu.UserId == employeeUser.Id && tu.TenantId == tenantId)).Should().BeFalse();
            (await verifyDb.RefreshTokens.AnyAsync(rt => rt.UserId == employeeUser.Id)).Should().BeFalse();
            (await verifyDb.EmployeeInvitations.IgnoreQueryFilters().AnyAsync(ei => ei.TenantId == tenantId && ei.Email == employeeUser.Email)).Should().BeFalse();
        }

        // 4. Usunięcie przez tenanta A kartoteki powiązanej z kontem przeniesionym już do tenanta B NIE może unieważnić tokenów tenanta B
        using (var delCrossReq = new HttpRequestMessage(HttpMethod.Delete, $"/api/employees/{crossTenantCardId}"))
        {
            delCrossReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerJwt);
            (await http.SendAsync(delCrossReq)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var otherAfter = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me"))
        {
            otherAfter.Headers.Authorization = new AuthenticationHeaderValue("Bearer", otherTenantJwt);
            (await http.SendAsync(otherAfter)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 5. Usunięcie przez Ownera własnej kartoteki pracownika zachowuje jego rolę Owner, TenantId, RefreshTokens i aktywny JWT
        using (var delOwnerCardReq = new HttpRequestMessage(HttpMethod.Delete, $"/api/employees/{ownerEmployeeCardId}"))
        {
            delOwnerCardReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerJwt);
            (await http.SendAsync(delOwnerCardReq)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var ownerAfter = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me"))
        {
            ownerAfter.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerJwt);
            (await http.SendAsync(ownerAfter)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using (var verifyPreservedDb = pg.CreateDbContext())
        {
            verifyPreservedDb.EnableSystemCrossTenantAccess();
            (await verifyPreservedDb.RefreshTokens.AnyAsync(rt => rt.UserId == otherTenantUser.Id)).Should().BeTrue();
            (await verifyPreservedDb.RefreshTokens.AnyAsync(rt => rt.UserId == ownerUser.Id)).Should().BeTrue();
            (await verifyPreservedDb.TenantUsers.IgnoreQueryFilters().AnyAsync(tu => tu.UserId == ownerUser.Id && tu.TenantId == tenantId && tu.Role == RoleNames.Owner)).Should().BeTrue();
        }

        // 6. Reset hasła również natychmiast unieważnia wcześniej wydany JWT (rotacja SecurityStamp)
        using (var custBefore = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me"))
        {
            custBefore.Headers.Authorization = new AuthenticationHeaderValue("Bearer", customerJwt);
            (await http.SendAsync(custBefore)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var resetScope = appFactory.Services.CreateScope())
        {
            var userManager = resetScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var trackedCustomer = await userManager.FindByIdAsync(customerUser.Id.ToString());
            var resetToken = await userManager.GeneratePasswordResetTokenAsync(trackedCustomer!);
            var resetResult = await userManager.ResetPasswordAsync(trackedCustomer!, resetToken, "StrongPass!2026#Cust2");
            resetResult.Succeeded.Should().BeTrue();
        }

        using (var custAfter = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me"))
        {
            custAfter.Headers.Authorization = new AuthenticationHeaderValue("Bearer", customerJwt);
            (await http.SendAsync(custAfter)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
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

    private sealed class SecurityAuditWebAppFactory(
        string connectionString,
        Dictionary<string, string?>? extraConfig = null)
        : WebApplicationFactory<Program>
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
                    ["Jwt:SigningKey"] = "TestOnlySigningKeyForSecurityAuditPostgresSuite_Min32Bytes!",
                    ["Jwt:Issuer"] = "SportRental.Tests",
                    ["Jwt:Audience"] = "SportRental.Tests"
                };
                if (extraConfig is not null)
                {
                    foreach (var kv in extraConfig)
                        settings[kv.Key] = kv.Value;
                }
                config.AddInMemoryCollection(settings);
            });
        }
    }

    private sealed class CookieJarHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly CookieContainer _cookies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not null)
            {
                var cookieHeader = _cookies.GetCookieHeader(request.RequestUri);
                if (!string.IsNullOrEmpty(cookieHeader))
                {
                    request.Headers.Remove("Cookie");
                    request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                }
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (request.RequestUri is not null && response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                foreach (var sc in setCookies)
                    _cookies.SetCookies(request.RequestUri, sc);
            }

            return response;
        }
    }
}
