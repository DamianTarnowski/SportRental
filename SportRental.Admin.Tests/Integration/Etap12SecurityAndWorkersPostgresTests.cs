using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Auth;
using SportRental.Admin.Services.Chat;
using SportRental.Admin.Services.Demo;
using SportRental.Admin.Services.Holds;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

/// <summary>
/// Testy integracyjne Etapu 12 wykonywane na prawdziwym PostgreSQL 17 i potoku HTTP ASP.NET Core (zero mocków):
/// - <c>EmployeesController</c>: wymuszenie ról <c>Owner,SuperAdmin</c>, blokada przejęcia obcego konta przez <c>FindByEmailAsync</c> (<c>409 Conflict</c>) oraz bezpieczne hasła tymczasowe CSPRNG
/// - <c>FeedbackService</c>: fail-closed dla <c>Owner</c> bez kontekstu tenanta oraz blokada cross-tenant IDOR w <c>ResolveAsync</c>
/// - <c>POST /api/tenants/{id}/logo</c> + <c>ImageVariantService.SaveTenantLogoAsync</c>: odrzucenie sfałszowanych plików SVG/HTML (<c>400 BadRequest</c>) i re-enkodowanie prawidłowych bitmap
/// - <c>DemoTenantCleanupService</c>: pełna kaskada usuwania wygasłego tenanta demo (wszystkie relacje FK <c>Restrict</c>/<c>Cascade</c>) bez błędu <c>23503</c> i z ochroną wspólnych klientów marketplace
/// - <c>ExpiredHoldsCleaner</c>: masowe usuwanie wygasłych blokad przez <c>ExecuteDeleteAsync</c>
/// - <c>IBusinessHoursService</c> wyjątki świąteczne: zapis, walidacja okna najmu w <c>Europe/Warsaw</c> i ekspozycja w <c>GET /api/contact</c>
/// - <c>POST /Account/SuperAdminSwitchTenant</c>: bezpieczne przełączanie aktywnego tenanta z podpisem anty-CSRF i śladem w <c>AuditLogs</c>.
/// </summary>
[Collection("postgres")]
public sealed class Etap12SecurityAndWorkersPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task EmployeesController_EnforcesOwnerOrSuperAdminRole_AndBlocksCrossTenantAccountHijacking_WhileProvisioningValidEmployees()
    {
        await pg.ResetDataAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        await using var appFactory = new Etap12WebAppFactory(pg.ConnectionString);
        ApplicationUser victimOwner;
        ApplicationUser superAdmin;
        ApplicationUser attackerOwner;
        ApplicationUser employeeB;
        ApplicationUser clientUser;

        using (var scope = appFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.EnableSystemCrossTenantAccess();
            db.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Tenant A Victim" },
                new Tenant { Id = tenantB, Name = "Tenant B Attacker" });
            await db.SaveChangesAsync();

            var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            foreach (var role in new[] { RoleNames.SuperAdmin, RoleNames.Owner, RoleNames.Employee, RoleNames.Client })
            {
                if (!await roleManager.RoleExistsAsync(role))
                {
                    await roleManager.CreateAsync(new IdentityRole<Guid> { Name = role, NormalizedName = role.ToUpperInvariant() });
                }
            }

            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

            victimOwner = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "victim-owner@tenant-a.example.test",
                Email = "victim-owner@tenant-a.example.test",
                EmailConfirmed = true,
                TenantId = tenantA
            };
            (await userManager.CreateAsync(victimOwner, "StrongPass!2026#Aa")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(victimOwner, RoleNames.Owner);

            superAdmin = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "root-admin@rentspot.example.test",
                Email = "root-admin@rentspot.example.test",
                EmailConfirmed = true,
                TenantId = null
            };
            (await userManager.CreateAsync(superAdmin, "StrongPass!2026#Sa")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(superAdmin, RoleNames.SuperAdmin);

            attackerOwner = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "owner@tenant-b.example.test",
                Email = "owner@tenant-b.example.test",
                EmailConfirmed = true,
                TenantId = tenantB
            };
            (await userManager.CreateAsync(attackerOwner, "StrongPass!2026#Bb")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(attackerOwner, RoleNames.Owner);

            employeeB = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "staff@tenant-b.example.test",
                Email = "staff@tenant-b.example.test",
                EmailConfirmed = true,
                TenantId = tenantB
            };
            (await userManager.CreateAsync(employeeB, "StrongPass!2026#Em")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(employeeB, RoleNames.Employee);

            clientUser = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "klient@market.example.test",
                Email = "klient@market.example.test",
                EmailConfirmed = true,
                TenantId = null
            };
            (await userManager.CreateAsync(clientUser, "StrongPass!2026#Cl")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(clientUser, RoleNames.Client);
        }

        string employeeToken;
        string clientToken;
        string attackerOwnerToken;
        using (var jwtScope = appFactory.Services.CreateScope())
        {
            var jwt = jwtScope.ServiceProvider.GetRequiredService<JwtTokenService>();
            employeeToken = jwt.CreateUserToken(employeeB, tenantB, [RoleNames.Employee]).AccessToken;
            clientToken = jwt.CreateUserToken(clientUser, tenantB, [RoleNames.Client]).AccessToken;
            attackerOwnerToken = jwt.CreateUserToken(attackerOwner, tenantB, [RoleNames.Owner]).AccessToken;
        }

        using var http = appFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        // 1. Employee oraz Client nie mogą zarządzać pracownikami przez /api/employees (403 Forbidden)
        foreach (var forbiddenToken in new[] { employeeToken, clientToken })
        {
            using var getReq = new HttpRequestMessage(HttpMethod.Get, "/api/employees");
            getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", forbiddenToken);
            var getResp = await http.SendAsync(getReq);
            getResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            using var postReq = new HttpRequestMessage(HttpMethod.Post, "/api/employees")
            {
                Content = JsonContent.Create(new
                {
                    fullName = "Próba Eskalacji",
                    email = "escalate@tenant-b.example.test",
                    city = "Warszawa",
                    telephone = "+48500600700",
                    position = "Kierownik",
                    role = EmployeeRole.Kierownik
                })
            };
            postReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", forbiddenToken);
            var postResp = await http.SendAsync(postReq);
            postResp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        // 2. Owner tenanta B NIE może przejąć konta Ownera tenanta A ani SuperAdmina podając ich e-mail (409 Conflict)
        foreach (var protectedEmail in new[] { victimOwner.Email!, superAdmin.Email! })
        {
            using var hijackReq = new HttpRequestMessage(HttpMethod.Post, "/api/employees")
            {
                Content = JsonContent.Create(new
                {
                    fullName = "Przejęcie Konta",
                    email = protectedEmail,
                    city = "Gdańsk",
                    telephone = "+48500111222",
                    position = "Pracownik",
                    role = EmployeeRole.Pracownik
                })
            };
            hijackReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", attackerOwnerToken);
            var hijackResp = await http.SendAsync(hijackReq);
            hijackResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        }

        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.EnableSystemCrossTenantAccess();
            var reloadedVictim = await verifyDb.Users.SingleAsync(u => u.Id == victimOwner.Id);
            reloadedVictim.TenantId.Should().Be(tenantA, "konto Ownera tenanta A nie może zostać przepięte do tenanta B");

            var reloadedSuper = await verifyDb.Users.SingleAsync(u => u.Id == superAdmin.Id);
            reloadedSuper.TenantId.Should().BeNull("konto SuperAdmina nie może zostać przypięte jako pracownik obcego tenanta");

            var tenantBEmployees = await verifyDb.Employees.IgnoreQueryFilters().Where(e => e.TenantId == tenantB).ToListAsync();
            tenantBEmployees.Should().BeEmpty();
        }

        // 3. Prawidłowe utworzenie nowego pracownika generuje silne hasło tymczasowe, a próba późniejszej podmiany e-maila na konto z innego tenanta w PUT również zwraca 409
        Guid createdEmployeeId;
        using (var validReq = new HttpRequestMessage(HttpMethod.Post, "/api/employees")
        {
            Content = JsonContent.Create(new
            {
                fullName = "Anna Kowalska",
                email = "anna.kowalska@tenant-b.example.test",
                city = "Kraków",
                telephone = "+48600700800",
                position = "Obsługa klienta",
                role = EmployeeRole.Pracownik
            })
        })
        {
            validReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", attackerOwnerToken);
            var validResp = await http.SendAsync(validReq);
            validResp.StatusCode.Should().Be(HttpStatusCode.Created);
            var payload = await validResp.Content.ReadFromJsonAsync<JsonElement>();
            createdEmployeeId = payload.GetProperty("id").GetGuid();
            payload.GetProperty("created").GetBoolean().Should().BeTrue();
            var tempPwd = payload.GetProperty("temporaryPassword").GetString();
            tempPwd.Should().NotBeNullOrWhiteSpace();
            tempPwd!.Length.Should().BeGreaterThanOrEqualTo(16);
        }

        using (var hijackPutReq = new HttpRequestMessage(HttpMethod.Put, $"/api/employees/{createdEmployeeId}")
        {
            Content = JsonContent.Create(new
            {
                fullName = "Anna Kowalska",
                email = victimOwner.Email,
                city = "Kraków",
                telephone = "+48600700800",
                position = "Obsługa klienta",
                role = EmployeeRole.Pracownik
            })
        })
        {
            hijackPutReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", attackerOwnerToken);
            var hijackPutResp = await http.SendAsync(hijackPutReq);
            hijackPutResp.StatusCode.Should().Be(HttpStatusCode.Conflict);
        }
    }

    [Fact]
    public async Task FeedbackService_FailsClosedForNonSuperAdminWithoutTenant_AndBlocksCrossTenantResolveIdor()
    {
        await pg.ResetDataAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var factory = new RealPostgresDbContextFactory(pg);
        var service = new FeedbackService(factory, NullLogger<FeedbackService>.Instance);

        await using (var seed = pg.CreateDbContext())
        {
            seed.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Feedback Tenant A" },
                new Tenant { Id = tenantB, Name = "Feedback Tenant B" });
            await seed.SaveChangesAsync();
        }

        var fbA = await service.SaveAsync(new UserFeedback
        {
            TenantId = tenantA,
            UserEmail = "owner@a.example.test",
            UserRole = RoleNames.Owner,
            Type = FeedbackType.Bug,
            Message = "Błąd w tenancie A"
        });
        var fbB = await service.SaveAsync(new UserFeedback
        {
            TenantId = tenantB,
            UserEmail = "owner@b.example.test",
            UserRole = RoleNames.Owner,
            Type = FeedbackType.Suggestion,
            Message = "Sugestia w tenancie B"
        });

        // Non-SuperAdmin z null / Guid.Empty dostaje UnauthorizedAccessException zamiast pełnej listy cross-tenant!
        await FluentActions.Invoking(() => service.ListAsync(callerTenantId: null, isSuperAdmin: false))
            .Should().ThrowAsync<UnauthorizedAccessException>();
        await FluentActions.Invoking(() => service.ListAsync(callerTenantId: Guid.Empty, isSuperAdmin: false))
            .Should().ThrowAsync<UnauthorizedAccessException>();

        // Owner tenanta A widzi wyłącznie zgłoszenia tenanta A
        var listA = await service.ListAsync(callerTenantId: tenantA, isSuperAdmin: false);
        listA.Select(x => x.Id).Should().Equal(fbA);

        // SuperAdmin widzi oba zgłoszenia cross-tenant
        var listAll = await service.ListAsync(callerTenantId: null, isSuperAdmin: true);
        listAll.Select(x => x.Id).Should().BeEquivalentTo([fbA, fbB]);

        // Owner tenanta B NIE może zamknąć zgłoszenia należącego do tenanta A (IDOR zablokowany)
        await FluentActions.Invoking(() => service.ResolveAsync(fbA, callerTenantId: tenantB, isSuperAdmin: false, resolvedBy: "attacker@b.example.test", notes: "idor"))
            .Should().ThrowAsync<UnauthorizedAccessException>();

        await using (var checkDb = pg.CreateDbContext())
        {
            checkDb.EnableSystemCrossTenantAccess();
            var unchanged = await checkDb.UserFeedbacks.IgnoreQueryFilters().SingleAsync(x => x.Id == fbA);
            unchanged.IsResolved.Should().BeFalse();
        }

        // Właściciel tenanta A zamyka własne zgłoszenie poprawnie
        await service.ResolveAsync(fbA, callerTenantId: tenantA, isSuperAdmin: false, resolvedBy: "owner@a.example.test", notes: "Naprawione");
        await using (var checkDb = pg.CreateDbContext())
        {
            checkDb.EnableSystemCrossTenantAccess();
            var resolved = await checkDb.UserFeedbacks.IgnoreQueryFilters().SingleAsync(x => x.Id == fbA);
            resolved.IsResolved.Should().BeTrue();
            resolved.ResolvedBy.Should().Be("owner@a.example.test");
        }
    }

    [Fact]
    public async Task TenantLogoUpload_RejectsSpoofedSvgOrHtmlPayloads_AndReencodesValidBitmapViaSkiaSharp()
    {
        await pg.ResetDataAsync();
        var tenantId = Guid.NewGuid();
        var tempStorage = Path.Combine(Path.GetTempPath(), $"sr-logo-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStorage);

        try
        {
            await using var appFactory = new Etap12WebAppFactory(pg.ConnectionString, new Dictionary<string, string?>
            {
                ["Storage:Provider"] = "appdata",
                ["Storage:RootPath"] = tempStorage
            });

            ApplicationUser owner;
            using (var scope = appFactory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                db.EnableSystemCrossTenantAccess();
                db.Tenants.Add(new Tenant { Id = tenantId, Name = "Logo Test Rental" });
                await db.SaveChangesAsync();

                var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                if (!await roleManager.RoleExistsAsync(RoleNames.Owner))
                    await roleManager.CreateAsync(new IdentityRole<Guid> { Name = RoleNames.Owner, NormalizedName = "OWNER" });

                var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                owner = new ApplicationUser
                {
                    Id = Guid.NewGuid(),
                    UserName = "logo-owner@example.test",
                    Email = "logo-owner@example.test",
                    EmailConfirmed = true,
                    TenantId = tenantId
                };
                (await userManager.CreateAsync(owner, "StrongPass!2026#Lg")).Succeeded.Should().BeTrue();
                await userManager.AddToRoleAsync(owner, RoleNames.Owner);
            }

            string token;
            using (var jwtScope = appFactory.Services.CreateScope())
            {
                var jwt = jwtScope.ServiceProvider.GetRequiredService<JwtTokenService>();
                token = jwt.CreateUserToken(owner, tenantId, [RoleNames.Owner]).AccessToken;
            }

            using var http = appFactory.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri("https://localhost"),
                AllowAutoRedirect = false
            });

            // 1. Sfałszowany plik SVG/HTML z rozszerzeniem .png musi zostać odrzucony (400 BadRequest)
            using (var spoofForm = new MultipartFormDataContent())
            {
                var spoofBytes = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"></svg>");
                var fileContent = new ByteArrayContent(spoofBytes);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                spoofForm.Add(fileContent, "file", "evil-logo.png");

                using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/tenants/{tenantId}/logo") { Content = spoofForm };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var resp = await http.SendAsync(req);
                resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            }

            await using (var verifyDb = pg.CreateDbContext())
            {
                var t = await verifyDb.Tenants.SingleAsync(x => x.Id == tenantId);
                t.LogoUrl.Should().BeNull();
            }

            // 2. Prawidłowa bitmapa PNG zostaje zdekodowana i re-enkodowana przez SkiaSharp
            byte[] validPng;
            using (var bmp = new SKBitmap(96, 48))
            using (var canvas = new SKCanvas(bmp))
            {
                canvas.Clear(new SKColor(200, 54, 69));
                using var img = SKImage.FromBitmap(bmp);
                using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
                validPng = encoded.ToArray();
            }

            using (var validForm = new MultipartFormDataContent())
            {
                var fileContent = new ByteArrayContent(validPng);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                validForm.Add(fileContent, "file", "brand-logo.png");

                using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/tenants/{tenantId}/logo") { Content = validForm };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var resp = await http.SendAsync(req);
                resp.StatusCode.Should().Be(HttpStatusCode.OK);
            }

            await using (var verifyDb = pg.CreateDbContext())
            {
                var t = await verifyDb.Tenants.SingleAsync(x => x.Id == tenantId);
                t.LogoUrl.Should().NotBeNullOrWhiteSpace();
                t.LogoUrl.Should().StartWith("/files/images/tenants/");
            }
        }
        finally
        {
            if (Directory.Exists(tempStorage))
                Directory.Delete(tempStorage, recursive: true);
        }
    }

    [Fact]
    public async Task DemoTenantCleanupService_DeletesExpiredDemoTenantWithFullFkGraph_WithoutTouchingActiveOrRealTenants()
    {
        await pg.ResetDataAsync();
        var expiredDemoId = Guid.NewGuid();
        var activeDemoId = Guid.NewGuid();
        var realTenantId = Guid.NewGuid();
        var sharedMarketplaceCustomerId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        await using var appFactory = new Etap12WebAppFactory(pg.ConnectionString);

        using (var scope = appFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.EnableSystemCrossTenantAccess();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

            db.Tenants.AddRange(
                new Tenant { Id = expiredDemoId, Name = "Expired Demo", IsDemo = true, DemoExpiresAtUtc = now.AddHours(-2) },
                new Tenant { Id = activeDemoId, Name = "Fresh Demo", IsDemo = true, DemoExpiresAtUtc = now.AddHours(6) },
                new Tenant { Id = realTenantId, Name = "Real Shop", IsDemo = false });

            var demoUser = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "expired-demo@rentspot.example.test",
                Email = "expired-demo@rentspot.example.test",
                EmailConfirmed = true,
                TenantId = expiredDemoId,
                IsDemoUser = true
            };
            (await userManager.CreateAsync(demoUser, "StrongPass!2026#Dm")).Succeeded.Should().BeTrue();

            db.RefreshTokens.Add(new RefreshToken
            {
                Id = Guid.NewGuid(),
                UserId = demoUser.Id,
                Token = $"rt-{Guid.NewGuid():N}",
                ExpiresAtUtc = now.AddDays(7),
                CreatedAtUtc = now
            });

            db.TenantUsers.Add(new TenantUser
            {
                Id = Guid.NewGuid(),
                TenantId = expiredDemoId,
                UserId = demoUser.Id,
                Role = RoleNames.Owner,
                DisplayName = "Demo Owner"
            });

            db.CompanyInfos.Add(new CompanyInfo { Id = Guid.NewGuid(), TenantId = expiredDemoId, Name = "Expired Demo Co" });
            db.ContractTemplates.Add(new ContractTemplate { Id = Guid.NewGuid(), TenantId = expiredDemoId, Content = "1. Warunki demo" });

            var categoryId = Guid.NewGuid();
            var productId = Guid.NewGuid();
            var realProductId = Guid.NewGuid();
            db.ProductCategories.Add(new ProductCategory { Id = categoryId, TenantId = expiredDemoId, Name = "Narty" });
            db.Products.AddRange(
                new Product { Id = productId, TenantId = expiredDemoId, CategoryId = categoryId, Name = "Narty Demo", Sku = "DM-1", DailyPrice = 100m, AvailableQuantity = 5 },
                new Product { Id = realProductId, TenantId = realTenantId, Name = "Narty Real", Sku = "RL-1", DailyPrice = 120m, AvailableQuantity = 5 });

            db.PriceRules.Add(new PriceRule
            {
                Id = Guid.NewGuid(),
                TenantId = expiredDemoId,
                ProductId = productId,
                Name = "Ferie",
                FromDate = new DateOnly(2026, 1, 1),
                ToDate = new DateOnly(2026, 2, 28),
                Type = PriceRuleType.Multiplier,
                Value = 1.2m,
                IsActive = true
            });
            db.ReservationHolds.Add(new ReservationHold
            {
                Id = Guid.NewGuid(),
                TenantId = expiredDemoId,
                ProductId = productId,
                Quantity = 1,
                StartDateUtc = now,
                EndDateUtc = now.AddDays(1),
                ExpiresAtUtc = now.AddMinutes(15)
            });

            var demoCustomerId = Guid.NewGuid();
            db.Customers.AddRange(
                new Customer { Id = demoCustomerId, TenantId = expiredDemoId, FullName = "Klient Demo", Email = "kd@example.test" },
                new Customer { Id = sharedMarketplaceCustomerId, TenantId = Guid.Empty, FullName = "Wspólny Klient Marketplace", Email = "shared@example.test" });

            // Wspólny klient ma zamówienie w prawdziwym tenancie ORAZ wynajem w wygasłym demo tenancie
            var realSessionId = Guid.NewGuid();
            var realOrderId = Guid.NewGuid();
            db.CheckoutSessions.Add(new CheckoutSession
            {
                Id = realSessionId,
                IdempotencyKey = $"cs-real-{Guid.NewGuid():N}",
                ExpiresAtUtc = now.AddHours(1)
            });
            db.MarketplaceOrders.Add(new MarketplaceOrder
            {
                Id = realOrderId,
                OrderNumber = $"ORD-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
                CustomerId = sharedMarketplaceCustomerId,
                CheckoutSessionId = realSessionId,
                Currency = "PLN",
                Status = "Confirmed",
                PaymentStatus = "Paid",
                TotalAmount = 120m,
                IdempotencyKey = $"mo-real-{Guid.NewGuid():N}"
            });

            var demoSessionId = Guid.NewGuid();
            var demoOrderId = Guid.NewGuid();
            db.CheckoutSessions.Add(new CheckoutSession
            {
                Id = demoSessionId,
                IdempotencyKey = $"cs-demo-{Guid.NewGuid():N}",
                ExpiresAtUtc = now.AddHours(1)
            });
            db.MarketplaceOrders.Add(new MarketplaceOrder
            {
                Id = demoOrderId,
                OrderNumber = $"ORD-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}",
                CustomerId = demoCustomerId,
                CheckoutSessionId = demoSessionId,
                Currency = "PLN",
                Status = "Confirmed",
                PaymentStatus = "Paid",
                TotalAmount = 100m,
                IdempotencyKey = $"mo-demo-{Guid.NewGuid():N}"
            });
            db.GuestOrderAccessTokens.Add(new GuestOrderAccessToken
            {
                Id = Guid.NewGuid(),
                CustomerId = demoCustomerId,
                MarketplaceOrderId = demoOrderId,
                TokenHash = new string('a', 64),
                ExpiresAtUtc = now.AddDays(1)
            });

            var demoRentalId = Guid.NewGuid();
            var demoSharedRentalId = Guid.NewGuid();
            var realRentalId = Guid.NewGuid();
            var demoRentalItemId = Guid.NewGuid();

            db.Rentals.AddRange(
                new Rental
                {
                    Id = demoRentalId,
                    TenantId = expiredDemoId,
                    CustomerId = demoCustomerId,
                    MarketplaceOrderId = demoOrderId,
                    OrderSequence = 1,
                    StartDateUtc = now.AddDays(-2),
                    EndDateUtc = now.AddDays(-1),
                    TotalAmount = 100m,
                    Status = RentalStatus.Completed,
                    IdempotencyKey = $"r-demo-{Guid.NewGuid():N}"
                },
                new Rental
                {
                    Id = demoSharedRentalId,
                    TenantId = expiredDemoId,
                    CustomerId = sharedMarketplaceCustomerId,
                    StartDateUtc = now.AddDays(-3),
                    EndDateUtc = now.AddDays(-2),
                    TotalAmount = 100m,
                    Status = RentalStatus.Completed,
                    IdempotencyKey = $"r-demoshared-{Guid.NewGuid():N}"
                },
                new Rental
                {
                    Id = realRentalId,
                    TenantId = realTenantId,
                    CustomerId = sharedMarketplaceCustomerId,
                    MarketplaceOrderId = realOrderId,
                    OrderSequence = 1,
                    StartDateUtc = now.AddDays(-1),
                    EndDateUtc = now.AddDays(1),
                    TotalAmount = 120m,
                    Status = RentalStatus.Active,
                    IdempotencyKey = $"r-real-{Guid.NewGuid():N}"
                });

            db.RentalItems.Add(new RentalItem
            {
                Id = demoRentalItemId,
                RentalId = demoRentalId,
                ProductId = productId,
                Quantity = 1,
                PricePerDay = 100m,
                Subtotal = 100m
            });

            var reviewId = Guid.NewGuid();
            db.RentalReviews.Add(new RentalReview
            {
                Id = reviewId,
                TenantId = expiredDemoId,
                RentalId = demoRentalId,
                CustomerId = demoCustomerId,
                QualityScore = 10,
                PriceScore = 9,
                ServiceScore = 10,
                Comment = "Świetnie"
            });
            db.RentalItemReviews.Add(new RentalItemReview
            {
                Id = Guid.NewGuid(),
                RentalReviewId = reviewId,
                RentalItemId = demoRentalItemId,
                ProductId = productId,
                Rating = 10
            });
            db.CustomerReviews.Add(new CustomerReview
            {
                Id = Guid.NewGuid(),
                TenantId = expiredDemoId,
                CustomerId = demoCustomerId,
                RentalId = demoRentalId,
                TimelinessScore = 10,
                ConditionScore = 10,
                CommunicationScore = 10
            });
            db.RentalReminderDeliveries.Add(new RentalReminderDelivery
            {
                Id = Guid.NewGuid(),
                TenantId = expiredDemoId,
                RentalId = demoRentalId,
                Stage = RentalReminderStage.Final,
                Channel = RentalReminderChannel.Email
            });
            db.RentalConfirmations.Add(new RentalConfirmation
            {
                Id = Guid.NewGuid(),
                TenantId = expiredDemoId,
                RentalId = demoRentalId,
                Token = $"rc-{Guid.NewGuid():N}"
            });
            db.SmsConfirmations.Add(new SmsConfirmation
            {
                Id = Guid.NewGuid(),
                TenantId = expiredDemoId,
                RentalId = demoRentalId,
                Code = "123456",
                PhoneNumber = "+48500100200",
                ExpiresAt = now.AddHours(1)
            });

            db.Invoices.Add(new Invoice
            {
                Id = Guid.NewGuid(),
                TenantId = expiredDemoId,
                RentalId = demoRentalId,
                CustomerId = demoCustomerId,
                Number = "FV/2026/0001",
                IssuedAtUtc = now,
                DueAtUtc = now.AddDays(14),
                NetAmount = 81.30m,
                VatAmount = 18.70m,
                GrossAmount = 100m,
                VatRate = "23%"
            });
            db.InvoiceCounters.Add(new InvoiceCounter { Id = Guid.NewGuid(), TenantId = expiredDemoId, Year = 2026, NextNumber = 2 });

            var discountId = Guid.NewGuid();
            db.DiscountCodes.Add(new DiscountCode { Id = discountId, TenantId = expiredDemoId, Code = "DEMO10", Type = DiscountType.Percentage, Value = 10m });
            db.DiscountRedemptions.Add(new DiscountRedemption { Id = Guid.NewGuid(), TenantId = expiredDemoId, DiscountCodeId = discountId, RentalId = demoRentalId, AppliedAmount = 10m });

            var voucherId = Guid.NewGuid();
            db.Vouchers.Add(new Voucher { Id = voucherId, TenantId = expiredDemoId, Code = $"VCH-{Guid.NewGuid().ToString("N")[..12].ToUpperInvariant()}", InitialBalance = 200m, RemainingBalance = 100m });
            db.VoucherRedemptions.Add(new VoucherRedemption { Id = Guid.NewGuid(), TenantId = expiredDemoId, VoucherId = voucherId, RentalId = demoRentalId, Amount = 100m });

            db.GoogleCalendarConfigs.Add(new GoogleCalendarConfig { Id = Guid.NewGuid(), TenantId = expiredDemoId, RefreshToken = "enc:demo", CalendarId = "primary" });
            db.GoogleCalendarEvents.Add(new GoogleCalendarEvent { Id = Guid.NewGuid(), TenantId = expiredDemoId, RentalId = demoRentalId, EventId = "evt-1" });

            var scheduleId = Guid.NewGuid();
            db.BusinessHoursSchedules.Add(new BusinessHoursSchedule
            {
                Id = scheduleId,
                TenantId = expiredDemoId,
                Days = [new BusinessHoursDay { Id = Guid.NewGuid(), ScheduleId = scheduleId, DayOfWeek = DayOfWeek.Monday, OpenFrom = new TimeOnly(8, 0), OpenTo = new TimeOnly(18, 0) }]
            });
            db.BusinessHoursExceptions.Add(new BusinessHoursException { Id = Guid.NewGuid(), TenantId = expiredDemoId, Date = new DateOnly(2026, 12, 25), IsClosed = true, Reason = "Święto" });

            var empId = Guid.NewGuid();
            db.Employees.Add(new Employee { Id = empId, TenantId = expiredDemoId, FullName = "Jan Staff", Email = "js@example.test", City = "Gdynia", Telephone = "+48500300400", Position = "Pracownik", Role = EmployeeRole.Pracownik });
            db.EmployeePermissions.Add(new EmployeePermissions { Id = Guid.NewGuid(), TenantId = expiredDemoId, EmployeeId = empId });
            db.EmployeeInvitations.Add(new EmployeeInvitation { Id = Guid.NewGuid(), TenantId = expiredDemoId, Email = "inv@example.test", Token = $"ei-{Guid.NewGuid():N}", ExpiresAtUtc = now.AddDays(3) });

            var convId = Guid.NewGuid();
            db.ChatConversations.Add(new ChatConversation { Id = convId, TenantId = expiredDemoId, UserId = demoUser.Id.ToString(), Source = "admin" });
            db.ChatMessages.Add(new ChatMessage { Id = Guid.NewGuid(), TenantId = expiredDemoId, ConversationId = convId, Role = "user", Content = "Hej" });
            db.UserFeedbacks.Add(new UserFeedback { Id = Guid.NewGuid(), TenantId = expiredDemoId, Message = "Test demo" });
            db.AuditLogs.Add(new AuditLog { Id = Guid.NewGuid(), TenantId = expiredDemoId, Message = "Demo action" });
            db.ErrorLogs.Add(new ErrorLog { Id = Guid.NewGuid(), TenantId = expiredDemoId, Message = "Demo error" });

            await db.SaveChangesAsync();
        }

        var cleanup = new DemoTenantCleanupService(appFactory.Services, NullLogger<DemoTenantCleanupService>.Instance);
        await cleanup.CleanupExpiredDemosAsync(CancellationToken.None);

        await using (var verify = pg.CreateDbContext())
        {
            verify.EnableSystemCrossTenantAccess();
            (await verify.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == expiredDemoId)).Should().BeFalse("wygasły tenant demo musi zostać całkowicie usunięty bez błędu FK 23503");
            (await verify.Products.IgnoreQueryFilters().AnyAsync(p => p.TenantId == expiredDemoId)).Should().BeFalse();
            (await verify.Rentals.IgnoreQueryFilters().AnyAsync(r => r.TenantId == expiredDemoId)).Should().BeFalse();
            (await verify.RentalReviews.IgnoreQueryFilters().AnyAsync(r => r.TenantId == expiredDemoId)).Should().BeFalse();
            (await verify.Invoices.IgnoreQueryFilters().AnyAsync(i => i.TenantId == expiredDemoId)).Should().BeFalse();
            (await verify.Users.AnyAsync(u => u.TenantId == expiredDemoId)).Should().BeFalse();

            // Świeży tenant demo, prawdziwy tenant oraz wspólny klient marketplace pozostają nietknięte
            (await verify.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == activeDemoId)).Should().BeTrue();
            (await verify.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == realTenantId)).Should().BeTrue();
            (await verify.Customers.IgnoreQueryFilters().AnyAsync(c => c.Id == sharedMarketplaceCustomerId)).Should().BeTrue();
            (await verify.Rentals.IgnoreQueryFilters().AnyAsync(r => r.TenantId == realTenantId)).Should().BeTrue();
        }
    }

    [Fact]
    public async Task ExpiredHoldsCleaner_BulkDeletesOnlyExpiredHoldsAcrossTenants_ViaExecuteDeleteAsync()
    {
        await pg.ResetDataAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var prodA = Guid.NewGuid();
        var prodB = Guid.NewGuid();
        var activeHoldId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        await using (var seed = pg.CreateDbContext())
        {
            seed.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Holds A" },
                new Tenant { Id = tenantB, Name = "Holds B" });
            seed.Products.AddRange(
                new Product { Id = prodA, TenantId = tenantA, Name = "Rower A", Sku = "HA-1", DailyPrice = 50m, AvailableQuantity = 3 },
                new Product { Id = prodB, TenantId = tenantB, Name = "Rower B", Sku = "HB-1", DailyPrice = 60m, AvailableQuantity = 3 });
            seed.ReservationHolds.AddRange(
                new ReservationHold { Id = Guid.NewGuid(), TenantId = tenantA, ProductId = prodA, Quantity = 1, StartDateUtc = now, EndDateUtc = now.AddDays(1), ExpiresAtUtc = now.AddMinutes(-5) },
                new ReservationHold { Id = Guid.NewGuid(), TenantId = tenantB, ProductId = prodB, Quantity = 2, StartDateUtc = now, EndDateUtc = now.AddDays(1), ExpiresAtUtc = now.AddSeconds(-1) },
                new ReservationHold { Id = activeHoldId, TenantId = tenantA, ProductId = prodA, Quantity = 1, StartDateUtc = now, EndDateUtc = now.AddDays(1), ExpiresAtUtc = now.AddMinutes(20) });
            await seed.SaveChangesAsync();
        }

        await using var appFactory = new Etap12WebAppFactory(pg.ConnectionString);
        var cleaner = new ExpiredHoldsCleaner(
            appFactory.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ExpiredHoldsCleaner>.Instance);

        var deletedCount = await cleaner.CleanExpiredHoldsOnceAsync(CancellationToken.None);
        deletedCount.Should().Be(2);

        await using (var verify = pg.CreateDbContext())
        {
            verify.EnableSystemCrossTenantAccess();
            var remaining = await verify.ReservationHolds.IgnoreQueryFilters().ToListAsync();
            remaining.Select(h => h.Id).Should().Equal(activeHoldId);
        }
    }

    [Fact]
    public async Task BusinessHoursExceptions_CrudPersistsInPostgres_BlocksClosedHolidayWindows_AndAppearsInContactEndpoint()
    {
        await pg.ResetDataAsync();
        var tenantId = Guid.NewGuid();
        var holidayLocal = PolishTimeZone.Today.AddDays(7);
        var holidayDate = DateOnly.FromDateTime(holidayLocal);

        await using (var seed = pg.CreateDbContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Tatry Ski Center", IsDemo = false });
            seed.CompanyInfos.Add(new CompanyInfo
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = "Tatry Ski Center Sp. z o.o.",
                City = "Zakopane",
                Address = "ul. Krupówki 10",
                PhoneNumber = "+48182000000",
                Email = "kontakt@tatry.example.test"
            });
            await seed.SaveChangesAsync();
        }

        await using var appFactory = new Etap12WebAppFactory(pg.ConnectionString);
        using (var scope = appFactory.Services.CreateScope())
        {
            var hours = scope.ServiceProvider.GetRequiredService<IBusinessHoursService>();
            await hours.GetOrCreateScheduleAsync(tenantId);

            // Domyślnie 12:00 czasu polskiego jest otwarte
            var pickupUtc = PolishTimeZone.ToUtc(holidayLocal.Date.AddHours(12));
            var returnUtc = PolishTimeZone.ToUtc(holidayLocal.Date.AddHours(16));
            (await hours.ValidateRentalWindowAsync(tenantId, pickupUtc, returnUtc)).IsValid.Should().BeTrue();

            // Dodajemy wyjątek świąteczny (zamknięte cały dzień)
            var saved = await hours.UpsertExceptionAsync(new BusinessHoursException
            {
                TenantId = tenantId,
                Date = holidayDate,
                IsClosed = true,
                Reason = "Święto Państwowe"
            });

            var list = await hours.ListExceptionsAsync(tenantId);
            list.Should().ContainSingle(x => x.Id == saved.Id && x.Reason == "Święto Państwowe" && x.IsClosed);

            // Teraz okno najmu w tym dniu jest odrzucone przez strażnika godzin pracy
            var closedCheck = await hours.ValidateRentalWindowAsync(tenantId, pickupUtc, returnUtc);
            closedCheck.IsValid.Should().BeFalse();

            // Publiczny endpoint /api/contact zwraca ten wyjątek klientom marketplace
            using var http = appFactory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            var contactResp = await http.GetAsync($"/api/contact?tenantId={tenantId}");
            contactResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var contactJson = await contactResp.Content.ReadAsStringAsync();
            contactJson.Should().Contain("Święto Państwowe");

            // Po usunięciu wyjątku okno znów jest otwarte
            await hours.DeleteExceptionAsync(tenantId, saved.Id);
            (await hours.ListExceptionsAsync(tenantId)).Should().BeEmpty();
            (await hours.ValidateRentalWindowAsync(tenantId, pickupUtc, returnUtc)).IsValid.Should().BeTrue();
        }
    }

    [Fact]
    public async Task SuperAdminSwitchTenantEndpoint_UpdatesSignedTenantClaimAndAuditLog_WhileBlockingNonSuperAdmin()
    {
        await pg.ResetDataAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        await using var appFactory = new Etap12WebAppFactory(pg.ConnectionString);
        using (var scope = appFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.EnableSystemCrossTenantAccess();
            db.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Wypożyczalnia Alfa" },
                new Tenant { Id = tenantB, Name = "Wypożyczalnia Beta" });
            await db.SaveChangesAsync();

            var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            foreach (var role in new[] { RoleNames.SuperAdmin, RoleNames.Owner })
            {
                if (!await roleManager.RoleExistsAsync(role))
                    await roleManager.CreateAsync(new IdentityRole<Guid> { Name = role, NormalizedName = role.ToUpperInvariant() });
            }

            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var ownerA = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "owner-alfa@example.test",
                Email = "owner-alfa@example.test",
                EmailConfirmed = true,
                TenantId = tenantA
            };
            (await userManager.CreateAsync(ownerA, "StrongPass!2026#Oa")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(ownerA, RoleNames.Owner);

            var superUser = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = "super-switch@example.test",
                Email = "super-switch@example.test",
                EmailConfirmed = true,
                TenantId = tenantA
            };
            (await userManager.CreateAsync(superUser, "StrongPass!2026#Su")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(superUser, RoleNames.SuperAdmin);
        }

        // 1. Zwykły Owner ma zablokowany dostęp do /Account/SuperAdminSwitchTenant
        using (var ownerHandler = new CookieJarHandler(appFactory.Server.CreateHandler()))
        using (var ownerClient = new HttpClient(ownerHandler) { BaseAddress = new Uri("https://localhost") })
        {
            await LoginViaIdentityFormAsync(ownerClient, "owner-alfa@example.test", "StrongPass!2026#Oa");
            var dashHtml = await ownerClient.GetStringAsync("/dashboard");
            var csrf = ExtractCsrfToken(dashHtml);

            using var switchResp = await ownerClient.PostAsync("/Account/SuperAdminSwitchTenant", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = csrf,
                ["tenantId"] = tenantB.ToString(),
                ["returnUrl"] = "/dashboard"
            }));

            var denied = switchResp.StatusCode == HttpStatusCode.Forbidden
                || switchResp.RequestMessage?.RequestUri?.AbsolutePath.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase) == true;
            denied.Should().BeTrue("Owner nie może przełączyć własnego konta na obcy tenant przez endpoint SuperAdmina");
        }

        // 2. SuperAdmin przełącza kontekst na tenantB — dostaje świeży podpisany cookie oraz ślad w AuditLogs
        using (var superHandler = new CookieJarHandler(appFactory.Server.CreateHandler()))
        using (var superClient = new HttpClient(superHandler) { BaseAddress = new Uri("https://localhost") })
        {
            await LoginViaIdentityFormAsync(superClient, "super-switch@example.test", "StrongPass!2026#Su");
            var superPageHtml = await superClient.GetStringAsync("/admin/superadmin");
            var csrf = ExtractCsrfToken(superPageHtml);

            using var switchResp = await superClient.PostAsync("/Account/SuperAdminSwitchTenant", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = csrf,
                ["tenantId"] = tenantB.ToString(),
                ["returnUrl"] = "/dashboard"
            }));
            switchResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.EnableSystemCrossTenantAccess();
            var updatedSuper = await verifyDb.Users.SingleAsync(u => u.Email == "super-switch@example.test");
            updatedSuper.TenantId.Should().Be(tenantB);

            var auditExists = await verifyDb.AuditLogs.IgnoreQueryFilters()
                .AnyAsync(a => a.TenantId == tenantB && a.Action == "SuperAdminSwitchTenant");
            auditExists.Should().BeTrue("przełączenie aktywnej wypożyczalni przez SuperAdmina musi zostawiać ślad w AuditLogs");
        }
    }

    [Fact]
    public async Task PostgresAdvisoryJobLock_EnforcesSingleConcurrentHolderAcrossConnections_AndPreventsDuplicateWorkerExecution()
    {
        await pg.ResetDataAsync();
        var tenantId = Guid.NewGuid();
        var prodId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        await using (var seed = pg.CreateDbContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Lock Test Rental" });
            seed.Products.Add(new Product { Id = prodId, TenantId = tenantId, Name = "Deska SUP", Sku = "LOCK-1", DailyPrice = 80m, AvailableQuantity = 4 });
            seed.ReservationHolds.Add(new ReservationHold
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                ProductId = prodId,
                Quantity = 1,
                StartDateUtc = now,
                EndDateUtc = now.AddDays(1),
                ExpiresAtUtc = now.AddMinutes(-10)
            });
            await seed.SaveChangesAsync();
        }

        await using var appFactory = new Etap12WebAppFactory(pg.ConnectionString);
        var jobLock = appFactory.Services.GetRequiredService<SportRental.Admin.Services.Concurrency.IPostgresJobLock>();
        var cleaner = new ExpiredHoldsCleaner(
            appFactory.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ExpiredHoldsCleaner>.Instance);

        // 1. Inna instancja trzyma blokadę doradczą PostgreSQL dla expired-holds-cleaner:
        //    drugie wywołanie TryAcquireAsync musi zwrócić null, a worker musi bezpiecznie pominąć przebieg.
        await using (var firstHolder = await jobLock.TryAcquireAsync(ExpiredHoldsCleaner.JobLockName, CancellationToken.None))
        {
            firstHolder.Should().NotBeNull("pierwsza instancja musi przejąć sesyjną blokadę doradczą PostgreSQL");

            await using var secondAttempt = await jobLock.TryAcquireAsync(ExpiredHoldsCleaner.JobLockName, CancellationToken.None);
            secondAttempt.Should().BeNull("równoległa instancja na drugim połączeniu nie może przejąć zajętej blokady doradczej");

            var deletedWhileLocked = await cleaner.CleanExpiredHoldsOnceAsync(CancellationToken.None);
            deletedWhileLocked.Should().Be(0, "gdy inna instancja trzyma blokadę, worker musi pominąć przebieg zamiast dublować pracę");
        }

        // 2. Po zwolnieniu blokady (DisposeAsync) worker normalnie przejmuje blokadę i usuwa wygasły hold.
        var deletedAfterRelease = await cleaner.CleanExpiredHoldsOnceAsync(CancellationToken.None);
        deletedAfterRelease.Should().Be(1);
    }

    [Fact]
    public async Task HttpPipeline_EmitsSingleAuthoritativeContentSecurityPolicy_WithFrameAncestorsNoneAndObjectSrcNone()
    {
        await pg.ResetDataAsync();
        await using var appFactory = new Etap12WebAppFactory(pg.ConnectionString);
        using var client = appFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        foreach (var path in new[] { "/terms", "/Account/Login", "/products" })
        {
            using var resp = await client.GetAsync(path);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
            resp.Headers.TryGetValues("Content-Security-Policy", out var cspValues).Should().BeTrue($"ścieżka {path} musi emitować nagłówek CSP");

            var cspList = cspValues!.ToList();
            cspList.Should().ContainSingle("aplikacja powinna emitować dokładnie jeden autorytatywny nagłówek Content-Security-Policy");

            var csp = cspList[0];
            csp.Should().Contain("default-src 'self'");
            csp.Should().Contain("object-src 'none'");
            csp.Should().Contain("frame-ancestors 'none'");
            csp.Should().Contain("script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval'");
            csp.Should().Contain("img-src 'self' data: blob: https:");
            csp.Should().NotContain("frame-ancestors 'self'");
        }
    }

    private static async Task LoginViaIdentityFormAsync(HttpClient client, string email, string password)
    {
        var loginHtml = await client.GetStringAsync("/Account/Login");
        var csrf = ExtractCsrfToken(loginHtml);

        using var resp = await client.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = csrf,
            ["_handler"] = "login",
            ["Input.Email"] = email,
            ["Input.Password"] = password,
            ["Input.RememberMe"] = "false"
        }));
        resp.IsSuccessStatusCode.Should().BeTrue();
    }

    private static string ExtractCsrfToken(string html)
    {
        var match = Regex.Match(html, @"<input[^>]*name=""__RequestVerificationToken""[^>]*value=""([^""]+)""", RegexOptions.IgnoreCase);
        if (!match.Success)
            match = Regex.Match(html, @"<input[^>]*value=""([^""]+)""[^>]*name=""__RequestVerificationToken""", RegexOptions.IgnoreCase);
        match.Success.Should().BeTrue("strona musi zawierać ukryty token anty-CSRF");
        return match.Groups[1].Value;
    }

    private sealed class Etap12WebAppFactory(
        string connectionString,
        Dictionary<string, string?>? extraConfig = null) : WebApplicationFactory<Program>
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
                    ["Jwt:SigningKey"] = "TestOnlySigningKeyForEtap12PostgresIntegrationSuite_Min32Bytes!",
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
        }
    }

    private sealed class CookieJarHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly CookieContainer _cookies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var current = request;
            for (var redirects = 0; redirects < 6; redirects++)
            {
                if (current.RequestUri != null)
                {
                    var cookieHeader = _cookies.GetCookieHeader(current.RequestUri);
                    if (!string.IsNullOrEmpty(cookieHeader))
                    {
                        current.Headers.Remove("Cookie");
                        current.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                    }
                }

                var response = await base.SendAsync(current, cancellationToken);
                if (current.RequestUri != null && response.Headers.TryGetValues("Set-Cookie", out var setCookies))
                {
                    foreach (var sc in setCookies)
                        _cookies.SetCookies(current.RequestUri, sc);
                }

                if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.MovedPermanently
                    && response.Headers.Location is { } location)
                {
                    var nextUri = location.IsAbsoluteUri
                        ? location
                        : new Uri(current.RequestUri!, location);
                    response.Dispose();
                    current = new HttpRequestMessage(HttpMethod.Get, nextUri);
                    continue;
                }

                return response;
            }

            throw new InvalidOperationException("Przekroczono limit przekierowań HTTP w teście.");
        }
    }

    private sealed class RealPostgresDbContextFactory(PostgresFixture pg) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => pg.CreateUnscopedDbContext();
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(pg.CreateUnscopedDbContext());
    }
}
