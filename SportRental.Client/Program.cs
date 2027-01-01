using Blazored.LocalStorage;
using Kombajn.Blazor.WebAssembly;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MudBlazor.Services;
using SportRental.Client.Services;
using SportRental.Shared.Services;

var builder = WebAssemblyHostBuilder.CreateDefault(args);

var apiBaseUrl = ApiBaseUrlResolver.Resolve(
    builder.HostEnvironment.BaseAddress,
    builder.Configuration["Api:BaseUrl"]);
builder.Configuration["Api:BaseUrl"] = apiBaseUrl;
builder.Configuration["Api:UseSilentAuthStatus"] = "true";

builder.Services.AddKombajnWasm(o => o.ReportErrors = true);

// SEC-009: wszystkie fetch-e przez HttpClient wysyłają credentials (HttpOnly cookie z JWT).
builder.Services.AddTransient<BrowserCredentialsHandler>();
builder.Services.AddHttpClient("SportRentalApi")
    .ConfigureHttpClient(client => client.BaseAddress = new Uri(apiBaseUrl.EndsWith('/') ? apiBaseUrl : $"{apiBaseUrl}/"))
    .AddHttpMessageHandler<BrowserCredentialsHandler>()
    .AddKombajnWasmTracking();

builder.Services.AddScoped(sp => sp.GetRequiredService<IHttpClientFactory>().CreateClient("SportRentalApi"));

builder.Services.AddBlazoredLocalStorage();

builder.Services.AddAuthorizationCore();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<AuthenticationStateProvider, ApiAuthenticationStateProvider>();
builder.Services.AddScoped<AuthService>();

builder.Services.AddMudServices(cfg => cfg.PopoverOptions.ThrowOnDuplicateProvider = false);
SportRental.Shared.Localization.PolishMudLocalizationExtensions.AddPolishMudLocalization(builder.Services);

builder.Services.AddScoped<TenantService>();
builder.Services.AddScoped<IApiService>(sp =>
{
    var svc = new ApiService(sp.GetRequiredService<HttpClient>());
    svc.SetBaseUrl(apiBaseUrl);
    return svc;
});
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddScoped<ICartService, CartService>();
builder.Services.AddScoped<IGoodsApi, GoodsApi>();
builder.Services.AddScoped<IGoodsCart, GoodsCart>();
builder.Services.AddScoped<ICustomerSessionService, CustomerSessionService>();
builder.Services.AddScoped<ClientThemeService>();
builder.Services.AddScoped<ScreenHint>();

await builder.Build().RunAsync();
