using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using MudBlazor.Services;
using SportRental.Admin.Components.Pages.Public;
using SportRental.Admin.Payments;
using SportRental.Admin.Services;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;
using SportRental.Shared.Legal;
using SportRental.Shared.Models;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

/// <summary>
/// Testy integracyjne Etapu 19 na prawdziwym PostgreSQL 17 (bez mocków bazy danych):
/// - <c>Program.EnsureIdentityRolesAsync</c> + <c>POST /api/auth/register</c>: świeża baza bez <c>/Account/Demo</c>
///   poprawnie seeduje role Identity (<c>SuperAdmin</c>, <c>Owner</c>, <c>Employee</c>, <c>Client</c>), tworzy globalne
///   konto klienta marketplace (<c>TenantId == null</c>) i po potwierdzeniu skrzynki pozwala na pełne logowanie
///   <c>POST /api/auth/login</c> oraz odczyt <c>GET /api/auth/me</c>.
/// - Kolejność <c>UseExceptionHandler</c> w <c>Program.cs</c>: nieobsłużony wyjątek na ścieżce <c>/api/*</c> zwraca
///   JSON <c>ProblemDetails</c> (<c>application/problem+json</c>) bez wycieku szczegółów wewnętrznych i nigdy nie
///   podmienia odpowiedzi na stronę HTML <c>/Error</c>, podczas gdy trasy przeglądarkowe zachowują stronę HTML <c>/Error</c>.
/// - <c>RentalSurvey.razor</c> (<c>/ankieta/{RentalId}</c>) + <c>ReviewSurveyTokenService</c>: blokuje wystawienie opinii
///   dla niezwróconego wynajmu (<c>Confirmed</c>) mimo poprawnego tokenu DataProtection, natomiast dla zakończonego
///   wynajmu (<c>Completed</c>) zapisuje opinię w PostgreSQL 17 i udostępnia ją w <c>GET /api/reviews</c>.
/// </summary>
[Collection("postgres")]
public sealed class Etap19CustomerExperiencePostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task FreshDatabaseWithoutDemoSeed_SupportsPublicCustomerRegistrationAndLogin_ViaEnsureIdentityRoles()
    {
        await pg.ResetDataAsync();
        var tempStorageDir = Path.Combine(Path.GetTempPath(), $"sr-etap19-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStorageDir);

        try
        {
            await using var appFactory = new Etap19WebAppFactory(pg.ConnectionString, tempStorageDir, addBoomEndpoints: false);
            using var client = appFactory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true,
                BaseAddress = new Uri("https://localhost")
            });

            // Upewniamy się, że baza po ResetDataAsync faktycznie nie ma żadnych ról przed pierwszym żądaniem rejestracji.
            await using (var checkEmpty = pg.CreateDbContext())
            {
                (await checkEmpty.Roles.CountAsync()).Should().Be(0);
            }

            var registerResp = await client.PostAsJsonAsync("/api/auth/register", new
            {
                Email = "klient.etap19@example.test",
                Password = "BezpieczneHasloKlienta19!",
                FullName = "Katarzyna Wiśniewska",
                PhoneNumber = "+48 601 702 803",
                AcceptedTermsVersion = LegalDocumentVersions.Terms,
                AcknowledgedPrivacyVersion = LegalDocumentVersions.Privacy
            });

            registerResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var regJson = await registerResp.Content.ReadFromJsonAsync<JsonElement>();
            regJson.GetProperty("emailConfirmationRequired").GetBoolean().Should().BeTrue();

            using (var scope = appFactory.Services.CreateScope())
            {
                var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
                foreach (var expectedRole in new[] { RoleNames.SuperAdmin, RoleNames.Owner, RoleNames.Employee, RoleNames.Client })
                {
                    (await roleManager.RoleExistsAsync(expectedRole)).Should().BeTrue($"rola {expectedRole} musi istnieć po rejestracji");
                }

                var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var createdUser = await userManager.FindByEmailAsync("klient.etap19@example.test");
                createdUser.Should().NotBeNull();
                createdUser!.TenantId.Should().BeNull("publiczny klient marketplace jest kontem globalnym");
                (await userManager.IsInRoleAsync(createdUser, RoleNames.Client)).Should().BeTrue();

                var token = await userManager.GenerateEmailConfirmationTokenAsync(createdUser);
                (await userManager.ConfirmEmailAsync(createdUser, token)).Succeeded.Should().BeTrue();
            }

            await using (var verifyDb = pg.CreateDbContext())
            {
                verifyDb.EnableSystemCrossTenantAccess();
                var customer = await verifyDb.Customers.IgnoreQueryFilters()
                    .SingleOrDefaultAsync(c => c.Email == "klient.etap19@example.test");
                customer.Should().NotBeNull();
                customer!.TenantId.Should().Be(Guid.Empty);
                customer.FullName.Should().Be("Katarzyna Wiśniewska");
            }

            var loginResp = await client.PostAsJsonAsync("/api/auth/login", new
            {
                Email = "klient.etap19@example.test",
                Password = "BezpieczneHasloKlienta19!"
            });
            loginResp.StatusCode.Should().Be(HttpStatusCode.OK);

            var meResp = await client.GetAsync("/api/auth/me");
            meResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var meJson = await meResp.Content.ReadFromJsonAsync<JsonElement>();
            meJson.GetProperty("email").GetString().Should().Be("klient.etap19@example.test");
        }
        finally
        {
            try { Directory.Delete(tempStorageDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ApiExceptionHandling_ReturnsJsonProblemDetailsOnUnhandledApiException_WhileBrowserRoutesKeepHtmlErrorPage()
    {
        await pg.ResetDataAsync();
        var tempStorageDir = Path.Combine(Path.GetTempPath(), $"sr-etap19-err-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStorageDir);

        try
        {
            await using var appFactory = new Etap19WebAppFactory(pg.ConnectionString, tempStorageDir, addBoomEndpoints: true);
            using var client = appFactory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                BaseAddress = new Uri("https://localhost")
            });

            var apiResp = await client.GetAsync("/api/_etap19-boom");
            apiResp.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            var apiContentType = apiResp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            apiContentType.Should().Contain("json", "błędy /api/* muszą zwracać ProblemDetails JSON zamiast strony HTML /Error");
            apiContentType.Should().NotContain("html");

            var apiBody = await apiResp.Content.ReadAsStringAsync();
            apiBody.Should().NotContain("Tajny komunikat wewnętrzny SQL", "szczegóły wyjątku nie mogą wyciekać poza Development");
            using var parsedProblem = JsonDocument.Parse(apiBody);
            parsedProblem.RootElement.GetProperty("status").GetInt32().Should().Be(500);

            var pageResp = await client.GetAsync("/_etap19-page-boom");
            pageResp.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
            var pageContentType = pageResp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            pageContentType.Should().Contain("html");
        }
        finally
        {
            try { Directory.Delete(tempStorageDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PublicRentalSurvey_RejectsUnreturnedRentals_PersistsReviewForCompletedRental_AndExposesPublicReviewsApi()
    {
        await pg.ResetDataAsync();
        var tempStorageDir = Path.Combine(Path.GetTempPath(), $"sr-etap19-srv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempStorageDir);

        try
        {
            var tenantId = Guid.NewGuid();
            var customerId = Guid.NewGuid();
            var productId = Guid.NewGuid();
            var confirmedRentalId = Guid.NewGuid();
            var completedRentalId = Guid.NewGuid();
            var nowUtc = DateTime.UtcNow;

            await using (var seed = pg.CreateDbContext())
            {
                seed.EnableSystemCrossTenantAccess();
                seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Beskid Bike Wisła", IsDemo = false });
                seed.CompanyInfos.Add(new CompanyInfo
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    Name = "Beskid Bike Wisła",
                    City = "Wisła",
                    Voivodeship = "Śląskie",
                    CreatedAtUtc = nowUtc,
                    UpdatedAtUtc = nowUtc
                });
                seed.Customers.Add(new Customer
                {
                    Id = customerId,
                    TenantId = tenantId,
                    FullName = "Tomasz Kamiński",
                    Email = "tomasz@klient.example.test"
                });
                seed.Products.Add(new Product
                {
                    Id = productId,
                    TenantId = tenantId,
                    Name = "Rower Enduro Giant Reign",
                    Sku = "GIANT-REIGN-01",
                    Category = "Rower",
                    DailyPrice = 160m,
                    AvailableQuantity = 3,
                    Available = true,
                    IsActive = true
                });

                seed.Rentals.AddRange(
                    new Rental
                    {
                        Id = confirmedRentalId,
                        TenantId = tenantId,
                        CustomerId = customerId,
                        StartDateUtc = nowUtc.AddDays(1),
                        EndDateUtc = nowUtc.AddDays(3),
                        TotalAmount = 320m,
                        DepositAmount = 80m,
                        PaymentStatus = "DepositPaid",
                        Status = RentalStatus.Confirmed,
                        Items =
                        [
                            new RentalItem
                            {
                                Id = Guid.NewGuid(),
                                RentalId = confirmedRentalId,
                                ProductId = productId,
                                Quantity = 1,
                                PricePerDay = 160m,
                                Subtotal = 320m
                            }
                        ]
                    },
                    new Rental
                    {
                        Id = completedRentalId,
                        TenantId = tenantId,
                        CustomerId = customerId,
                        StartDateUtc = nowUtc.AddDays(-3),
                        EndDateUtc = nowUtc.AddDays(-1),
                        IssuedAtUtc = nowUtc.AddDays(-3),
                        ReturnedAtUtc = nowUtc.AddDays(-1),
                        TotalAmount = 320m,
                        PaidAmount = 320m,
                        DepositAmount = 80m,
                        PaymentStatus = "DepositRefunded",
                        Status = RentalStatus.Completed,
                        Items =
                        [
                            new RentalItem
                            {
                                Id = Guid.NewGuid(),
                                RentalId = completedRentalId,
                                ProductId = productId,
                                Quantity = 1,
                                PricePerDay = 160m,
                                Subtotal = 320m
                            }
                        ]
                    });

                await seed.SaveChangesAsync();
            }

            await using var appFactory = new Etap19WebAppFactory(pg.ConnectionString, tempStorageDir, addBoomEndpoints: false);
            var tokenService = appFactory.Services.GetRequiredService<IReviewSurveyTokenService>();
            var confirmedToken = tokenService.Generate(confirmedRentalId);
            var completedToken = tokenService.Generate(completedRentalId);

            await using (var bunit = new BunitContext())
            {
                bunit.JSInterop.Mode = JSRuntimeMode.Loose;
                bunit.Services.AddMudServices();
                bunit.Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(new RealPostgresDbContextFactory(pg));
                bunit.Services.AddSingleton(tokenService);
                bunit.Services.AddSingleton<Microsoft.Extensions.Logging.ILogger<RentalSurvey>>(NullLogger<RentalSurvey>.Instance);

                var nav = bunit.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();

                // 1. Niezwrócony wynajem (Confirmed) musi zostać odrzucony mimo ważnego kryptograficznie tokenu
                nav.NavigateTo($"/ankieta/{confirmedRentalId:D}?t={Uri.EscapeDataString(confirmedToken)}");
                var prematureCut = bunit.Render<RentalSurvey>(p => p
                    .Add(x => x.RentalId, confirmedRentalId));

                prematureCut.WaitForAssertion(() =>
                {
                    prematureCut.Markup.Should().Contain("Link wygasł lub jest nieprawidłowy");
                    prematureCut.Markup.Should().NotContain("Jak oceniasz wypożyczenie?");
                });

                // 2. Zakończony wynajem (Completed) otwiera formularz i trwale zapisuje opinię w PostgreSQL
                bunit.Render<MudPopoverProvider>();
                bunit.Render<MudSnackbarProvider>();
                nav.NavigateTo($"/ankieta/{completedRentalId:D}?t={Uri.EscapeDataString(completedToken)}");
                var validCut = bunit.Render<RentalSurvey>(p => p
                    .Add(x => x.RentalId, completedRentalId));

                validCut.WaitForAssertion(() =>
                {
                    validCut.Markup.Should().Contain("Jak oceniasz wypożyczenie?");
                    validCut.Markup.Should().Contain("Beskid Bike Wisła");
                });

                var submitButton = validCut.FindAll("button")
                    .Single(b => b.TextContent.Contains("Wystaw opinię", StringComparison.Ordinal));
                await validCut.InvokeAsync(() => submitButton.Click());
                validCut.WaitForAssertion(() => validCut.Markup.Should().Contain("Zaznacz gwiazdki przy jakości, cenie i obsłudze."));

                foreach (var row in validCut.FindComponents<RatingRow>())
                    await validCut.InvokeAsync(() => row.Instance.ValueChanged.InvokeAsync(8));
                await validCut.InvokeAsync(() => validCut.FindAll("button")
                    .Single(b => b.TextContent.Contains("Wystaw opinię", StringComparison.Ordinal)).Click());

                validCut.WaitForAssertion(() =>
                {
                    validCut.Markup.Should().Contain("Dziękujemy za opinię!");
                });
            }

            using var client = appFactory.CreateClient();
            var reviewsResp = await client.GetAsync($"/api/tenants/{tenantId:D}/reviews");
            reviewsResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var reviews = await reviewsResp.Content.ReadFromJsonAsync<List<RentalReviewDto>>();
            reviews.Should().NotBeNull();
            reviews.Should().ContainSingle(r => r.CustomerName == "Tomasz K." && r.QualityScore == 8);
        }
        finally
        {
            try { Directory.Delete(tempStorageDir, recursive: true); } catch { }
        }
    }

    private sealed class Etap19WebAppFactory(
        string connectionString,
        string storageRoot,
        bool addBoomEndpoints) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["Storage:Provider"] = "AppData",
                    ["Storage:RootPath"] = storageRoot,
                    ["Email:Smtp:Enabled"] = "false",
                    ["Sms:Provider"] = "Console",
                    ["BackgroundServices:Enabled"] = "false",
                    ["Jwt:SigningKey"] = "TestOnlySigningKeyForEtap19PostgresIntegrationSuite_Min32Bytes!",
                    ["Jwt:Issuer"] = "SportRental.Tests",
                    ["Jwt:Audience"] = "SportRental.Tests"
                });
            });

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IPaymentGateway>();
                services.AddSingleton<IPaymentGateway>(new NoOpPaymentGateway());

                if (addBoomEndpoints)
                {
                    services.AddSingleton<IStartupFilter>(new BoomEndpointsStartupFilter());
                }
            });
        }
    }

    private sealed class BoomEndpointsStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                next(app);
                app.Map("/api/_etap19-boom", branch => branch.Run(_ =>
                    throw new InvalidOperationException("Tajny komunikat wewnętrzny SQL")));
                app.Map("/_etap19-page-boom", branch => branch.Run(_ =>
                    throw new InvalidOperationException("Tajny komunikat wewnętrzny SQL")));
            };
        }
    }

    private sealed class RealPostgresDbContextFactory(PostgresFixture pg) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => pg.CreateUnscopedDbContext();
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(pg.CreateUnscopedDbContext());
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
