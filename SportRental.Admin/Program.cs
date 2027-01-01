using SportRental.Admin.Components;
using SportRental.Admin.Components.Account;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MudBlazor.Services;
using SportRental.Infrastructure.Tenancy;
using SportRental.Admin.Api;
using SportRental.Admin.Services.Auth;
using SportRental.Admin.Services.Contracts;
using SportRental.Admin.Services.Sms;
using SportRental.Admin.Services.Storage;
using SportRental.Admin.Services.UI;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Microsoft.OpenApi.Models;
using SportRental.Admin.Services.Holds;
using SportRental.Admin.Services.Identity;
using SportRental.Admin.Routing;
using SportRental.Shared.Identity;
using SportRental.Admin.Data;
using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Azure.Extensions.AspNetCore.Configuration.Secrets;
using Blazored.LocalStorage;
using System.Security.Claims;
using System.Security.Cryptography;
using Kombajn.AI;
using Kombajn.AspNetCore;
using Kombajn.Blazor;
using Kombajn.EntityFrameworkCore;
using SportRental.Admin.Services.Ai;

var builder = WebApplication.CreateBuilder(args);

// Azure Key Vault Configuration
// Automatically uses: az login (local), Managed Identity (Azure), Visual Studio, Environment Variables.
// W środowisku Production błąd ładowania jawnie skonfigurowanego Key Vault przerywa start (fail-closed),
// aby aplikacja nie uruchomiła się po cichu bez sekretów płatności/SMTP/SMS/JWT.
Program.ConfigureKeyVault(builder.Configuration, builder.Services, builder.Environment);

// Test hosts must never use real outbound providers, even when Key Vault is available.
// Loopback SMTP (127.0.0.1 / ::1 / localhost) remains allowed when explicitly enabled for Kombajn's isolated mail = "sink".
if (builder.Environment.IsEnvironment("Testing"))
{
    builder.WebHost.UseStaticWebAssets();
    var smtpEnabled = builder.Configuration.GetValue<bool?>("Email:Smtp:Enabled") ?? false;
    var smtpHost = builder.Configuration["Email:Smtp:Host"]?.Trim();
    var isLoopbackSmtp = string.Equals(smtpHost, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(smtpHost, "::1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(smtpHost, "localhost", StringComparison.OrdinalIgnoreCase);
    if (!smtpEnabled || !isLoopbackSmtp)
    {
        builder.Configuration["Email:Smtp:Enabled"] = "false";
    }
    else if (!(builder.Configuration.GetValue<bool?>("Email:Smtp:UseSsl") ?? false))
    {
        builder.Configuration["Email:Smtp:Username"] = string.Empty;
        builder.Configuration["Email:Smtp:Password"] = string.Empty;
    }

    builder.Configuration["Sms:Provider"] = "Console";
    builder.Configuration["BackgroundServices:Enabled"] = "false";
    builder.Configuration["Kombajn:Blazor:ReadyMarker"] = "true";
}

// Add Kombajn core + Razor Components + Kombajn Blazor & AI + EF error store.
builder.AddKombajn(options =>
{
    options.ServiceName = "sportrental";
    options.HealthDataSource = sp => sp.GetRequiredService<SportRentalNpgsqlDataSourceHolder>().DataSource;
    options.Qa.DatabaseSource = sp => sp.GetRequiredService<SportRentalNpgsqlDataSourceHolder>().DataSource;
    options.Qa.ScreenAssemblies.Add(typeof(SportRental.Client._Imports).Assembly);
    options.AdditionalActivitySources.Add("Ziarno");
});

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddInteractiveWebAssemblyComponents()
    .RegisterPersistentService<SportRental.Client.Services.ScreenHint>(Microsoft.AspNetCore.Components.Web.RenderMode.InteractiveAuto);

builder.AddKombajnBlazor();
builder.AddKombajnAi();
builder.Services.AddKombajnErrorStore<ApplicationDbContext>();

// Configure SignalR for large file uploads
builder.Services.Configure<Microsoft.AspNetCore.SignalR.HubOptions>(options =>
{
    options.MaximumReceiveMessageSize = 10 * 1024 * 1024; // 10MB (default is 32KB)
    options.ClientTimeoutInterval = TimeSpan.FromMinutes(2);
    options.HandshakeTimeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddMudServices(cfg => cfg.PopoverOptions.ThrowOnDuplicateProvider = false);
MudExtensions.Services.ExtensionServiceCollectionExtensions.AddMudExtensions(builder.Services);
SportRental.Shared.Localization.PolishMudLocalizationExtensions.AddPolishMudLocalization(builder.Services);
builder.Services.AddLocalization();
builder.Services.AddControllers();

// Configure CORS for standalone local WASM Client development only.
// Production serves the unified Blazor Web App same-origin and must never trust http://localhost with credentials.
builder.Services.AddCors(options =>
{
    if (builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing"))
    {
        options.AddDefaultPolicy(policy =>
        {
            policy.WithOrigins(
                "http://localhost:5002",   // WASM client dev
                "http://localhost:5014",
                "https://localhost:7083",
                "http://localhost:5015"    // dodatkowy lokalny port
            )
            .AllowAnyMethod()
            .AllowAnyHeader()
            .AllowCredentials();
        });
    }
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(Program.ConfigureSwaggerGen);
builder.Services.AddProblemDetails();

// Reverse proxy na Azure App Service Linux (FrontEnd terminuje TLS i przekazuje X-Forwarded-For / X-Forwarded-Proto
// po sieci prywatnej / link-local 169.254.0.0/16). Bez tego RemoteIpAddress jest identyczny dla wszystkich klientów
// (globalny 429 w rate limiterze "auth"/"api"), a schemat żądania widoczny jako http:// psuje OAuth i HttpsRedirection.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 2;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    options.KnownProxies.Add(IPAddress.Loopback);
    options.KnownProxies.Add(IPAddress.IPv6Loopback);
    options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("10.0.0.0"), 8));
    options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("172.16.0.0"), 12));
    options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("192.168.0.0"), 16));
    options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("169.254.0.0"), 16));
    options.KnownIPNetworks.Add(new System.Net.IPNetwork(IPAddress.Parse("fc00::"), 7));
});
builder.Services.AddHealthChecks()
    .AddCheck<SportRental.Admin.Health.DbHealthCheck>("db")
    .AddCheck<SportRental.Admin.Health.ProductionReadinessHealthCheck>("production-readiness");
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        var retryAfterSeconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
            ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
            : 60;
        context.HttpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);

        if (context.HttpContext.Response.HasStarted)
            return;

        const string message = "Zbyt wiele prób. Spróbuj ponownie za chwilę.";
        if (context.HttpContext.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) ||
            context.HttpContext.Request.Headers.Accept.Any(a => a is not null && a.Contains("application/json", StringComparison.OrdinalIgnoreCase)))
        {
            context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
            await context.HttpContext.Response.WriteAsJsonAsync(new { error = message, retryAfterSeconds }, cancellationToken);
        }
        else
        {
            context.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
            await context.HttpContext.Response.WriteAsync(message, cancellationToken);
        }
    };
    options.AddPolicy("api", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 300,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            }));

    // SEC-006: stricter limit for credential endpoints (login/register/guest-session)
    // 5 req/min/IP — brute force defense.
    options.AddPolicy("auth", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            }));

    // Odświeżenie istniejącej sesji, odczyt /auth/me, wylogowanie i jawny hand-off Admin -> Client nie
    // weryfikują hasła, więc nie mogą współdzielić budżetu 5/min z endpointami credentiali ani budżetu IP katalogu.
    options.AddPolicy("session", context =>
    {
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var partitionKey = !string.IsNullOrWhiteSpace(userId)
            ? $"user:{userId}"
            : $"ip:{context.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}";

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });

    // Osobny budżet zapytań do asystenta AI / sesji głosowych per zalogowany pracownik/właściciel.
    options.AddPolicy("ai", context =>
    {
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var partitionKey = !string.IsNullOrWhiteSpace(userId)
            ? $"ai-user:{userId}"
            : $"ai-ip:{context.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}";

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });

    // Limitowanie żądań POST na stronach odzyskiwania konta i 2FA (Static SSR Identity).
    options.AddPolicy("account-recovery", context =>
    {
        if (!HttpMethods.IsPost(context.Request.Method))
            return RateLimitPartition.GetNoLimiter("ssr-get");

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"acct-rec:{context.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });

    // Limitowanie żądań POST na /Account/Login per IP (uzupełnia blokadę konta 5 prób / 15 min).
    options.AddPolicy("account-login", context =>
    {
        if (!HttpMethods.IsPost(context.Request.Method))
            return RateLimitPartition.GetNoLimiter("ssr-get");

        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"acct-login:{context.Connection.RemoteIpAddress?.ToString() ?? "anonymous"}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

// Persist DataProtection keys, żeby antiforgery cookies + Identity cookies + zaszyfrowane tokeny OAuth
// przeżywały restart. W środowisku Production brak zapisywalnego katalogu kluczy przerywa start (fail-closed),
// aby uniknąć cichego fallbacku do ulotnych kluczy in-memory.
Program.ConfigureDataProtection(builder.Services, builder.Configuration, builder.Environment);

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityUserAccessor>();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ITenantProvider, SportRental.Admin.Services.Tenancy.BlazorTenantProvider>();
builder.Services.AddScoped<IContractGenerator, RentalContractGenerator>();
builder.Services.AddSingleton<IContractAccessLinkService, ContractAccessLinkService>();
builder.Services.AddHttpClient();

// Unified Blazor Web App DI parity for SportRental.Client components (Static SSR, InteractiveAuto Prerender & Server phase)
builder.Services.AddBlazoredLocalStorage();
builder.Services.AddScoped<SportRental.Admin.Services.ClientHosting.ServerClientHttpHandler>();
builder.Services.AddScoped<HttpClient>(sp =>
    new HttpClient(sp.GetRequiredService<SportRental.Admin.Services.ClientHosting.ServerClientHttpHandler>(), disposeHandler: false)
    {
        BaseAddress = new Uri("https://rentspot.local/")
    });
builder.Services.AddScoped<SportRental.Shared.Services.IApiService>(sp =>
{
    var svc = new SportRental.Shared.Services.ApiService(sp.GetRequiredService<HttpClient>());
    svc.SetBaseUrl(string.Empty);
    return svc;
});
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddScoped<SportRental.Shared.Services.ICartService, SportRental.Shared.Services.CartService>();
builder.Services.AddScoped<SportRental.Shared.Services.IGoodsApi, SportRental.Shared.Services.GoodsApi>();
builder.Services.AddScoped<SportRental.Shared.Services.IGoodsCart, SportRental.Shared.Services.GoodsCart>();
builder.Services.AddScoped<SportRental.Client.Services.ICustomerSessionService, SportRental.Client.Services.CustomerSessionService>();
builder.Services.AddScoped<SportRental.Client.Services.TenantService>();
builder.Services.AddScoped<SportRental.Client.Services.AuthService>();
builder.Services.AddScoped<SportRental.Client.Services.ClientThemeService>();
builder.Services.AddScoped(sp =>
{
    var headers = sp.GetRequiredService<IHttpContextAccessor>().HttpContext?.Request.Headers;
    return new SportRental.Client.Services.ScreenHint
    {
        Phone = SportRental.Client.Services.ScreenHint.IsPhone(headers?["Sec-CH-UA-Mobile"], headers?.UserAgent)
    };
});

// SerwerSMS.pl Configuration - integracja z SerwerSMS.pl
// Dokumentacja: https://dev.serwersms.pl/https-api-v2/wprowadzenie
// Panel: Ustawienia interfejsów → HTTP API → Użytkownicy API
builder.Services.Configure<SmsRoutingSettings>(builder.Configuration.GetSection(SmsRoutingSettings.SectionName));
builder.Services.Configure<SerwerSmsSettings>(builder.Configuration.GetSection(SerwerSmsSettings.SectionName));
builder.Services.Configure<SmsApiSettings>(builder.Configuration.GetSection(SmsApiSettings.SectionName));
builder.Services.AddHttpClient("SerwerSms");
builder.Services.AddSingleton<SmsApiSender>();
builder.Services.AddSingleton<SerwerSmsSender>();
builder.Services.AddSingleton<ConsoleSmsSender>();
builder.Services.AddSingleton<SmsSenderRouter>();
// Decorator: w demo loguje "DEMO SANDBOX" zamiast słać realny SMS. Scoped bo IDemoGuard jest scoped.
builder.Services.AddScoped<ISmsSender>(sp => new SportRental.Admin.Services.Demo.DemoAwareSmsSender(
    sp.GetRequiredService<SmsSenderRouter>(),
    sp.GetRequiredService<SportRental.Admin.Services.Demo.IDemoGuard>(),
    sp.GetRequiredService<ILogger<SportRental.Admin.Services.Demo.DemoAwareSmsSender>>()));
// Rejestracja scoped jest bezefektowa, gdy endpointy legacy pozostają wyłączone; dzięki temu późna
// konfiguracja (Key Vault / ConfigureAppConfiguration) włączająca flagę nie powoduje błędu inferencji body.
#pragma warning disable CS0618
builder.Services.AddScoped<ISmsConfirmationService, SmsConfirmationService>();
#pragma warning restore CS0618
builder.Services.AddScoped<SportRental.Admin.Services.IRentalConfirmationService, SportRental.Admin.Services.RentalConfirmationService>();
builder.Services.AddSingleton<SportRental.Admin.Services.IReviewSurveyTokenService, SportRental.Admin.Services.ReviewSurveyTokenService>();
builder.Services.AddScoped<SportRental.Admin.Services.ICustomerTrustCalculator, SportRental.Admin.Services.CustomerTrustCalculator>();

// === Floating chat (asystent AI) ===
// Sekrety idą przez Key Vault (KeyVault:Url w appsettings.json). Lokalnie fallback przez
// dotnet user-secrets — appsettings.Development.json/repo NIE zawiera sekretów (repo public).
// Zapisz lokalnie:
//   dotnet user-secrets set "OpenAI:Endpoint" "https://<your-foundry-resource>.cognitiveservices.azure.com/"
//   dotnet user-secrets set "OpenAI:ApiKey" "..."
//   dotnet user-secrets set "OpenAI:TextDeployment" "gpt-6.1-sol-eu"
// Integracja jest opcjonalna: brak konfiguracji wyłącza elementy AI, ale nie może
// przerwać obwodu Blazor na stronach niezwiązanych z asystentem.
builder.Services.AddSportRentalZiarno(builder.Configuration);
builder.Services.AddSingleton<Ziarno.ILlmUsageSink, KombajnAiUsageBridge>();
builder.Services.AddScoped<SportRental.Admin.Services.Chat.FloatingChatService>();
builder.Services.AddScoped<SportRental.Admin.Services.Chat.FeedbackService>();
builder.Services.AddScoped<SportRental.Admin.Services.Chat.ReadToolService>();
builder.Services.AddScoped<SportRental.Admin.Services.Chat.WriteToolService>();
builder.Services.AddScoped<SportRental.Admin.Services.Chat.GoodsTools>();
builder.Services.AddScoped<SportRental.Admin.Services.Chat.VisibilityTools>();
builder.Services.AddScoped<SportRental.Admin.Services.Ai.AiChanges>();
builder.Services.AddScoped<SportRental.Admin.Services.Ai.GoodsReader>();
builder.Services.AddScoped<SportRental.Admin.Services.Ai.GearTexts>();
builder.Services.AddScoped<SportRental.Admin.Services.Ai.ShopAds>();
builder.Services.AddHttpClient<SportRental.Admin.Services.Ai.RecordingTranscriber>(http => http.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddScoped<SportRental.Admin.Services.Chat.ChatPersistenceService>();
builder.Services.AddScoped<SportRental.Admin.Services.Chat.ChatSettingsService>();
builder.Services.AddScoped<SportRental.Admin.Services.Rentals.IRentalLifecycleService, SportRental.Admin.Services.Rentals.RentalLifecycleService>();
builder.Services.AddScoped<SportRental.Admin.Services.Employees.IEmployeeOffboardingService, SportRental.Admin.Services.Employees.EmployeeOffboardingService>();
builder.Services.AddScoped<SportRental.Admin.Payments.CheckoutFinalizationService>();
builder.Services.AddScoped<SportRental.Admin.Services.Sales.SaleOrders>();
builder.Services.AddScoped<SportRental.Admin.Services.Sales.SaleMail>();
builder.Services.AddScoped<SportRental.Admin.Services.Rentals.BookingMail>();
builder.Services.AddScoped<SportRental.Admin.Services.Rentals.ReturnThanks>();
builder.Services.AddScoped<SportRental.Admin.Services.Rentals.PaymentDesk>();
builder.Services.AddScoped<SportRental.Admin.Services.Sales.SaleProducts>();
builder.Services.AddScoped<SportRental.Admin.Services.IBusinessHoursService, SportRental.Admin.Services.BusinessHoursService>();
builder.Services.AddScoped<SportRental.Admin.Services.IPriceCalculator, SportRental.Admin.Services.PriceCalculator>();
builder.Services.AddScoped<SportRental.Admin.Services.IInvoiceService, SportRental.Admin.Services.InvoiceService>();
builder.Services.AddScoped<SportRental.Admin.Services.Invoices.IKsefInvoiceExportService, SportRental.Admin.Services.Invoices.KsefInvoiceExportService>();
builder.Services.AddHttpClient(SportRental.Admin.Services.Invoices.Ksef.KsefV2ApiClient.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    AutomaticDecompression = DecompressionMethods.All
});
builder.Services.AddSingleton<SportRental.Admin.Services.Invoices.Ksef.IKsefV2ApiClient, SportRental.Admin.Services.Invoices.Ksef.KsefV2ApiClient>();
builder.Services.AddScoped<SportRental.Admin.Services.Invoices.Ksef.IKsefSubmissionService, SportRental.Admin.Services.Invoices.Ksef.KsefSubmissionService>();
builder.Services.AddScoped<SportRental.Admin.Services.Calendar.IIcalCalendarFeedService, SportRental.Admin.Services.Calendar.IcalCalendarFeedService>();
builder.Services.AddScoped<SportRental.Admin.Services.IDiscountService, SportRental.Admin.Services.DiscountService>();
builder.Services.AddScoped<SportRental.Admin.Services.IVoucherService, SportRental.Admin.Services.VoucherService>();
builder.Services.AddScoped<SportRental.Admin.Services.IGoogleCalendarService, SportRental.Admin.Services.GoogleCalendarService>();
builder.Services.AddScoped<SportRental.Admin.Services.Visibility.PublicShops>();
builder.Services.AddScoped<SportRental.Admin.Services.Visibility.PageSummaries>();
// Publiczny serwer MCP pod /mcp: asystenci AI szukają w nim sprzętu i towarów. Bez stanu, więc działa na wielu instancjach.
builder.Services.AddMcpServer(options =>
{
    options.ServerInfo = new() { Name = "rentspot", Title = "RentSpot", Version = "1.0.0" };
    options.ServerInstructions = SportRental.Admin.Services.Visibility.AssistantTools.Instructions;
}).WithHttpTransport().WithTools<SportRental.Admin.Services.Visibility.AssistantTools>()
    .WithRequestFilters(filters => filters.AddCallToolFilter(SportRental.Admin.Services.Visibility.AssistantMistakes.Answer));
builder.Services.AddScoped<SportRental.Admin.Services.Visibility.ShopVisibility>();
builder.Services.AddSingleton<SportRental.Admin.Services.Visibility.SearchVisits>();
builder.Services.AddScoped<SportRental.Admin.Data.DemoTenantSeeder>();
builder.Services.AddScoped<SportRental.Admin.Services.Dashboard.DashboardMetricsService>();
builder.Services.AddScoped<SportRental.Admin.Services.Dashboard.ShopSetup>();
builder.Services.AddScoped<SportRental.Admin.Services.Reports.TenantReportsService>();
builder.Services.AddScoped<SportRental.Admin.Services.Search.SearchService>();
builder.Services.AddScoped<SportRental.Admin.Services.Ai.IProductAiAssistant, SportRental.Admin.Services.Ai.ProductAiAssistant>();
builder.Services.AddScoped<SportRental.Admin.Services.Demo.IDemoGuard, SportRental.Admin.Services.Demo.DemoGuard>();
builder.Services.AddScoped<SportRental.Admin.Services.Chat.OpenAiChatService>();
builder.Services.AddScoped<SportRental.Admin.Services.Chat.ChatToolHandler>();

// SignalR Hub for real-time rental notifications
builder.Services.AddSingleton<SportRental.Admin.Hubs.IRentalNotificationService, SportRental.Admin.Hubs.RentalNotificationService>();

// Wewnętrzny blob: domyślnie App_Data (+ mapowanie StaticFiles), alternatywnie wwwroot
builder.Services.AddSingleton<IFileStorage>(sp =>
    Program.CreateFileStorage(
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<IWebHostEnvironment>(),
        sp));

// NXRE QA #4: per-device theme — Scoped zamiast Singleton (Singleton = wszyscy userzy współdzielili stan!)
builder.Services.AddScoped<ThemeService>();
builder.Services.AddSingleton<ImageVariantService>();

builder.Services.AddSingleton(new RegistrationFeatureFlags
{
    AllowOwnerSelfRegistration = builder.Configuration.GetValue<bool?>("Features:AllowOwnerSelfRegistration") ?? true
});

// Background jobs can be disabled for local smoke tests against a shared database.
// Production behavior stays enabled by default.
if (builder.Configuration.GetValue("BackgroundServices:Enabled", true) && !KombajnQa.IsActive(builder))
{
    builder.Services.AddHostedService<SportRental.Admin.Services.Demo.DemoTenantCleanupService>();
    builder.Services.AddHostedService<SportRental.Admin.Services.Email.RentalReminderService>();
    builder.Services.AddHostedService<SportRental.Admin.Services.Email.ReviewRequestService>();
    builder.Services.AddHostedService<ExpiredHoldsCleaner>();
    builder.Services.AddHostedService<SportRental.Admin.Services.Sales.SaleUpkeep>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<SportRental.Admin.Services.Visibility.SearchVisits>());
    builder.Services.AddHostedService<SportRental.Admin.Services.Visibility.SearchAnnouncer>();
    builder.Services.AddHostedService<SportRental.Admin.Services.Invoices.Ksef.KsefStatusPollingService>();
}

// JWT Bearer for WASM / cross-origin API clients (sits alongside Identity cookies for Blazor Server).
var jwtSection = builder.Configuration.GetSection(JwtOptions.SectionName);
builder.Services.Configure<JwtOptions>(jwtSection);
var jwtSigningKey = jwtSection["SigningKey"];
if (string.IsNullOrWhiteSpace(jwtSigningKey) &&
    (builder.Environment.IsDevelopment() || builder.Environment.IsEnvironment("Testing")))
{
    // Testing też dostaje fake key — WebApplicationFactory<Program> w testach integracyjnych
    // bootstrapuje Program.cs i bez tego pada InvalidOperationException przed CreateClient.
    jwtSigningKey = "dev-only-signing-key-do-not-use-in-production-change-in-keyvault-aaaaaaaa";
    jwtSection["SigningKey"] = jwtSigningKey;
}
if (string.IsNullOrWhiteSpace(jwtSigningKey))
{
    throw new InvalidOperationException("Jwt:SigningKey is required in production. Configure it in Azure Key Vault as 'Jwt--SigningKey'.");
}
builder.Services.AddScoped<JwtTokenService>();
builder.Services.AddScoped<CustomerIdentityService>();
builder.Services.AddScoped<ExternalLoginProvisioningService>();
builder.Services.AddScoped<AccidentalOwnerPromotionRepair>();

var authBuilder = builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = "SmartDefaultAuth";
        options.DefaultAuthenticateScheme = "SmartDefaultAuth";
        options.DefaultChallengeScheme = IdentityConstants.ApplicationScheme;
        options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
    })
    .AddPolicyScheme("SmartDefaultAuth", displayName: null, options =>
    {
        options.ForwardDefaultSelector = ctx =>
        {
            if (ctx.Request.Cookies.ContainsKey(".AspNetCore.Identity.Application"))
                return IdentityConstants.ApplicationScheme;

            var authHeader = ctx.Request.Headers.Authorization.ToString();
            if (!string.IsNullOrWhiteSpace(authHeader) &&
                authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return JwtBearerDefaults.AuthenticationScheme;

            if (ctx.Request.Cookies.ContainsKey(SportRental.Admin.Api.Endpoints.AccessTokenCookieName))
                return JwtBearerDefaults.AuthenticationScheme;

            if (ctx.Request.Path.StartsWithSegments("/hubs/rentals") &&
                !string.IsNullOrWhiteSpace(ctx.Request.Query["access_token"]))
                return JwtBearerDefaults.AuthenticationScheme;

            return IdentityConstants.ApplicationScheme;
        };
    });

// Google OAuth — sekrety z Key Vault (GoogleOAuth--ClientId / GoogleOAuth--ClientSecret),
// user-secrets albo zmiennych środowiskowych w dev. Fallback: stara nazwa Google:*.
// Jeśli brak — przycisk "Zaloguj przez Google" się nie pokaże
// (ExternalLoginPicker filtruje providery zarejestrowane w SignInManager).
var googleClientId = builder.Configuration["GoogleOAuth:ClientId"]
                     ?? builder.Configuration["Google:ClientId"];
var googleClientSecret = builder.Configuration["GoogleOAuth:ClientSecret"]
                         ?? builder.Configuration["Google:ClientSecret"];
if (!string.IsNullOrWhiteSpace(googleClientId) && !string.IsNullOrWhiteSpace(googleClientSecret))
{
    authBuilder.AddGoogle(options =>
    {
        options.ClientId = googleClientId;
        options.ClientSecret = googleClientSecret;
        options.SignInScheme = IdentityConstants.ExternalScheme;
        // Default callback path = /signin-google. Pamiętaj wpisać w Authorized redirect URIs:
        //   https://app.example.com/signin-google
        //   https://twoja-domena.pl/signin-google (po podpięciu custom domain)
        //   http://localhost:<port>/signin-google (dev)
        options.SaveTokens = true;
    });
}

builder.Services.Configure<SecurityStampValidatorOptions>(options =>
{
    // Skrócenie okna walidacji SecurityStamp dla ciasteczek Identity z domyślnych 30 min do 1 min,
    // aby odebranie dostępu pracownikowi lub zmiana hasła szybko wygaszały również sesje cookie.
    options.ValidationInterval = TimeSpan.FromMinutes(1);
});

authBuilder.AddIdentityCookies(cookies =>
{
    cookies.ApplicationCookie?.Configure(opt =>
    {
        var defaultRedirectToLogin = opt.Events.OnRedirectToLogin;
        opt.Events.OnRedirectToLogin = ctx =>
        {
            var path = ctx.Request.Path.Value ?? string.Empty;
            if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }

            if (path.StartsWith("/my-rentals", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/profile", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/account", StringComparison.OrdinalIgnoreCase))
            {
                var relativeReturnUrl = path.TrimStart('/') + ctx.Request.QueryString.Value;
                ctx.Response.Redirect($"/login?returnUrl={Uri.EscapeDataString(relativeReturnUrl)}");
                return Task.CompletedTask;
            }

            return defaultRedirectToLogin(ctx);
        };

        var defaultRedirectToAccessDenied = opt.Events.OnRedirectToAccessDenied;
        opt.Events.OnRedirectToAccessDenied = ctx =>
        {
            var path = ctx.Request.Path.Value ?? string.Empty;
            if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            }

            return defaultRedirectToAccessDenied(ctx);
        };
    });
});

builder.Services.AddAuthentication()
    .AddJwtBearer(JwtBearerDefaults.AuthenticationScheme, options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSection["Issuer"] ?? "SportRental",
            ValidAudience = jwtSection["Audience"] ?? "SportRental.Client",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSigningKey)),
            ClockSkew = TimeSpan.FromMinutes(1)
        };

        // SEC-009: WASM trzyma JWT w HttpOnly cookie zamiast w localStorage.
        // Jeśli nie ma nagłówka Authorization, weź token z cookie.
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                var hasBearerHeader = ctx.Request.Headers.Authorization.Any(
                    h => h is not null && h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase));
                if (!hasBearerHeader &&
                    string.IsNullOrEmpty(ctx.Token) &&
                    ctx.Request.Cookies.TryGetValue(SportRental.Admin.Api.Endpoints.AccessTokenCookieName, out var cookieToken) &&
                    !string.IsNullOrWhiteSpace(cookieToken))
                {
                    ctx.Token = cookieToken;
                }
                if (string.IsNullOrEmpty(ctx.Token) &&
                    ctx.Request.Path.StartsWithSegments("/hubs/rentals"))
                {
                    var accessToken = ctx.Request.Query["access_token"].ToString();
                    if (!string.IsNullOrWhiteSpace(accessToken))
                    {
                        ctx.Token = accessToken;
                    }
                }
                return Task.CompletedTask;
            },
            OnTokenValidated = async ctx =>
            {
                var tokenStamp = ctx.Principal?.FindFirst("sstamp")?.Value;
                if (string.IsNullOrWhiteSpace(tokenStamp) || ctx.Principal?.IsInRole("GuestCustomer") == true)
                    return;

                var userIdRaw = ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
                if (!Guid.TryParse(userIdRaw, out var userId) || userId == Guid.Empty)
                    return;

                var dbFactory = ctx.HttpContext.RequestServices.GetService<IDbContextFactory<ApplicationDbContext>>();
                if (dbFactory is null)
                    return;

                await using var db = await dbFactory.CreateDbContextAsync(ctx.HttpContext.RequestAborted);
                var currentStamp = await db.Users
                    .AsNoTracking()
                    .Where(u => u.Id == userId)
                    .Select(u => u.SecurityStamp)
                    .FirstOrDefaultAsync(ctx.HttpContext.RequestAborted);

                if (string.IsNullOrWhiteSpace(currentStamp))
                {
                    ctx.Fail("Token revoked: user no longer exists.");
                    return;
                }

                var expectedBytes = Encoding.UTF8.GetBytes(currentStamp);
                var tokenBytes = Encoding.UTF8.GetBytes(tokenStamp);
                if (expectedBytes.Length != tokenBytes.Length ||
                    !CryptographicOperations.FixedTimeEquals(expectedBytes, tokenBytes))
                {
                    ctx.Fail("Token revoked: security stamp mismatch.");
                }
            }
        };
    });

builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .PostConfigure<IConfiguration>((options, cfg) =>
    {
        var configuredKey = cfg["Jwt:SigningKey"];
        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            options.TokenValidationParameters.IssuerSigningKey =
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(configuredKey));
        }

        var configuredIssuer = cfg["Jwt:Issuer"];
        if (!string.IsNullOrWhiteSpace(configuredIssuer))
            options.TokenValidationParameters.ValidIssuer = configuredIssuer;

        var configuredAudience = cfg["Jwt:Audience"];
        if (!string.IsNullOrWhiteSpace(configuredAudience))
            options.TokenValidationParameters.ValidAudience = configuredAudience;
    });

// W testach (WebApplicationFactory<Program> bez Configuration provider) DefaultConnection jest
// pusty — ApiTests overriduje DbContextOptions na InMemory później. Daj fake-string żeby
// AddDbContextFactory<>().UseNpgsql(...) nie crashował na DI registration; runtime test będzie
// używał zoverridowanego provider'a InMemory i nigdy nie zadzwoni do tego connection.
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? (builder.Environment.IsEnvironment("Testing")
        ? "Host=localhost;Database=__test_placeholder__;Username=na;Password=na"
        : throw new InvalidOperationException("Connection string 'DefaultConnection' not found."));
// Zwykła fabryka (bez poolingu): ApplicationDbContext przechowuje mutable tenant context.
// Pooling mógłby przenieść `_tenantId` pomiędzy żądaniami, bo własne pola kontekstu nie
// są częścią automatycznego resetu stanu EF.
builder.Services.AddSingleton<SportRentalNpgsqlDataSourceHolder>(sp =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var cs = cfg.GetConnectionString("DefaultConnection");
    if (string.IsNullOrWhiteSpace(cs) || cs.Contains("__test_placeholder__", StringComparison.Ordinal))
    {
        return new SportRentalNpgsqlDataSourceHolder(null);
    }

    // Azure App Service / PostgreSQL Firewall zrywa bezczynne gniazda TCP po ~240 s.
    // Domyślny KeepAlive=30 s i ConnectionIdleLifetime=180 s (jeśli nie podano jawnie w connection stringu) eliminują błędy zerwanych połączeń.
    var npgsqlBuilder = new Npgsql.NpgsqlConnectionStringBuilder(cs);
    if (!cs.Contains("Keepalive", StringComparison.OrdinalIgnoreCase) && npgsqlBuilder.KeepAlive == 0)
    {
        npgsqlBuilder.KeepAlive = 30;
    }
    if (!cs.Contains("Connection Idle Lifetime", StringComparison.OrdinalIgnoreCase) &&
        !cs.Contains("ConnectionIdleLifetime", StringComparison.OrdinalIgnoreCase))
    {
        npgsqlBuilder.ConnectionIdleLifetime = 180;
    }

    return new SportRentalNpgsqlDataSourceHolder(Npgsql.NpgsqlDataSource.Create(npgsqlBuilder.ConnectionString));
});
builder.Services.AddSingleton<SportRental.Admin.Services.Concurrency.IPostgresJobLock>(sp =>
    new SportRental.Admin.Services.Concurrency.PostgresAdvisoryJobLock(
        sp.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection"),
        sp.GetRequiredService<ILogger<SportRental.Admin.Services.Concurrency.PostgresAdvisoryJobLock>>()));
builder.Services.AddDbContextFactory<ApplicationDbContext>((sp, options) =>
{
    var holder = sp.GetRequiredService<SportRentalNpgsqlDataSourceHolder>();
    if (holder.DataSource is not null)
    {
        options.UseNpgsql(holder.DataSource, npg => npg.MigrationsAssembly("SportRental.Infrastructure"));
    }
    else
    {
        var cfg = sp.GetRequiredService<IConfiguration>();
        var resolvedCs = cfg.GetConnectionString("DefaultConnection") ?? connectionString;
        options.UseNpgsql(resolvedCs, npg => npg.MigrationsAssembly("SportRental.Infrastructure"));
    }
});
// Scoped DbContext dla Identity (pobiera z factory)
builder.Services.AddScoped<ApplicationDbContext>(sp => 
    sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext());
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

builder.Services.AddIdentityCore<ApplicationUser>(ConfigureIdentityOptions)
    .AddRoles<IdentityRole<Guid>>()
    .AddErrorDescriber<SportRental.Admin.Services.Identity.PolishIdentityErrorDescriber>()
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddSignInManager()
    .AddClaimsPrincipalFactory<SportRental.Admin.Services.Identity.CustomUserClaimsPrincipalFactory>()
    .AddDefaultTokenProviders();

// Email configuration: default to NoOp (tests), enable SMTP only when explicitly configured.
// W demo: DemoAwareEmailSender wrap loguje zamiast wysyłać.
builder.Services.AddScoped<SportRental.Admin.Services.Email.IEmailSender>(sp =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var useSmtp = cfg.GetValue<bool?>("Email:Smtp:Enabled") ?? false;
    SportRental.Admin.Services.Email.IEmailSender inner = useSmtp
        ? new SportRental.Admin.Services.Email.SmtpEmailSender(cfg, sp.GetRequiredService<ILogger<SportRental.Admin.Services.Email.SmtpEmailSender>>())
        : new SportRental.Admin.Services.Email.NoOpEmailSender(sp.GetRequiredService<ILogger<SportRental.Admin.Services.Email.NoOpEmailSender>>());

    return new SportRental.Admin.Services.Demo.DemoAwareEmailSender(
        inner,
        sp.GetRequiredService<SportRental.Admin.Services.Demo.IDemoGuard>(),
        sp.GetRequiredService<ILogger<SportRental.Admin.Services.Demo.DemoAwareEmailSender>>());
});
// Adapter Identity musi mieć ten sam (scoped) lifetime co tenant-aware sender.
// Singleton rozwiązywał scoped DemoAwareEmailSender z root providera i powodował
// HTTP 500 przy publicznej rejestracji klienta, gdy walidacja scope'ów była włączona.
builder.Services.AddScoped<Microsoft.AspNetCore.Identity.UI.Services.IEmailSender>(sp =>
    sp.GetRequiredService<SportRental.Admin.Services.Email.IEmailSender>());
builder.Services.AddScoped<IEmailSender<ApplicationUser>>(sp =>
{
    var emailSender = sp.GetRequiredService<Microsoft.AspNetCore.Identity.UI.Services.IEmailSender>();
    return new IdentityNoOpEmailSender(emailSender);
});

// Additional services from old project
builder.Services.AddScoped<SportRental.Admin.Services.Logging.IAuditLogger, SportRental.Admin.Services.Logging.DatabaseAuditLogger>();
builder.Services.AddScoped<SportRental.Admin.Services.QrCode.IQrCodeGenerator, SportRental.Admin.Services.QrCode.SimpleQrCodeGenerator>();
builder.Services.AddScoped<SportRental.Admin.Services.QrCode.IBarcodeGenerator, SportRental.Admin.Services.QrCode.BarcodeGenerator>();
builder.Services.AddScoped<SportRental.Admin.Services.IQrLabelGenerator, SportRental.Admin.Services.QrLabelGenerator>();

// Stripe Payment Gateway
builder.Services.Configure<SportRental.Admin.Payments.StripeOptions>(builder.Configuration.GetSection("Stripe"));
builder.Services.AddSingleton<SportRental.Admin.Payments.IPaymentGateway, SportRental.Admin.Payments.StripePaymentGateway>();

// Authorization builder (musi być przed var app = builder.Build())
builder.Services.AddAuthorizationBuilder();


// Perf: in-memory cache (tenant lookups, business hours, settings)
builder.Services.AddMemoryCache();
builder.Services.AddScoped<SportRental.Admin.Services.Cache.IAppCache, SportRental.Admin.Services.Cache.AppCache>();

// Perf (.NET 11): natywna kompresja Zstandard (zstd) + Brotli + Gzip dla HTML/JSON/CSS/JS/WASM oraz dekompresja żądań
builder.Services.AddRequestDecompression();
builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true;
    o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.ZstandardCompressionProvider>();
    o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProvider>();
    o.Providers.Add<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProvider>();
    o.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes
        .Concat(new[] { "application/json", "application/xml", "text/html", "text/css", "application/javascript", "image/svg+xml", "application/wasm" });
});
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(o =>
{
    o.Level = System.IO.Compression.CompressionLevel.Fastest;
});
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(o =>
{
    o.Level = System.IO.Compression.CompressionLevel.Fastest;
});

var app = builder.Build();

if (app.Environment.IsProduction())
{
    // Fail-closed na starcie w Production: wymusza walidację konfiguracji IFileStorage (np. AzureBlob ConnectionString)
    // zanim serwer przyjmie ruch lub rozpocznie migracje.
    _ = app.Services.GetRequiredService<IFileStorage>();

    // Bezsekretny audyt gotowości komercyjnej logowany przy każdym starcie produkcji (dane prawne, domena, Stripe, SMTP, SMS, OTLP).
    var readinessReport = SportRental.Admin.Services.Operations.ProductionReadinessAudit.Evaluate(
        app.Configuration,
        app.Environment);
    SportRental.Admin.Services.Operations.ProductionReadinessAudit.LogStartupSummary(
        readinessReport,
        app.Services.GetRequiredService<ILogger<Program>>());
}

if (args.Contains("--kombajn-migrate", StringComparer.Ordinal))
{
    using var migrateScope = app.Services.CreateScope();
    var migrateDb = migrateScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await migrateDb.Database.MigrateAsync();
    var migrateRoleManager = migrateScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
    await Program.EnsureIdentityRolesAsync(migrateRoleManager);
    await migrateScope.ServiceProvider.GetRequiredService<SportRentalZiarnoStoreHolder>().EnsureCreatedAsync();
    return;
}

// Kombajn zaraz po Build(), przed innymi middleware — licznik SQL i przypisanie przypadku obejmują całe żądanie,
// a endpointy /kombajn/qa/* nie dostają nagłówków X-Original-* z ForwardedHeaders.
app.UseKombajn();

// PostgreSQL nie przyjmuje znaku NUL, a skanery sieciowe chętnie go wysyłają. To złe pytanie, nie awaria aplikacji.
app.Use((context, next) =>
{
    if (!context.Request.QueryString.Value!.Contains("%00", StringComparison.Ordinal))
        return next(context);
    context.Response.StatusCode = StatusCodes.Status400BadRequest;
    return Task.CompletedTask;
});

app.UseWhen(
    ctx => ctx.Connection.RemoteIpAddress is not null && !ctx.Request.Path.StartsWithSegments("/kombajn"),
    branch => branch.UseForwardedHeaders());

// Włącz dekompresję żądań i kompresję odpowiedzi (zstd/br/gzip) z ochroną przed BREACH (wyłączenie ścieżek z tokenami/sekretami)
app.UseRequestDecompression();
app.UseWhen(
    ctx => Program.ShouldCompressResponse(ctx.Request.Path),
    branch => branch.UseResponseCompression());

// Jednorazowe seeding danych demo: dotnet run --project SportRental.Admin -- --seed-demo --seed-email=owner@example.com
if (args.Any(a => a.Equals("--seed-demo", StringComparison.OrdinalIgnoreCase)))
{
    using var scope = app.Services.CreateScope();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<DemoDataSeeder>>();
    var emailArg = args.FirstOrDefault(a => a.StartsWith("--seed-email=", StringComparison.OrdinalIgnoreCase));
    var seedEmail = emailArg?.Split('=', 2).ElementAtOrDefault(1) ?? builder.Configuration["Admin:DevEmail"];
    if (string.IsNullOrWhiteSpace(seedEmail))
    {
        logger.LogError("Wymagany parametr --seed-email=<email> lub konfiguracja Admin:DevEmail.");
        return;
    }

    var seeder = new DemoDataSeeder(
        scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>(),
        scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
        scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>(),
        logger,
        builder.Configuration["Admin:DevPassword"]);

    await seeder.SeedAsync(seedEmail);
    logger.LogInformation("Demo seeding finished. Exiting.");
    return;
}

// Configure the HTTP request pipeline:
// - zewnętrzny handler HTML /Error obsługuje strony przeglądarkowe (musi być bezpośrednio na root `app`,
//   aby re-execute ścieżki /Error przeszedł ponownie przez automatyczne UseRouting() WebApplication)
// - wewnętrzny handler /api/* przechwytuje wyjątki API wcześniej i zwraca czysty JSON ProblemDetails
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    if (!app.Environment.IsEnvironment("Testing"))
    {
        app.UseHsts();
    }
}

// Zły adres w przeglądarce pokazuje gotową stronę 404. API, pliki i zapisy dostają sam kod odpowiedzi.
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.Use(async (context, next) =>
{
    await next();
    if (context.Features.Get<Microsoft.AspNetCore.Diagnostics.IStatusCodePagesFeature>() is { } page)
        page.Enabled = context.Response.StatusCode == StatusCodes.Status404NotFound && HttpMethods.IsGet(context.Request.Method)
            && !context.Request.Path.StartsWithSegments("/api")
            && context.Request.GetTypedHeaders().Accept.Any(type => type.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase));
});

app.UseWhen(
    ctx => ctx.Request.Path.StartsWithSegments("/api"),
    apiBranch => apiBranch.UseExceptionHandler());

// HTTPS redirect tylko w produkcji - w dev i bramce testowej klient łączy się po HTTP
if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
{
    app.UseHttpsRedirection();
}

// Opcjonalne przekierowanie 301 na kanoniczną domenę (App:CanonicalHost, np. po przepięciu domeny produkcyjnej).
// Wyłącza rozproszenie sesji cookie (__Host-sr_access_token / Identity) i duplikację SEO pomiędzy www, apex
// i domyślnym hostem *.azurewebsites.net, z zachowaniem wyjątków dla sond zdrowia, webhooków i walidacji certyfikatów TLS.
app.Use(async (context, next) =>
{
    var canonicalHost = SportRental.Admin.Services.ClientAppUrlResolver.ResolveCanonicalHost(
        context.RequestServices.GetRequiredService<IConfiguration>());
    if (!string.IsNullOrEmpty(canonicalHost) &&
        (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) &&
        !context.WebSockets.IsWebSocketRequest &&
        context.Request.Host.HasValue &&
        !string.Equals(context.Request.Host.Host, canonicalHost, StringComparison.OrdinalIgnoreCase))
    {
        var reqPath = context.Request.Path;
        var isExempt =
            reqPath.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase) ||
            reqPath.StartsWithSegments("/kombajn", StringComparison.OrdinalIgnoreCase) ||
            reqPath.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase) ||
            reqPath.StartsWithSegments("/signin-google", StringComparison.OrdinalIgnoreCase) ||
            reqPath.StartsWithSegments("/.well-known", StringComparison.OrdinalIgnoreCase);
        if (!isExempt)
        {
            var destination = $"https://{canonicalHost}{context.Request.PathBase}{reqPath}{context.Request.QueryString}";
            context.Response.StatusCode = StatusCodes.Status301MovedPermanently;
            context.Response.Headers.Location = destination;
            return;
        }
    }

    await next();
});

// SEC-004: security headers (defense-in-depth), w tym pełna polityka Content-Security-Policy (CSP)
// kompatybilna z Blazor Web App (InteractiveServer + InteractiveAuto WASM), MudBlazor, Leaflet, skanerem Code 128,
// Stripe Checkout, Google OAuth oraz WebRTC Realtime Voice.
var contentSecurityPolicy = Program.BuildContentSecurityPolicy(app.Configuration, app.Environment);
app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["X-Frame-Options"] = "DENY";
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    // Kamera DOZWOLONA dla same-origin — skaner kodów kreskowych w /admin/rentals
    // używa getUserMedia() przez bibliotekę html5-qrcode. Wcześniejsze `camera=()`
    // blokowało skaner na wszystkich urządzeniach (bug zgłoszony przez inwestora).
    // Latarka (torch) jest konfigurowana przez `camera` permission — nie ma osobnego tokena.
    headers["Permissions-Policy"] = "camera=(self), microphone=(self), geolocation=()";

    var applyCsp = !(app.Environment.IsDevelopment() && context.Request.Path.StartsWithSegments("/swagger"));
    if (applyCsp)
    {
        headers["Content-Security-Policy"] = contentSecurityPolicy;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers["Content-Security-Policy"] = contentSecurityPolicy;
            return Task.CompletedTask;
        });
    }

    await next();
});

// Swagger UI tylko w dev — w produkcji ujawniałby powierzchnię API (SEC-005)
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors(); // Enable CORS before authentication
app.UseRequestLocalization("pl-PL");
app.UseAuthentication();
// Rate limiter jest po Authentication, aby polityka `session` mogła partycjonować
// żądania po NameIdentifier zamiast wrzucać wszystkich użytkowników do jednego IP.
app.UseRateLimiter();
app.UseAuthorization();
app.UseAntiforgery();

// Blokada bezpośredniego, anonimowego odczytu prywatnych artefaktów (umowy PDF z danymi osobowymi/PESEL, UPO KSeF).
// Pliki prywatne są wydawane wyłącznie przez podpisane czasowo URL-e (/api/private-files/{token} lub Azure Blob SAS).
// Normalizujemy wielokrotne slashe i backslashe, aby ścieżki typu `/files//_private/...` nie omijały StartsWithSegments.
var normalizedFilesReqPath = (builder.Configuration["Storage:RequestPath"] ?? "/files").TrimEnd('/');
app.Use(async (context, next) =>
{
    var rawPath = context.Request.Path.Value ?? string.Empty;
    if (!string.IsNullOrEmpty(normalizedFilesReqPath) &&
        (rawPath.Contains("//", StringComparison.Ordinal) || rawPath.Contains('\\')) &&
        (rawPath.StartsWith($"{normalizedFilesReqPath}/", StringComparison.OrdinalIgnoreCase)
         || rawPath.StartsWith($"{normalizedFilesReqPath}\\", StringComparison.OrdinalIgnoreCase)
         || rawPath.Equals(normalizedFilesReqPath, StringComparison.OrdinalIgnoreCase)))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    var collapsed = rawPath.Replace('\\', '/');
    while (collapsed.Contains("//", StringComparison.Ordinal))
    {
        collapsed = collapsed.Replace("//", "/", StringComparison.Ordinal);
    }

    var reqPath = new PathString(collapsed.StartsWith('/') ? collapsed : "/" + collapsed);
    if (reqPath.StartsWithSegments($"{normalizedFilesReqPath}/_private", StringComparison.OrdinalIgnoreCase)
        || reqPath.StartsWithSegments($"{normalizedFilesReqPath}/contracts", StringComparison.OrdinalIgnoreCase)
        || reqPath.StartsWithSegments("/_private", StringComparison.OrdinalIgnoreCase)
        || reqPath.StartsWithSegments("/contracts", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    await next();
});

app.MapStaticAssets();

// Serwowanie publicznych plików z App_Data (zdjęcia produktów, logotypy) pod /files
var filesRequestPath = normalizedFilesReqPath;
var filesRoot = builder.Configuration["Storage:RootPath"]
    ?? (app.Environment.IsEnvironment("Testing")
        ? Path.Combine(Path.GetTempPath(), "sportrental-appdata")
        : Path.Combine(AppContext.BaseDirectory, "App_Data"));
try
{
    Directory.CreateDirectory(filesRoot);
}
catch (Exception) when (string.IsNullOrWhiteSpace(builder.Configuration["Storage:RootPath"]))
{
    filesRoot = Path.Combine(Path.GetTempPath(), "sportrental-appdata");
    Directory.CreateDirectory(filesRoot);
}
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(filesRoot),
    RequestPath = filesRequestPath,
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers.CacheControl = "public, max-age=604800";
    }
});
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode()
    .AddInteractiveWebAssemblyRenderMode()
    .AddAdditionalAssemblies(typeof(SportRental.Client._Imports).Assembly);

// Health endpoints (/health jest obsługiwane przez Kombajn; /health/ready zostaje dla sond gotowości ASP.NET Core)
app.MapHealthChecks("/health/ready");
app.MapFallback("/kombajn/{**path}", () => Results.NotFound()).AllowAnonymous();

// Add additional endpoints required by the Identity /Account Razor components.
app.MapAdditionalIdentityEndpoints();

// User-friendly redirects — `/login` istnieje tylko w Client WASM pod
// `/_client/login`, a Admin używa `/Account/Login`.
app.MapGet("/logout", () => Results.Redirect("/Account/Logout", permanent: false))
   .AllowAnonymous();

// Starszy WASM mógł pozostać otwarty podczas deployu i nadal emitować ścieżki
// root-relative (np. /products). Nie pozwalamy takiej karcie wypaść z klienta.
app.MapLegacyClientRouteRedirects();

// REST API
app.MapSportRentalApi();
app.MapMcp("/mcp").AllowAnonymous().RequireRateLimiting("api").WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024));
app.MapSmsApiCallbacks(); // SMSAPI delivery report callbacks
app.MapConfirmationEndpoints(); // Public rental confirmation page
app.MapChatEndpoints(); // Floating chat asystent — /api/chat/send, /api/chat/feedback
app.MapRealtimeEndpoints(); // Voice (Azure Realtime API) — /api/realtime/session, /function/{name}
app.MapControllers();
app.MapHub<SportRental.Admin.Hubs.RentalNotificationHub>("/hubs/rentals");

// (/_client/* obsługiwany przez MapWhen branch wcześniej — SPA fallback + static files
// załatwione tam, endpoint routing dla _client nie potrzebny.)

// Seed ról na starcie (SuperAdmin, Owner, Employee, Client) — pomijamy w środowisku testowym,
// bo WebApplicationFactory<Program> recyklingowanego pomiędzy testami zamyka stdout writer
// i Console.WriteLine z tej sekcji rzuca ObjectDisposedException w drugim cyklu.
if (!app.Environment.IsEnvironment("Testing"))
using (var scope = app.Services.CreateScope())
{
    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().EnableSystemCrossTenantAccess();
    var config = scope.ServiceProvider.GetRequiredService<IConfiguration>();
    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var startupLogger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    
    // Migrate tylko gdy provider jest relacyjny — w testach DbContext jest InMemory
    // i MigrateAsync() rzuca InvalidOperationException.
    if (db.Database.IsRelational())
    {
        await db.Database.MigrateAsync();
        await scope.ServiceProvider.GetRequiredService<SportRentalZiarnoStoreHolder>().EnsureCreatedAsync();
    }
    
    // Ensure default tenant exists - use existing tenant with products if available
    var tenantId = config.GetValue<Guid?>("Tenant:Id") ?? Guid.Empty;
    
    // Jeśli nie ma w konfiguracji, spróbuj użyć istniejącego tenanta z produktami
    if (tenantId == Guid.Empty)
    {
        // Znajdź pierwszy tenant który ma produkty
        var existingTenantWithProducts = await db.Tenants
            .Where(t => db.Products.Any(p => p.TenantId == t.Id))
            .OrderByDescending(t => db.Products.Count(p => p.TenantId == t.Id))
            .FirstOrDefaultAsync();
        
        if (existingTenantWithProducts != null)
        {
            tenantId = existingTenantWithProducts.Id;
            startupLogger.LogInformation("Użyto istniejącego tenanta: {TenantName} ({TenantId})", existingTenantWithProducts.Name, tenantId);
        }
        else
        {
            // Tylko jeśli nie ma żadnego tenanta z produktami, utwórz nowy
            tenantId = Guid.NewGuid();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = config["Tenant:Name"] ?? "Default Tenant" });
            await db.SaveChangesAsync();
            startupLogger.LogInformation("Utworzono nowy tenant: {TenantId}", tenantId);
        }
    }
    else if (!await db.Tenants.AnyAsync(t => t.Id == tenantId))
    {
        db.Tenants.Add(new Tenant { Id = tenantId, Name = config["Tenant:Name"] ?? "Default Tenant" });
        await db.SaveChangesAsync();
        startupLogger.LogInformation("Utworzono tenant z konfiguracji: {TenantId}", tenantId);
    }
    
    // Upewnij się że CompanyInfo istnieje dla domyślnego tenanta.
    // W Production nigdy nie wpisujemy fikcyjnego NIP/adresu/telefonu do pustej bazy, aby nie trafiły na fakturę lub umowę.
    if (!await db.CompanyInfos.AnyAsync(ci => ci.TenantId == tenantId))
    {
        var isProd = app.Environment.IsProduction();
        db.CompanyInfos.Add(new CompanyInfo
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = config["Tenant:Name"] ?? (isProd ? "RentSpot" : "Default Tenant"),
            Address = isProd ? string.Empty : "ul. Sportowa 1, 00-001 Warszawa",
            PhoneNumber = isProd ? string.Empty : "+48 123 456 789",
            Email = isProd ? string.Empty : "kontakt@sportrental.pl",
            NIP = isProd ? string.Empty : "1234567890",
            REGON = isProd ? string.Empty : "123456789",
            LegalForm = isProd ? string.Empty : "Jednoosobowa działalność gospodarcza",
            OpeningHours = isProd ? string.Empty : "Pon-Pt 9:00-18:00, Sob 10:00-14:00",
            Description = isProd ? string.Empty : "Profesjonalna wypożyczalnia sprzętu sportowego",
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }
    await Program.EnsureIdentityRolesAsync(roleManager);

    var adminEmail = config["Admin:Email"];
    var adminPassword = config["Admin:Password"];
    if (!string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword))
    {
        var admin = await userManager.FindByEmailAsync(adminEmail);
        if (admin == null)
        {
            admin = new ApplicationUser
            {
                UserName = adminEmail,
                Email = adminEmail,
                EmailConfirmed = true,
                TenantId = tenantId
            };
            var createResult = await userManager.CreateAsync(admin, adminPassword);
            if (createResult.Succeeded)
            {
                await userManager.AddToRoleAsync(admin, RoleNames.SuperAdmin);
                await userManager.AddToRoleAsync(admin, RoleNames.Client);
            }
        }
        else
        {
            if (admin.TenantId == null)
            {
                admin.TenantId = tenantId;
                await userManager.UpdateAsync(admin);
            }
            if (!await userManager.IsInRoleAsync(admin, RoleNames.SuperAdmin))
            {
                await userManager.AddToRoleAsync(admin, RoleNames.SuperAdmin);
            }
            if (!await userManager.IsInRoleAsync(admin, RoleNames.Client))
            {
                await userManager.AddToRoleAsync(admin, RoleNames.Client);
            }
        }
    }

    // Globalni klienci marketplace celowo nie mają TenantId. Starszy kod startowy
    // przypisywał takie konta do domyślnego tenanta i nadawał Owner. Naprawiamy
    // wyłącznie konta rozpoznane po globalnym profilu Customer i braku członkostwa
    // TenantUser Owner; nigdy nie nadajemy ról na podstawie braku TenantId.
    var existingTenantIds = await db.Tenants.Select(t => t.Id).ToListAsync();
    var accidentalOwnerRepair = scope.ServiceProvider
        .GetRequiredService<AccidentalOwnerPromotionRepair>();
    await accidentalOwnerRepair.RepairAsync();

    // Opcjonalne konto deweloperskie SuperAdmin + Owner konfigurowane przez user-secrets / env
    // (Admin:DevEmail + Admin:DevPassword) — brak zaszytych danych osobowych ani sekretów w publicznym repo.
    var devSeedEmail = config["Admin:DevEmail"];
    var devSeedPassword = config["Admin:DevPassword"];
    if (!string.IsNullOrWhiteSpace(devSeedEmail))
    {
        var devUser = await userManager.FindByEmailAsync(devSeedEmail);
        if (devUser != null)
        {
            var hasValidTenant = devUser.TenantId.HasValue && existingTenantIds.Contains(devUser.TenantId.Value);
            if (!hasValidTenant)
            {
                devUser.TenantId = tenantId;
                await userManager.UpdateAsync(devUser);
            }
            if (!await userManager.IsInRoleAsync(devUser, RoleNames.SuperAdmin))
                await userManager.AddToRoleAsync(devUser, RoleNames.SuperAdmin);
            if (!await userManager.IsInRoleAsync(devUser, RoleNames.Owner))
                await userManager.AddToRoleAsync(devUser, RoleNames.Owner);
            if (!await userManager.IsInRoleAsync(devUser, RoleNames.Client))
                await userManager.AddToRoleAsync(devUser, RoleNames.Client);

            if (app.Environment.IsDevelopment() && !string.IsNullOrWhiteSpace(devSeedPassword))
            {
                var resetToken = await userManager.GeneratePasswordResetTokenAsync(devUser);
                await userManager.ResetPasswordAsync(devUser, resetToken, devSeedPassword);
            }
        }
        else if (app.Environment.IsDevelopment() && !string.IsNullOrWhiteSpace(devSeedPassword))
        {
            devUser = new ApplicationUser
            {
                UserName = devSeedEmail,
                Email = devSeedEmail,
                EmailConfirmed = true,
                TenantId = tenantId
            };
            var createResult = await userManager.CreateAsync(devUser, devSeedPassword);
            if (createResult.Succeeded)
            {
                await userManager.AddToRoleAsync(devUser, RoleNames.SuperAdmin);
                await userManager.AddToRoleAsync(devUser, RoleNames.Owner);
                await userManager.AddToRoleAsync(devUser, RoleNames.Client);
            }
        }
    }

    if (app.Environment.IsDevelopment())
    {
        var testOwnerEmail = "owner@test.local";
        var testOwnerPass = "Owner123!";
        var testOwner = await userManager.FindByEmailAsync(testOwnerEmail);
        if (testOwner == null)
        {
            testOwner = new ApplicationUser
            {
                UserName = testOwnerEmail,
                Email = testOwnerEmail,
                EmailConfirmed = true,
                TenantId = tenantId
            };
            var createResult = await userManager.CreateAsync(testOwner, testOwnerPass);
            if (createResult.Succeeded)
            {
                await userManager.AddToRoleAsync(testOwner, RoleNames.Owner);
                await userManager.AddToRoleAsync(testOwner, RoleNames.Client);
            }
        }
    }
}

// Seed danych developerskich dopiero po migracjach i utworzeniu domyślnego tenanta.
if (app.Environment.IsDevelopment())
{
    using var seedScope = app.Services.CreateScope();
    var logger = seedScope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    var dbFactory = seedScope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();

    try
    {
        if (SampleCatalog.Requested(app.Environment, app.Configuration))
        {
            var inserted = await SampleCatalog.TrySeedAsync(dbFactory, app.Environment, app.Configuration);
            logger.LogInformation("Sample catalog requested. Added example shops: {Inserted}", inserted);
        }
        else
        {
            var seeder = new TestDataSeeder(
                dbFactory,
                seedScope.ServiceProvider.GetRequiredService<ILogger<TestDataSeeder>>());
            await seeder.SeedAsync();
        }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "❌ Error during test data seeding");
    }
}

app.Run();

public partial class Program
{
    public static void ConfigureSwaggerGen(Swashbuckle.AspNetCore.SwaggerGen.SwaggerGenOptions c)
    {
        c.SwaggerDoc("v1", new OpenApiInfo
        {
            Title = "SportRental (RentSpot) Unified API",
            Version = "v1",
            Description = "Zunifikowane REST API platformy wielotenantowej SportRental (.NET 11): katalog marketplace, blokady koszyka (Serializable), płatności Stripe (card/BLIK/Przelewy24/Connect), faktury VAT z integracją KSeF FA(3) (API 2.0 + XML + UPO), podpisane kanały iCal (.ics) oraz asystent AI Ziarno."
        });

        c.AddSecurityDefinition("CookieAuth", new OpenApiSecurityScheme
        {
            Name = "__Host-sr_access_token",
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Cookie,
            Description = "Ciasteczko HttpOnly JWT (__Host-sr_access_token) lub sesji Identity (.AspNetCore.Identity.Application) ustawiane przez POST /api/auth/login, POST /api/auth/guest-session oraz /Account/Login."
        });

        c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description = "Nagłówek Authorization: Bearer <jwt> obsługiwany przez SmartDefaultAuth dla klientów programistycznych i integracji."
        });

        c.OperationFilter<SwaggerEndpointMetadataFilter>();
    }

    public sealed class SwaggerEndpointMetadataFilter : Swashbuckle.AspNetCore.SwaggerGen.IOperationFilter
    {
        public void Apply(OpenApiOperation operation, Swashbuckle.AspNetCore.SwaggerGen.OperationFilterContext context)
        {
            var metadata = context.ApiDescription.ActionDescriptor.EndpointMetadata;
            var allowsAnonymous = metadata.OfType<Microsoft.AspNetCore.Authorization.IAllowAnonymous>().Any();
            var requiresAuth = !allowsAnonymous && metadata.OfType<Microsoft.AspNetCore.Authorization.IAuthorizeData>().Any();

            if (requiresAuth)
            {
                operation.Security =
                [
                    new OpenApiSecurityRequirement
                    {
                        {
                            new OpenApiSecurityScheme
                            {
                                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "CookieAuth" }
                            },
                            Array.Empty<string>()
                        }
                    },
                    new OpenApiSecurityRequirement
                    {
                        {
                            new OpenApiSecurityScheme
                            {
                                Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
                            },
                            Array.Empty<string>()
                        }
                    }
                ];
            }

            operation.Parameters ??= [];
            if (operation.Parameters.All(p => !string.Equals(p.Name, "X-Tenant-Id", StringComparison.OrdinalIgnoreCase)))
            {
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = "X-Tenant-Id",
                    In = ParameterLocation.Header,
                    Required = false,
                    Description = "Opcjonalny filtr publicznego katalogu dla żądań anonimowych. Dla zalogowanych partnerów nagłówek jest ignorowany — aktywny TenantId pochodzi wyłącznie z uwierzytelnionej sesji (ClaimsPrincipal).",
                    Schema = new OpenApiSchema { Type = "string", Format = "uuid" }
                });
            }
        }
    }

    public static void ConfigureIdentityOptions(IdentityOptions options)
    {
        options.SignIn.RequireConfirmedAccount = true;
        options.Password.RequiredLength = 12;
        options.Password.RequireDigit = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireNonAlphanumeric = false;
        options.Password.RequiredUniqueChars = 4;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.Lockout.AllowedForNewUsers = true;
    }

    public static async Task EnsureIdentityRolesAsync(RoleManager<IdentityRole<Guid>> roleManager)
    {
        string[] roles = [RoleNames.SuperAdmin, RoleNames.Owner, RoleNames.Employee, RoleNames.Client];
        foreach (var role in roles)
        {
            if (await roleManager.RoleExistsAsync(role))
            {
                continue;
            }

            try
            {
                var result = await roleManager.CreateAsync(new IdentityRole<Guid>
                {
                    Name = role,
                    NormalizedName = role.ToUpperInvariant()
                });

                if (!result.Succeeded && !await roleManager.RoleExistsAsync(role))
                {
                    throw new InvalidOperationException(
                        $"Failed to seed Identity role '{role}': {string.Join(", ", result.Errors.Select(e => e.Code))}");
                }
            }
            catch (DbUpdateException)
            {
                if (!await roleManager.RoleExistsAsync(role))
                {
                    throw;
                }
            }
        }
    }

    public static IFileStorage CreateFileStorage(IConfiguration cfg, IWebHostEnvironment env, IServiceProvider sp)
    {
        var logger = sp.GetRequiredService<ILogger<Program>>();
        var provider = cfg["Storage:Provider"]?.ToLowerInvariant();

        logger.LogInformation("Storage Provider: {Provider}", provider ?? "auto-detect");

        if (provider is "azureblob" or "blob")
        {
            if (string.IsNullOrWhiteSpace(cfg["Storage:AzureBlob:ConnectionString"]) && !env.IsProduction())
            {
                logger.LogWarning(
                    "Storage:Provider is {Provider}, but Storage:AzureBlob:ConnectionString is missing in {Environment}; falling back to local storage.",
                    provider,
                    env.EnvironmentName);
                return AutoDetectStorageProvider(cfg, env, sp, logger);
            }

            return new SportRental.Admin.Services.Storage.AzureBlobStorage(
                cfg,
                sp.GetRequiredService<ILogger<SportRental.Admin.Services.Storage.AzureBlobStorage>>());
        }

        var dataProtection = sp.GetService<IDataProtectionProvider>();
        return provider switch
        {
            "appdata" => new SportRental.Admin.Services.Storage.AppDataFileStorage(cfg, dataProtection),
            "local" => new LocalFileStorage(env, dataProtection),
            _ => AutoDetectStorageProvider(cfg, env, sp, logger)
        };
    }

    private static IFileStorage AutoDetectStorageProvider(
        IConfiguration cfg,
        IWebHostEnvironment env,
        IServiceProvider sp,
        ILogger logger)
    {
        var azureBlobConn = cfg["Storage:AzureBlob:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(azureBlobConn))
        {
            logger.LogInformation("Auto-detected: Azure Blob Storage");
            return new SportRental.Admin.Services.Storage.AzureBlobStorage(
                cfg,
                sp.GetRequiredService<ILogger<SportRental.Admin.Services.Storage.AzureBlobStorage>>());
        }

        logger.LogInformation("Auto-detected: App_Data Storage (development)");
        var dataProtection = sp.GetService<IDataProtectionProvider>();
        var useAppData = cfg.GetValue<bool?>("Storage:UseAppData") ?? true;
        return useAppData
            ? new SportRental.Admin.Services.Storage.AppDataFileStorage(cfg, dataProtection)
            : new LocalFileStorage(env, dataProtection);
    }

    public static void ConfigureKeyVault(
        ConfigurationManager configuration,
        IServiceCollection services,
        IHostEnvironment environment,
        Action<Uri>? keyVaultLoader = null)
    {
        var keyVaultUrl = configuration["KeyVault:Url"]?.Trim();
        if (environment.IsEnvironment("Testing") || string.IsNullOrWhiteSpace(keyVaultUrl))
        {
            return;
        }

        using var startupLoggerFactory = LoggerFactory.Create(b => b.AddConsole());
        var logger = startupLoggerFactory.CreateLogger("Startup");

        try
        {
            if (!Uri.TryCreate(keyVaultUrl, UriKind.Absolute, out var vaultUri) ||
                !string.Equals(vaultUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("KeyVault:Url must be a valid HTTPS URI.");
            }

            if (keyVaultLoader is not null)
            {
                keyVaultLoader(vaultUri);
            }
            else
            {
                var secretClient = new SecretClient(vaultUri, new DefaultAzureCredential());
                configuration.AddAzureKeyVault(secretClient, new KeyVaultSecretManager());
                services.AddSingleton(_ => secretClient);
            }

            logger.LogInformation("Azure Key Vault configured: {KeyVaultUrl}", vaultUri.GetLeftPart(UriPartial.Authority));
        }
        catch (Exception ex)
        {
            var isStrictCloudEnv = !environment.IsDevelopment() && !environment.IsEnvironment("Testing");
            if (isStrictCloudEnv)
            {
                logger.LogCritical(ex, "Azure Key Vault load failed in {Environment} — aborting startup (fail-closed).", environment.EnvironmentName);
                throw new InvalidOperationException(
                    $"Failed to load secrets from configured Azure Key Vault in {environment.EnvironmentName}: {ex.Message}",
                    ex);
            }

            logger.LogWarning("Azure Key Vault not available: {Message}. Using local configuration only.", ex.Message);
            logger.LogInformation("For local development, secrets should use user-secrets or environment variables");
        }
    }

    public static string ConfigureDataProtection(
        IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var isStrictCloudEnv = !environment.IsDevelopment() && !environment.IsEnvironment("Testing");
        var keysPath = configuration["DataProtection:KeysDirectory"]
            ?? (environment.IsEnvironment("Testing")
                ? Path.Combine(Path.GetTempPath(), "sportrental-dpkeys")
                : environment.IsDevelopment()
                    ? Path.Combine(environment.ContentRootPath, "App_Data", "dpkeys")
                    : "/home/data/dpkeys");

        try
        {
            Directory.CreateDirectory(keysPath);

            if (isStrictCloudEnv)
            {
                // Weryfikacja rzeczywistego prawa zapisu w katalogu kluczy DataProtection (fail-closed w Production i Staging).
                var probeFile = Path.Combine(keysPath, $".write-probe-{Guid.NewGuid():N}.tmp");
                File.WriteAllText(probeFile, "ok");
                File.Delete(probeFile);
            }

            services.AddDataProtection()
                .PersistKeysToFileSystem(new DirectoryInfo(keysPath))
                .SetApplicationName("RentSpot.Admin");

            return keysPath;
        }
        catch (Exception ex)
        {
            if (isStrictCloudEnv)
            {
                throw new InvalidOperationException(
                    $"Persistent DataProtection keys directory '{keysPath}' is not writable in {environment.EnvironmentName}. Configure a writable 'DataProtection:KeysDirectory' (e.g. '/home/data/dpkeys').",
                    ex);
            }

            using var startupLoggerFactory = LoggerFactory.Create(b => b.AddConsole());
            var logger = startupLoggerFactory.CreateLogger("Startup");
            logger.LogWarning(ex, "Nie udało się skonfigurować persistent DataProtection keys w {Path}. Używam default in-memory.", keysPath);
            services.AddDataProtection().SetApplicationName("RentSpot.Admin");
            return string.Empty;
        }
    }

    public static string BuildContentSecurityPolicy(
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        // img-src dopuszcza 'self', data:, blob: oraz zewnętrzne zasoby HTTPS (Azure Blob Storage, kafelki OSM
        // oraz zewnętrzne adresy zdjęć katalogowych wprowadzane przez partnerów), blokując mieszany ruch HTTP.
        var imgSources = new List<string>
        {
            "'self'",
            "data:",
            "blob:",
            "https:"
        };

        var connectSources = new List<string>
        {
            "'self'",
            "wss:",
            "https://nominatim.openstreetmap.org",
            "https://*.tile.openstreetmap.org",
            "https://*.blob.core.windows.net",
            "https://*.openai.azure.com",
            "https://*.cognitiveservices.azure.com",
            "https://*.realtimeapi-preview.ai.azure.com",
            "https://api.openai.com"
        };

        if (!environment.IsProduction())
        {
            connectSources.Insert(1, "ws:");
        }

        AddConfiguredHttpsOrigin(imgSources, configuration["Storage:AzureBlob:PublicBaseUrl"]);
        AddConfiguredHttpsOrigin(connectSources, configuration["Storage:AzureBlob:PublicBaseUrl"]);
        AddConfiguredHttpsOrigin(connectSources, configuration["OpenAI:Endpoint"]);
        AddConfiguredHttpsOrigin(connectSources, configuration["OpenAI:RealtimeEndpoint"]);

        var directives = new List<string>
        {
            "default-src 'self'",
            "base-uri 'self'",
            "object-src 'none'",
            "frame-ancestors 'none'",
            "script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval'",
            "style-src 'self' 'unsafe-inline'",
            "font-src 'self' data:",
            $"img-src {string.Join(' ', imgSources)}",
            "media-src 'self' blob:",
            "worker-src 'self' blob:",
            $"connect-src {string.Join(' ', connectSources)}",
            "frame-src 'self' https://checkout.stripe.com https://js.stripe.com",
            "form-action 'self' https://checkout.stripe.com https://accounts.google.com"
        };

        if (environment.IsProduction())
        {
            directives.Add("upgrade-insecure-requests");
        }

        return string.Join("; ", directives);
    }

    /// <summary>
    /// Ochrona przed atakiem BREACH: wyłącza kompresję HTTP dla odpowiedzi z tokenami uwierzytelniania,
    /// formularzami Identity, dokumentami prywatnymi oraz konfiguracją KSeF.
    /// </summary>
    public static bool ShouldCompressResponse(PathString path) =>
        !(path.StartsWithSegments("/Account", StringComparison.OrdinalIgnoreCase)
          || path.StartsWithSegments("/signin-google", StringComparison.OrdinalIgnoreCase)
          || path.StartsWithSegments("/api/auth", StringComparison.OrdinalIgnoreCase)
          || path.StartsWithSegments("/api/ksef", StringComparison.OrdinalIgnoreCase)
          || path.StartsWithSegments("/api/private-files", StringComparison.OrdinalIgnoreCase)
          || path.StartsWithSegments("/api/invoices", StringComparison.OrdinalIgnoreCase)
          || path.StartsWithSegments("/api/contracts", StringComparison.OrdinalIgnoreCase));

    private static void AddConfiguredHttpsOrigin(List<string> target, string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var origin = uri.GetLeftPart(UriPartial.Authority);
        if (!string.IsNullOrWhiteSpace(origin) &&
            !origin.Contains(';') &&
            !origin.Contains(' ') &&
            !target.Contains(origin, StringComparer.OrdinalIgnoreCase))
        {
            target.Add(origin);
        }
    }
}

public sealed class RegistrationFeatureFlags
{
    public bool AllowOwnerSelfRegistration { get; init; }
}

internal sealed class SportRentalNpgsqlDataSourceHolder(Npgsql.NpgsqlDataSource? dataSource) : IDisposable, IAsyncDisposable
{
    public Npgsql.NpgsqlDataSource? DataSource { get; } = dataSource;

    public void Dispose() => DataSource?.Dispose();

    public ValueTask DisposeAsync() => DataSource?.DisposeAsync() ?? ValueTask.CompletedTask;
}
