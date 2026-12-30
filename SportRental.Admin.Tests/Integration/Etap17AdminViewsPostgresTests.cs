using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using MudBlazor.Services;
using SportRental.Admin.Components.Pages.Admin;
using SportRental.Admin.Payments;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Sms;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;
using SportRental.Shared.Models;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

/// <summary>
/// Testy integracyjne Etapu 17 na prawdziwym PostgreSQL 17 + bUnit (zero mocków bazy/EF Core):
/// - <c>Schedule.razor</c>: widoczność globalnych klientów marketplace (<c>Customer.TenantId == Guid.Empty</c>) przez filtr EF Core,
///   odfiltrowanie anulowanych rezerwacji, rozbicie wielodniowego najmu na poszczególne dni kalendarzowe przy zachowaniu
///   zdeduplikowanych liczników KPI (<c>UniqueRentalCount</c>, <c>UniqueCustomerCount</c>, <c>UniqueItemCount</c>) oraz nawigacja miesięczna.
/// - <c>Payments.razor</c>: polskie etykiety metod rabatowych/voucherowych, oznaczenie dopłaty przez <c>MarkAsPaidDialog</c>
///   (<c>ExecuteUpdateAsync</c> na PostgreSQL + <c>DatabaseAuditLogger</c>) oraz automatyczna synchronizacja do <c>GoogleCalendarService</c>.
/// </summary>
[Collection("postgres")]
public sealed class Etap17AdminViewsPostgresTests(PostgresFixture pg)
{
    [Fact]
    public async Task ScheduleAndPaymentsViews_RenderMarketplaceCustomers_ExcludeCancelled_AndSyncGoogleCalendarOnMarkPaid()
    {
        await pg.ResetDataAsync();

        var tenantA = Guid.NewGuid();
        var otherTenant = Guid.NewGuid();
        var marketplaceCustomerId = Guid.NewGuid();
        var cancelledCustomerId = Guid.NewGuid();
        var otherTenantCustomerId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var otherProductId = Guid.NewGuid();
        var activeRentalId = Guid.NewGuid();
        var cancelledRentalId = Guid.NewGuid();
        var otherTenantRentalId = Guid.NewGuid();
        var staffActorId = Guid.NewGuid();

        var dp = DataProtectionProvider.Create("SportRental.Tests.Etap17.AdminViews");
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

        var todayLocal = PolishTimeZone.Today;
        var startUtc = PolishTimeZone.ToUtc(todayLocal.AddHours(10));
        var endUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(2).AddHours(18));

        await using (var seed = pg.CreateDbContext())
        {
            seed.EnableSystemCrossTenantAccess();
            seed.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Mazurska Przystań Sport", IsDemo = false },
                new Tenant { Id = otherTenant, Name = "Inna Wypożyczalnia Obca", IsDemo = false });

            seed.Customers.AddRange(
                new Customer
                {
                    Id = marketplaceCustomerId,
                    TenantId = Guid.Empty,
                    FullName = "Karolina Marketplace",
                    Email = "karolina.market@example.test",
                    PhoneNumber = "+48501222333",
                    TrustLevel = CustomerTrustLevel.Good
                },
                new Customer
                {
                    Id = cancelledCustomerId,
                    TenantId = tenantA,
                    FullName = "Anulowany Klient",
                    Email = "anulowany@example.test"
                },
                new Customer
                {
                    Id = otherTenantCustomerId,
                    TenantId = otherTenant,
                    FullName = "Obcy Klient Inny Tenant",
                    Email = "obcy@example.test"
                });

            seed.Products.AddRange(
                new Product
                {
                    Id = productId,
                    TenantId = tenantA,
                    Name = "Deska SUP Aqua Marina",
                    Sku = "SKU-SUP-AQUA",
                    Category = "Sporty wodne",
                    DailyPrice = 100m,
                    AvailableQuantity = 5,
                    IsActive = true,
                    Available = true
                },
                new Product
                {
                    Id = otherProductId,
                    TenantId = otherTenant,
                    Name = "Kajak Obcy",
                    Sku = "SKU-KAJAK-OBCY",
                    Category = "Sporty wodne",
                    DailyPrice = 90m,
                    AvailableQuantity = 2,
                    IsActive = true,
                    Available = true
                });

            seed.GoogleCalendarConfigs.Add(new GoogleCalendarConfig
            {
                Id = Guid.NewGuid(),
                TenantId = tenantA,
                CalendarId = "primary",
                RefreshToken = gcalService.ProtectRefreshToken(tenantA, "1//09-etap17-refresh-token"),
                ConnectedEmail = "recepcja@mazury.example.test",
                IsActive = true
            });

            seed.Rentals.AddRange(
                new Rental
                {
                    Id = activeRentalId,
                    TenantId = tenantA,
                    CustomerId = marketplaceCustomerId,
                    StartDateUtc = startUtc,
                    EndDateUtc = endUtc,
                    TotalAmount = 300m,
                    PaidAmount = 100m,
                    PaymentMethod = "Voucher",
                    PaymentStatus = "PartiallyPaid",
                    Status = RentalStatus.Pending,
                    CreatedAtUtc = DateTime.UtcNow
                },
                new Rental
                {
                    Id = cancelledRentalId,
                    TenantId = tenantA,
                    CustomerId = cancelledCustomerId,
                    StartDateUtc = startUtc,
                    EndDateUtc = endUtc,
                    TotalAmount = 150m,
                    PaidAmount = 0m,
                    PaymentStatus = "Cancelled",
                    Status = RentalStatus.Cancelled,
                    CreatedAtUtc = DateTime.UtcNow.AddMinutes(-5)
                },
                new Rental
                {
                    Id = otherTenantRentalId,
                    TenantId = otherTenant,
                    CustomerId = otherTenantCustomerId,
                    StartDateUtc = startUtc,
                    EndDateUtc = endUtc,
                    TotalAmount = 180m,
                    PaidAmount = 0m,
                    PaymentStatus = "Pending",
                    Status = RentalStatus.Confirmed,
                    CreatedAtUtc = DateTime.UtcNow
                });

            seed.RentalItems.AddRange(
                new RentalItem { Id = Guid.NewGuid(), RentalId = activeRentalId, ProductId = productId, Quantity = 2, PricePerDay = 50m, Subtotal = 300m },
                new RentalItem { Id = Guid.NewGuid(), RentalId = cancelledRentalId, ProductId = productId, Quantity = 1, PricePerDay = 50m, Subtotal = 150m },
                new RentalItem { Id = Guid.NewGuid(), RentalId = otherTenantRentalId, ProductId = otherProductId, Quantity = 1, PricePerDay = 90m, Subtotal = 180m });

            await seed.SaveChangesAsync();
        }

        var tenantProvider = new FixedTenantProvider(tenantA);
        var authProvider = new TestStaffAuthStateProvider(tenantA, staffActorId, "Anna Właścicielka", "Owner");
        var auditLogger = new DatabaseAuditLogger(
            factory,
            tenantProvider,
            httpContextAccessor: null!,
            userManager: null!,
            NullLogger<DatabaseAuditLogger>.Instance);
        var notificationSvc = new SportRental.Admin.Hubs.RentalNotificationService(
            hubContext: null!,
            NullLogger<SportRental.Admin.Hubs.RentalNotificationService>.Instance);
        var lifecycle = new RentalLifecycleService(
            factory,
            new NoOpPaymentGateway(),
            new CustomerTrustCalculator(factory),
            auditLogger,
            notificationSvc,
            NullLogger<RentalLifecycleService>.Instance,
            gcalService);

        BunitContext CreateConfiguredContext()
        {
            var c = new BunitContext();
            c.JSInterop.Mode = JSRuntimeMode.Loose;
            c.Services.AddMudServices();
            MudExtensions.Services.ExtensionServiceCollectionExtensions.AddMudExtensions(c.Services);
            SportRental.Shared.Localization.PolishMudLocalizationExtensions.AddPolishMudLocalization(c.Services);
            c.Services.AddLocalization();
            c.Services.AddAuthorizationCore();
            c.Services.AddSingleton(TimeProvider.System);
            c.Services.AddSingleton<IDbContextFactory<ApplicationDbContext>>(factory);
            c.Services.AddSingleton<ITenantProvider>(tenantProvider);
            c.Services.AddSingleton<AuthenticationStateProvider>(authProvider);
            c.Services.AddSingleton<IAuditLogger>(auditLogger);
            c.Services.AddSingleton<IRentalLifecycleService>(lifecycle);
            c.Services.AddSingleton<ISmsSender>(new ConsoleSmsSender());
            c.Services.AddSingleton<IGoogleCalendarService>(gcalService);
            c.Services.AddSingleton<SportRental.Admin.Services.Calendar.IIcalCalendarFeedService>(
                new SportRental.Admin.Services.Calendar.IcalCalendarFeedService(factory, dp, auditLogger));
            c.SetRendererInfo(new RendererInfo("Server", true));
            return c;
        }

        // 1a. Schedule.razor (widok mobilny): wyświetla pełne imię i nazwisko klienta marketplace (zamiast GUID),
        //     odrzuca anulowany najem i obcego tenanta oraz pokazuje zdeduplikowane chipy (1 rezerwacja / 3 dni / 1 klient).
        await using var scheduleCtx = CreateConfiguredContext();
        var scheduleCut = RenderWithMudAndAuth<Schedule>(scheduleCtx);

        scheduleCut.WaitForAssertion(() =>
        {
            var html = scheduleCut.Markup;
            html.Should().Contain("Karolina Marketplace");
            html.Should().NotContain(marketplaceCustomerId.ToString(), "klient marketplace nie może wyświetlać surowego GUID");
            html.Should().NotContain("Anulowany Klient", "anulowane rezerwacje nie mogą zaśmiecać kalendarza");
            html.Should().NotContain("Obcy Klient Inny Tenant", "izolacja tenantów musi wykluczać inne wypożyczalnie");

            var mobileChips = scheduleCut.FindAll(".mud-chip-content")
                .Select(c => c.TextContent.Trim())
                .ToList();
            mobileChips.Should().Contain("Rezerwacje: 1");
            mobileChips.Should().Contain("Dni z rezerwacjami: 3");
            mobileChips.Should().Contain("Klienci: 1");
            scheduleCut.FindAll("a.rs-scheduled-rental").Should().HaveCount(3)
                .And.OnlyContain(link => link.GetAttribute("href") == $"/admin/rentals?focus={activeRentalId}");
        }, TimeSpan.FromSeconds(5));

        // 1b. Schedule.razor (przełączenie na widok desktopowy Lg): weryfikuje 4 karty KPI i widok miesięczny + ShiftRange.
        var bpProvider = scheduleCut.FindComponent<MudBreakpointProvider>();
        await scheduleCut.InvokeAsync(() => bpProvider.Instance.OnBreakpointChanged.InvokeAsync(Breakpoint.Lg));

        scheduleCut.WaitForAssertion(() =>
        {
            var kpiTexts = scheduleCut.FindAll(".mud-card-content.text-center")
                .Select(e => string.Join(" ", e.TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
                .ToList();
            kpiTexts.Should().Contain("1 Łączne rezerwacje");
            kpiTexts.Should().Contain("3 Dni z rezerwacjami");
            kpiTexts.Should().Contain("1 Różni klienci");
            kpiTexts.Should().Contain("2 Łącznie przedmiotów");
        }, TimeSpan.FromSeconds(5));

        var monthBtn = scheduleCut.FindAll("button").First(b => b.TextContent.Contains("Miesiąc", StringComparison.Ordinal));
        await monthBtn.ClickAsync(new MouseEventArgs());

        scheduleCut.WaitForAssertion(() =>
        {
            scheduleCut.FindAll(".rs-month-cell-count").Should().HaveCountGreaterThanOrEqualTo(1);
        }, TimeSpan.FromSeconds(5));

        var nextPeriodBtn = scheduleCut.Find("button[aria-label='Następny okres']");
        await nextPeriodBtn.ClickAsync(new MouseEventArgs());
        var prevPeriodBtn = scheduleCut.Find("button[aria-label='Poprzedni okres']");
        await prevPeriodBtn.ClickAsync(new MouseEventArgs());

        scheduleCut.WaitForAssertion(() =>
        {
            scheduleCut.FindAll(".rs-month-cell-count").Should().HaveCountGreaterThanOrEqualTo(1);
        }, TimeSpan.FromSeconds(5));

        var plannerBtn = scheduleCut.Find("[data-testid='schedule-view-planner']");
        await plannerBtn.ClickAsync(new MouseEventArgs());

        scheduleCut.WaitForAssertion(() =>
        {
            var plannerHtml = scheduleCut.Find("[data-testid='schedule-planner-surface']").InnerHtml;
            plannerHtml.Should().Contain("Karolina Marketplace");
            plannerHtml.Should().NotContain("Anulowany Klient");
            plannerHtml.Should().NotContain("Obcy Klient Inny Tenant");
        }, TimeSpan.FromSeconds(5));

        // 2. Payments.razor: prezentuje polską etykietę "Voucher podarunkowy", otwiera MarkAsPaidDialog,
        //    zapisuje dopłatę w PostgreSQL (ExecuteUpdateAsync + AuditLog) i synchronizuje wydarzenie w Google Calendar.
        await using var paymentsCtx = CreateConfiguredContext();
        var paymentsCut = RenderWithMudAndAuth<SportRental.Admin.Components.Pages.Admin.Payments>(paymentsCtx);

        paymentsCut.WaitForAssertion(() =>
        {
            var html = paymentsCut.Markup;
            html.Should().Contain("Karolina Marketplace");
            html.Should().Contain("Voucher podarunkowy");
            html.Should().NotContain("Obcy Klient Inny Tenant");
        }, TimeSpan.FromSeconds(5));

        var markPaidButton = paymentsCut.Find("button[aria-label='Oznacz jako opłacone']");
        await markPaidButton.ClickAsync(new MouseEventArgs());

        paymentsCut.WaitForAssertion(() =>
        {
            paymentsCut.Markup.Should().Contain("Oznacz płatność jako opłaconą");
        }, TimeSpan.FromSeconds(5));

        var confirmBtn = paymentsCut.FindAll("button")
            .Single(b => b.TextContent.Contains("Zatwierdź płatność", StringComparison.Ordinal));
        await confirmBtn.ClickAsync(new MouseEventArgs());

        paymentsCut.WaitForAssertion(() =>
        {
            calendarHandler.CalendarRequests.Should().ContainSingle();
            paymentsCut.Markup.Should().Contain("Gotówka");
        }, TimeSpan.FromSeconds(5));

        var gcalPost = calendarHandler.CalendarRequests.Single();
        gcalPost.Method.Should().Be(HttpMethod.Post);
        using (var doc = JsonDocument.Parse(gcalPost.Body))
        {
            doc.RootElement.GetProperty("summary").GetString().Should().Contain("Karolina Marketplace");
            var desc = doc.RootElement.GetProperty("description").GetString() ?? string.Empty;
            desc.Should().Contain("2× Deska SUP Aqua Marina");
            desc.Should().Contain("Status: Confirmed");
        }

        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.RequireTenant(tenantA);
            var updatedRental = await verifyDb.Rentals.SingleAsync(r => r.Id == activeRentalId);
            updatedRental.Status.Should().Be(RentalStatus.Confirmed);
            updatedRental.PaymentStatus.Should().Be("Paid");
            updatedRental.PaidAmount.Should().Be(300m);
            updatedRental.PaymentMethod.Should().Be("Cash");
            updatedRental.PaidAtUtc.Should().NotBeNull();

            var auditEntry = await verifyDb.AuditLogs
                .SingleOrDefaultAsync(a => a.Action == "PaymentMarkedPaid" && a.EntityId == activeRentalId);
            auditEntry.Should().NotBeNull();
            auditEntry!.UserGuid.Should().Be(staffActorId);

            var gcalEvent = await verifyDb.GoogleCalendarEvents
                .SingleOrDefaultAsync(e => e.RentalId == activeRentalId);
            gcalEvent.Should().NotBeNull();
            gcalEvent!.EventId.Should().Be("gcal-evt-1");
        }
    }

    private static IRenderedComponent<IComponent> RenderWithMudAndAuth<TComponent>(BunitContext ctx)
        where TComponent : IComponent
    {
        return ctx.Render(builder =>
        {
            builder.OpenComponent<MudThemeProvider>(0);
            builder.CloseComponent();
            builder.OpenComponent<MudPopoverProvider>(1);
            builder.CloseComponent();
            builder.OpenComponent<MudDialogProvider>(2);
            builder.CloseComponent();
            builder.OpenComponent<MudSnackbarProvider>(3);
            builder.CloseComponent();
            builder.OpenComponent<CascadingAuthenticationState>(4);
            builder.AddAttribute(5, "ChildContent", (RenderFragment)(childBuilder =>
            {
                childBuilder.OpenComponent<TComponent>(0);
                childBuilder.CloseComponent();
            }));
            builder.CloseComponent();
        });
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

    private sealed class TestStaffAuthStateProvider(Guid tenantId, Guid userId, string userName, string role)
        : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
        {
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                new Claim(ClaimTypes.Name, userName),
                new Claim(ClaimTypes.Role, role),
                new Claim("tenant-id", tenantId.ToString())
            };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
            return Task.FromResult(new AuthenticationState(principal));
        }
    }

    private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed record RecordedCalendarRequest(HttpMethod Method, string Url, string Body);

    private sealed class RecordingGoogleCalendarHandler : HttpMessageHandler
    {
        private int _nextEventSeq;
        public List<RecordedCalendarRequest> CalendarRequests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? string.Empty;
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;

            if (url.StartsWith("https://oauth2.googleapis.com/token", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"access_token":"ya29.etap17.token","expires_in":3600}""", Encoding.UTF8, "application/json")
                };
            }

            if (url.StartsWith("https://www.googleapis.com/calendar/v3/", StringComparison.Ordinal))
            {
                CalendarRequests.Add(new RecordedCalendarRequest(request.Method, url, body));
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
