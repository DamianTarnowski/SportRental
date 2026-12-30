using System.Net;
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
using SportRental.Admin.Services;
using SportRental.Admin.Services.Chat;
using SportRental.Admin.Services.Search;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

/// <summary>
/// Testy integracyjne Etapu 15 wykonywane na prawdziwym PostgreSQL 17 i potoku HTTP ASP.NET Core (zero mocków):
/// - <c>VoucherService.RedeemAsync</c>: atomowa blokada double-spend pod 10 równoległymi wątkami (<c>Serializable</c> + <c>FOR UPDATE</c>),
///   izolacja między tenantami, fail-closed dla <c>Guid.Empty</c> oraz <c>CancelAsync</c>
/// - <c>DiscountService.RedeemAsync</c>: atomowy limit <c>MaxUses</c> pod 10 równoległymi wywołaniami (<c>Serializable</c> + <c>FOR UPDATE</c>),
///   blokada kodów nieaktywnych i obcych tenantów
/// - <c>ReadToolService</c> oraz <c>SearchService</c>: fail-closed (<c>UnauthorizedAccessException</c>) dla pustego <c>TenantId</c>
///   i ochrona globalnych klientów marketplace przed wyciekiem
/// - <c>RegisterEmployee.razor</c>: blokada przejęcia konta <c>SuperAdmin</c> / <c>Owner</c> / obcego tenanta bez znajomości hasła,
///   weryfikacja hasła istniejącego klienta oraz poprawne przekierowanie 302 dla nowego pracownika
/// - <c>RegisterOwner.razor</c>: brak osieroconych rekordów <c>Tenant</c>/<c>CompanyInfo</c> przy zduplikowanym e-mailu,
///   utworzenie członkostwa <c>TenantUser</c> (<c>Owner</c>) i czyste przekierowanie 302.
/// </summary>
[Collection("postgres")]
public sealed class Etap15ConcurrencyAndTenancyPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task VoucherService_ConcurrentRedeemAsync_PreventsDoubleSpend_EnforcesTenantIsolation_AndSupportsCancelAsync()
    {
        await pg.ResetDataAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var rentalIds = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();

        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            seed.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Voucher Tenant A" },
                new Tenant { Id = tenantB, Name = "Voucher Tenant B" });
            seed.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = tenantA,
                FullName = "Anna Kowalska",
                Email = "anna.voucher@example.test"
            });

            var startUtc = PolishTimeZone.ToUtc(PolishTimeZone.Today.AddDays(2));
            var endUtc = PolishTimeZone.ToUtc(PolishTimeZone.Today.AddDays(4));
            foreach (var rId in rentalIds)
            {
                seed.Rentals.Add(new Rental
                {
                    Id = rId,
                    TenantId = tenantA,
                    CustomerId = customerId,
                    StartDateUtc = startUtc,
                    EndDateUtc = endUtc,
                    TotalAmount = 100m,
                    Status = RentalStatus.Pending
                });
            }
            await seed.SaveChangesAsync();
        }

        var dbFactory = new RealPostgresDbContextFactory(pg);
        var voucherService = new VoucherService(dbFactory, NullLogger<VoucherService>.Instance);

        // Fail-closed przy pustym TenantId
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            voucherService.CreateAsync(Guid.Empty, 100m, "Test", null, null, null));
        (await voucherService.ValidateAsync("VCH-AAAA-BBBB-CCCC", tenantId: Guid.Empty)).IsValid.Should().BeFalse();

        var created = await voucherService.CreateAsync(
            tenantA,
            balance: 100m,
            toName: "Anna Kowalska",
            toEmail: "anna.voucher@example.test",
            expires: DateOnly.FromDateTime(PolishTimeZone.Today.AddMonths(6)),
            createdByUserId: null);

        created.Code.Should().StartWith("VCH-");
        created.RemainingBalance.Should().Be(100m);

        // Izolacja między tenantami
        (await voucherService.ValidateAsync(created.Code, tenantId: tenantB)).IsValid.Should().BeFalse();
        (await voucherService.RedeemAsync(created.Id, rentalIds[0], tenantB, 50m)).Should().BeFalse();
        (await voucherService.CancelAsync(tenantB, created.Id)).Should().BeFalse();

        // 10 równoległych prób wykorzystania 60 PLN z salda 100 PLN:
        // pierwszy wątek pobierze 60 PLN, drugi pozostałe 40 PLN, a 8 pozostałych otrzyma false (brak double-spend!).
        using var startGate = new ManualResetEventSlim(false);
        var tasks = rentalIds.Select(rId => Task.Run(async () =>
        {
            startGate.Wait();
            return await voucherService.RedeemAsync(created.Id, rId, tenantA, 60m);
        })).ToArray();

        startGate.Set();
        var results = await Task.WhenAll(tasks);

        results.Count(ok => ok).Should().Be(2);
        results.Count(ok => !ok).Should().Be(8);

        await using (var verify = pg.CreateDbContext())
        {
            verify.RequireTenant(tenantA);
            var stored = await verify.Vouchers.SingleAsync(v => v.Id == created.Id);
            stored.RemainingBalance.Should().Be(0m);
            stored.Status.Should().Be(VoucherStatus.FullyRedeemed);

            var redemptions = await verify.VoucherRedemptions.Where(vr => vr.VoucherId == created.Id).ToListAsync();
            redemptions.Should().HaveCount(2);
            redemptions.Select(vr => vr.Amount).OrderByDescending(x => x).Should().Equal(60m, 40m);
            redemptions.Sum(vr => vr.Amount).Should().Be(100m);
        }

        // Test anulowania aktywnego vouchera przez CancelAsync
        var cancellable = await voucherService.CreateAsync(tenantA, 150m, "Do anulowania", null, null, null);
        (await voucherService.CancelAsync(tenantA, cancellable.Id)).Should().BeTrue();
        (await voucherService.ValidateAsync(cancellable.Code, tenantId: tenantA)).IsValid.Should().BeFalse();
        (await voucherService.RedeemAsync(cancellable.Id, rentalIds[0], tenantA, 50m)).Should().BeFalse();
    }

    [Fact]
    public async Task DiscountService_ConcurrentRedeemAsync_EnforcesMaxUsesAtomically_AndRejectsInactiveOrCrossTenantCodes()
    {
        await pg.ResetDataAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var discountId = Guid.NewGuid();
        var inactiveDiscountId = Guid.NewGuid();
        var rentalIds = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();

        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            seed.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Discount Tenant A" },
                new Tenant { Id = tenantB, Name = "Discount Tenant B" });
            seed.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = tenantA,
                FullName = "Piotr Nowak",
                Email = "piotr.discount@example.test"
            });

            var today = DateOnly.FromDateTime(PolishTimeZone.Today);
            seed.DiscountCodes.AddRange(
                new DiscountCode
                {
                    Id = discountId,
                    TenantId = tenantA,
                    Code = "FERIE2026",
                    Type = DiscountType.Percentage,
                    Value = 20m,
                    MaxUses = 3,
                    UsedCount = 0,
                    ValidFrom = today.AddDays(-1),
                    ValidTo = today.AddDays(14),
                    IsActive = true
                },
                new DiscountCode
                {
                    Id = inactiveDiscountId,
                    TenantId = tenantA,
                    Code = "WYLACZONY",
                    Type = DiscountType.FixedAmount,
                    Value = 50m,
                    IsActive = false
                });

            var startUtc = PolishTimeZone.ToUtc(PolishTimeZone.Today.AddDays(1));
            var endUtc = PolishTimeZone.ToUtc(PolishTimeZone.Today.AddDays(3));
            foreach (var rId in rentalIds)
            {
                seed.Rentals.Add(new Rental
                {
                    Id = rId,
                    TenantId = tenantA,
                    CustomerId = customerId,
                    StartDateUtc = startUtc,
                    EndDateUtc = endUtc,
                    TotalAmount = 200m,
                    Status = RentalStatus.Pending
                });
            }
            await seed.SaveChangesAsync();
        }

        var dbFactory = new RealPostgresDbContextFactory(pg);
        var discountService = new DiscountService(dbFactory, NullLogger<DiscountService>.Instance);

        // Fail-closed dla pustego i obcego tenanta oraz kodu wyłączonego
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            discountService.ValidateAsync(Guid.Empty, "FERIE2026", 200m));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            discountService.RedeemAsync(Guid.Empty, discountId, rentalIds[0], 40m));
        (await discountService.ValidateAsync(tenantB, "FERIE2026", 200m)).IsValid.Should().BeFalse();
        (await discountService.RedeemAsync(tenantB, discountId, rentalIds[0], 40m)).Should().BeFalse();
        (await discountService.RedeemAsync(tenantA, inactiveDiscountId, rentalIds[0], 50m)).Should().BeFalse();

        var validCheck = await discountService.ValidateAsync(tenantA, "ferie2026", 200m);
        validCheck.IsValid.Should().BeTrue();
        validCheck.DiscountAmount.Should().Be(40m);

        // 10 równoległych prób wykorzystania kodu z MaxUses = 3
        using var startGate = new ManualResetEventSlim(false);
        var tasks = rentalIds.Select(rId => Task.Run(async () =>
        {
            startGate.Wait();
            return await discountService.RedeemAsync(tenantA, discountId, rId, 40m);
        })).ToArray();

        startGate.Set();
        var outcomes = await Task.WhenAll(tasks);

        outcomes.Count(ok => ok).Should().Be(3, "dokładnie 3 równoległe transakcje mogą zająć pulę MaxUses=3");
        outcomes.Count(ok => !ok).Should().Be(7);

        await using (var verify = pg.CreateDbContext())
        {
            verify.RequireTenant(tenantA);
            var stored = await verify.DiscountCodes.SingleAsync(c => c.Id == discountId);
            stored.UsedCount.Should().Be(3);

            var redemptions = await verify.DiscountRedemptions.Where(dr => dr.DiscountCodeId == discountId).ToListAsync();
            redemptions.Should().HaveCount(3);
        }

        // Po wyczerpaniu limitu walidacja odrzuca kod
        (await discountService.ValidateAsync(tenantA, "FERIE2026", 200m)).IsValid.Should().BeFalse();
    }

    [Fact]
    public async Task ReadToolServiceAndSearchService_FailClosedOnEmptyTenant_PreventingMarketplaceCustomerLeakage()
    {
        await pg.ResetDataAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            seed.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Search Tenant A" },
                new Tenant { Id = tenantB, Name = "Search Tenant B" });
            seed.Customers.AddRange(
                new Customer
                {
                    Id = Guid.NewGuid(),
                    TenantId = Guid.Empty,
                    FullName = "Globalny Klient Marketplace",
                    Email = "global.marketplace@example.test",
                    PhoneNumber = "+48500100200"
                },
                new Customer
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantA,
                    FullName = "Lokalny Klient A",
                    Email = "lokalny.a@example.test"
                },
                new Customer
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantB,
                    FullName = "Tajny Klient B",
                    Email = "tajny.b@example.test"
                });
            await seed.SaveChangesAsync();
        }

        var dbFactory = new RealPostgresDbContextFactory(pg);
        var readTools = new ReadToolService(dbFactory, NullLogger<ReadToolService>.Instance);
        var searchService = new SearchService(dbFactory);

        // Puste Guid.Empty rzuca UnauthorizedAccessException zamiast zwracać rekordy TenantId == null
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            readTools.GetCustomerHistoryAsync(Guid.Empty, "Globalny"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            readTools.GetTodayRentalsAsync(Guid.Empty));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            searchService.SearchAsync(Guid.Empty, "Klient"));

        // Tenant A widzi wyłącznie swojego klienta i nie widzi ani niepowiązanego konta globalnego, ani klienta Tenant B
        var hitsA = await searchService.SearchAsync(tenantA, "Klient");
        hitsA.Select(h => h.Title).Should().ContainSingle().Which.Should().Be("Lokalny Klient A");

        using var globalHistoryDoc = JsonDocument.Parse(await readTools.GetCustomerHistoryAsync(tenantA, "Globalny"));
        globalHistoryDoc.RootElement.GetProperty("found").GetBoolean().Should().BeFalse();

        using var localHistoryDoc = JsonDocument.Parse(await readTools.GetCustomerHistoryAsync(tenantA, "Lokalny Klient A"));
        localHistoryDoc.RootElement.GetProperty("found").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task RegisterEmployee_BlocksSuperAdminAndOwnerAccountTakeover_RequiresExistingClientPassword_AndRedirectsCleanlyOnValidInvite()
    {
        await pg.ResetDataAsync();
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        const string superAdminEmail = "superadmin-root@rentspot.example.test";
        const string victimOwnerEmail = "victim-owner@tenant-a.example.test";
        const string existingClientEmail = "existing-client@marketplace.example.test";
        const string freshEmployeeEmail = "fresh-employee@tenant-b.example.test";
        const string realClientPassword = "RealClientPass!2026#Ok";

        await using var appFactory = new Etap15WebAppFactory(pg.ConnectionString);
        using (var scope = appFactory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.EnableSystemCrossTenantAccess();
            db.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Victim Shop A" },
                new Tenant { Id = tenantB, Name = "Attacker Shop B" });
            await db.SaveChangesAsync();

            var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            foreach (var role in new[] { RoleNames.SuperAdmin, RoleNames.Owner, RoleNames.Employee, RoleNames.Client })
            {
                if (!await roleManager.RoleExistsAsync(role))
                {
                    await roleManager.CreateAsync(new IdentityRole<Guid>
                    {
                        Name = role,
                        NormalizedName = role.ToUpperInvariant()
                    });
                }
            }

            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();

            var superAdmin = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = superAdminEmail,
                Email = superAdminEmail,
                EmailConfirmed = true,
                TenantId = null
            };
            (await userManager.CreateAsync(superAdmin, "SuperSecretRoot!2026#1")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(superAdmin, RoleNames.SuperAdmin);

            var victimOwner = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = victimOwnerEmail,
                Email = victimOwnerEmail,
                EmailConfirmed = true,
                TenantId = tenantA
            };
            (await userManager.CreateAsync(victimOwner, "VictimOwnerSecret!2026#2")).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(victimOwner, RoleNames.Owner);

            var existingClient = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = existingClientEmail,
                Email = existingClientEmail,
                EmailConfirmed = true,
                TenantId = null
            };
            (await userManager.CreateAsync(existingClient, realClientPassword)).Succeeded.Should().BeTrue();
            await userManager.AddToRoleAsync(existingClient, RoleNames.Client);

            db.EmployeeInvitations.AddRange(
                new EmployeeInvitation
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantB,
                    Email = superAdminEmail,
                    Role = EmployeeRole.Pracownik,
                    Token = "tok-hijack-superadmin",
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddDays(3)
                },
                new EmployeeInvitation
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantB,
                    Email = victimOwnerEmail,
                    Role = EmployeeRole.Pracownik,
                    Token = "tok-hijack-owner",
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddDays(3)
                },
                new EmployeeInvitation
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantB,
                    Email = existingClientEmail,
                    Role = EmployeeRole.Pracownik,
                    Token = "tok-existing-client",
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddDays(3)
                },
                new EmployeeInvitation
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantB,
                    Email = freshEmployeeEmail,
                    Role = EmployeeRole.Pracownik,
                    Token = "tok-valid-fresh-emp",
                    CreatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddDays(3)
                });
            await db.SaveChangesAsync();
        }

        // 1. Próba przejęcia konta SuperAdmina przez link zaproszenia pracownika (CVSS 9.9 regresja) -> MUSI być zablokowana!
        {
            using var jar = new NonRedirectingCookieHandler(appFactory.Server.CreateHandler());
            using var client = new HttpClient(jar) { BaseAddress = new Uri("https://localhost") };

            var getHtml = await (await client.GetAsync("/Account/RegisterEmployee?token=tok-hijack-superadmin")).Content.ReadAsStringAsync();
            var csrf = ExtractAntiforgeryToken(getHtml);

            var postResp = await client.PostAsync("/Account/RegisterEmployee?token=tok-hijack-superadmin",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = csrf,
                    ["_handler"] = "register-employee",
                    ["Input.FullName"] = "Attacker Hijack",
                    ["Input.Email"] = superAdminEmail,
                    ["Input.Password"] = "AttackerArbitrary!2026",
                    ["Input.ConfirmPassword"] = "AttackerArbitrary!2026"
                }));

            postResp.StatusCode.Should().Be(HttpStatusCode.OK, "odrzucona próba przejęcia konta nie może przekierować do /dashboard ani zalogować atakującego");
            postResp.Headers.Contains("Set-Cookie").Should().BeFalse("atakujący nie może otrzymać ciasteczka sesji Identity");
        }

        // 2. Próba przejęcia konta Ownera innego tenanta -> MUSI być zablokowana!
        {
            using var jar = new NonRedirectingCookieHandler(appFactory.Server.CreateHandler());
            using var client = new HttpClient(jar) { BaseAddress = new Uri("https://localhost") };

            var getHtml = await (await client.GetAsync("/Account/RegisterEmployee?token=tok-hijack-owner")).Content.ReadAsStringAsync();
            var csrf = ExtractAntiforgeryToken(getHtml);

            var postResp = await client.PostAsync("/Account/RegisterEmployee?token=tok-hijack-owner",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = csrf,
                    ["_handler"] = "register-employee",
                    ["Input.FullName"] = "Attacker Owner Hijack",
                    ["Input.Email"] = victimOwnerEmail,
                    ["Input.Password"] = "AttackerArbitrary!2026",
                    ["Input.ConfirmPassword"] = "AttackerArbitrary!2026"
                }));

            postResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 3. Istniejące konto klienta z błędnym hasłem -> odrzucone; z prawidłowym hasłem -> przyjęte!
        {
            using var jar = new NonRedirectingCookieHandler(appFactory.Server.CreateHandler());
            using var client = new HttpClient(jar) { BaseAddress = new Uri("https://localhost") };

            var getHtml = await (await client.GetAsync("/Account/RegisterEmployee?token=tok-existing-client")).Content.ReadAsStringAsync();
            var csrf = ExtractAntiforgeryToken(getHtml);

            var wrongPassResp = await client.PostAsync("/Account/RegisterEmployee?token=tok-existing-client",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = csrf,
                    ["_handler"] = "register-employee",
                    ["Input.FullName"] = "Klient Bez Hasła",
                    ["Input.Email"] = existingClientEmail,
                    ["Input.Password"] = "WrongPassword!9999",
                    ["Input.ConfirmPassword"] = "WrongPassword!9999"
                }));
            wrongPassResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var wrongHtml = WebUtility.HtmlDecode(await wrongPassResp.Content.ReadAsStringAsync());
            wrongHtml.Should().Contain("Podaj aktualne hasło tego konta");

            await using (var midVerify = pg.CreateDbContext())
            {
                midVerify.EnableSystemCrossTenantAccess();
                var untouchedClient = await midVerify.Users.SingleAsync(u => u.Email == existingClientEmail);
                untouchedClient.TenantId.Should().BeNull("klient bez podania właściwego hasła nie mógł zostać przejęty");
            }

            var csrfRetry = ExtractAntiforgeryToken(wrongHtml);
            var rightPassResp = await client.PostAsync("/Account/RegisterEmployee?token=tok-existing-client",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = csrfRetry,
                    ["_handler"] = "register-employee",
                    ["Input.FullName"] = "Klient Z Prawidłowym Hasłem",
                    ["Input.Email"] = existingClientEmail,
                    ["Input.Password"] = realClientPassword,
                    ["Input.ConfirmPassword"] = realClientPassword
                }));
            rightPassResp.StatusCode.Should().Be(HttpStatusCode.Found);
            rightPassResp.Headers.Location?.ToString().Should().EndWith("/dashboard");
        }

        // 4. Prawidłowa rejestracja nowego pracownika -> czyste przekierowanie 302 do /dashboard bez NavigationException w catch!
        {
            using var jar = new NonRedirectingCookieHandler(appFactory.Server.CreateHandler());
            using var client = new HttpClient(jar) { BaseAddress = new Uri("https://localhost") };

            var getHtml = await (await client.GetAsync("/Account/RegisterEmployee?token=tok-valid-fresh-emp")).Content.ReadAsStringAsync();
            var csrf = ExtractAntiforgeryToken(getHtml);

            var validResp = await client.PostAsync("/Account/RegisterEmployee?token=tok-valid-fresh-emp",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = csrf,
                    ["_handler"] = "register-employee",
                    ["Input.FullName"] = "Marek Pracownik",
                    ["Input.Email"] = freshEmployeeEmail,
                    ["Input.Password"] = "FreshStaffPass!2026#9",
                    ["Input.ConfirmPassword"] = "FreshStaffPass!2026#9"
                }));

            validResp.StatusCode.Should().Be(HttpStatusCode.Found);
            validResp.Headers.Location?.ToString().Should().EndWith("/dashboard");
        }

        await using (var verify = pg.CreateDbContext())
        {
            verify.EnableSystemCrossTenantAccess();
            var sa = await verify.Users.SingleAsync(u => u.Email == superAdminEmail);
            sa.TenantId.Should().BeNull("SuperAdmin nie mógł zostać przepisany do tenanta atakującego");

            var vo = await verify.Users.SingleAsync(u => u.Email == victimOwnerEmail);
            vo.TenantId.Should().Be(tenantA, "Owner wypożyczalni A musiał zachować swój TenantId");

            var cl = await verify.Users.SingleAsync(u => u.Email == existingClientEmail);
            cl.TenantId.Should().Be(tenantB, "po podaniu prawidłowego hasła istniejący klient przyjmuje zaproszenie");

            var empUser = await verify.Users.SingleAsync(u => u.Email == freshEmployeeEmail);
            empUser.TenantId.Should().Be(tenantB);

            var invite = await verify.EmployeeInvitations.IgnoreQueryFilters().SingleAsync(i => i.Token == "tok-valid-fresh-emp");
            invite.IsUsed.Should().BeTrue();
        }
    }

    [Fact]
    public async Task RegisterOwner_PreventsOrphanTenantOnDuplicateEmail_CreatesTenantUserMembership_AndRedirectsCleanly()
    {
        await pg.ResetDataAsync();
        const string existingEmail = "already-taken@rentspot.example.test";
        const string newOwnerEmail = "fresh-partner@rentspot.example.test";

        await using var appFactory = new Etap15WebAppFactory(pg.ConnectionString, new Dictionary<string, string?>
        {
            ["Features:AllowOwnerSelfRegistration"] = "true"
        });

        using (var scope = appFactory.Services.CreateScope())
        {
            var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            foreach (var role in new[] { RoleNames.SuperAdmin, RoleNames.Owner, RoleNames.Employee, RoleNames.Client })
            {
                if (!await roleManager.RoleExistsAsync(role))
                {
                    await roleManager.CreateAsync(new IdentityRole<Guid>
                    {
                        Name = role,
                        NormalizedName = role.ToUpperInvariant()
                    });
                }
            }

            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var existing = new ApplicationUser
            {
                Id = Guid.NewGuid(),
                UserName = existingEmail,
                Email = existingEmail,
                EmailConfirmed = true
            };
            (await userManager.CreateAsync(existing, "ExistingPass!2026#1")).Succeeded.Should().BeTrue();
        }

        // 1. Próba rejestracji Ownera na zajęty adres e-mail nie może zostawić osieroconego Tenanta w bazie
        {
            using var jar = new NonRedirectingCookieHandler(appFactory.Server.CreateHandler());
            using var client = new HttpClient(jar) { BaseAddress = new Uri("https://localhost") };

            var getHtml = await (await client.GetAsync("/Account/RegisterOwner")).Content.ReadAsStringAsync();
            var csrf = ExtractAntiforgeryToken(getHtml);

            var dupResp = await client.PostAsync("/Account/RegisterOwner",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = csrf,
                    ["_handler"] = "register",
                    ["Input.TenantName"] = "Osierocona Wypożyczalnia",
                    ["Input.Email"] = existingEmail,
                    ["Input.Password"] = "NewOwnerPass!2026#2",
                    ["Input.ConfirmPassword"] = "NewOwnerPass!2026#2"
                }));

            dupResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using (var checkDb = pg.CreateDbContext())
        {
            checkDb.EnableSystemCrossTenantAccess();
            (await checkDb.Tenants.IgnoreQueryFilters().CountAsync()).Should().Be(0, "duplikat e-maila nie może tworzyć osieroconego Tenanta");
            (await checkDb.CompanyInfos.IgnoreQueryFilters().CountAsync()).Should().Be(0);
        }

        // 2. Prawidłowa rejestracja nowego Ownera tworzy Tenant + CompanyInfo + TenantUser(Owner) i przekierowuje 302 do /dashboard
        {
            using var jar = new NonRedirectingCookieHandler(appFactory.Server.CreateHandler());
            using var client = new HttpClient(jar) { BaseAddress = new Uri("https://localhost") };

            var getHtml = await (await client.GetAsync("/Account/RegisterOwner")).Content.ReadAsStringAsync();
            var csrf = ExtractAntiforgeryToken(getHtml);

            var okResp = await client.PostAsync("/Account/RegisterOwner",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["__RequestVerificationToken"] = csrf,
                    ["_handler"] = "register",
                    ["Input.TenantName"] = "Tatrzański Sprzęt Sportowy",
                    ["Input.Email"] = newOwnerEmail,
                    ["Input.Password"] = "NewOwnerPass!2026#2",
                    ["Input.ConfirmPassword"] = "NewOwnerPass!2026#2"
                }));

            okResp.StatusCode.Should().Be(HttpStatusCode.Found);
            okResp.Headers.Location?.ToString().Should().EndWith("/dashboard");
        }

        await using (var verify = pg.CreateDbContext())
        {
            verify.EnableSystemCrossTenantAccess();
            var ownerUser = await verify.Users.SingleAsync(u => u.Email == newOwnerEmail);
            ownerUser.TenantId.Should().NotBeNull();

            var tenant = await verify.Tenants.SingleAsync(t => t.Id == ownerUser.TenantId!.Value);
            tenant.Name.Should().Be("Tatrzański Sprzęt Sportowy");

            var membership = await verify.TenantUsers.IgnoreQueryFilters()
                .SingleAsync(tu => tu.TenantId == tenant.Id && tu.UserId == ownerUser.Id);
            membership.Role.Should().Be(RoleNames.Owner);
        }
    }

    private static string ExtractAntiforgeryToken(string html)
    {
        var match = Regex.Match(html, @"<input[^>]*name=""__RequestVerificationToken""[^>]*value=""([^""]+)""", RegexOptions.IgnoreCase);
        if (!match.Success)
            match = Regex.Match(html, @"<input[^>]*value=""([^""]+)""[^>]*name=""__RequestVerificationToken""", RegexOptions.IgnoreCase);
        match.Success.Should().BeTrue("formularz musi zawierać token anty-CSRF __RequestVerificationToken");
        return match.Groups[1].Value;
    }

    private sealed class Etap15WebAppFactory(
        string connectionString,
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
                    ["Jwt:SigningKey"] = "TestOnlySigningKeyForEtap15PostgresIntegrationSuite_Min32Bytes!",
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

    private sealed class NonRedirectingCookieHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly CookieContainer _cookies = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri != null)
            {
                var cookieHeader = _cookies.GetCookieHeader(request.RequestUri);
                if (!string.IsNullOrEmpty(cookieHeader))
                {
                    request.Headers.Remove("Cookie");
                    request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
                }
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
}
