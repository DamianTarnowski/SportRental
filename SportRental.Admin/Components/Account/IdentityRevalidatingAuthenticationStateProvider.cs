using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Identity;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Admin.Components.Account;

internal sealed class IdentityRevalidatingAuthenticationStateProvider
    : RevalidatingServerAuthenticationStateProvider, IClientAuthStateNotifier
{
    private static readonly AuthenticationState Anonymous = new(new ClaimsPrincipal(new ClaimsIdentity()));

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly HttpClient _httpClient;
    private readonly IOptions<IdentityOptions> _options;
    private readonly PersistentComponentState _persistentState;
    private readonly PersistingComponentStateSubscription _subscription;
    private Task<AuthenticationState>? _authenticationStateTask;

    public IdentityRevalidatingAuthenticationStateProvider(
        ILoggerFactory loggerFactory,
        IServiceScopeFactory scopeFactory,
        HttpClient httpClient,
        IOptions<IdentityOptions> options,
        PersistentComponentState persistentState)
        : base(loggerFactory)
    {
        _scopeFactory = scopeFactory;
        _httpClient = httpClient;
        _options = options;
        _persistentState = persistentState;
        AuthenticationStateChanged += OnAuthenticationStateChanged;
        _subscription = _persistentState.RegisterOnPersisting(OnPersistingAsync, RenderMode.InteractiveWebAssembly);
    }

    private void OnAuthenticationStateChanged(Task<AuthenticationState> task) =>
        _authenticationStateTask = task;

    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(30);

    protected override async Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState, CancellationToken cancellationToken)
    {
        var identity = authenticationState.User.Identity;
        if (identity is null || !identity.IsAuthenticated)
            return false;

        // JWT cookie sessions (Client / Guest) validate lifetime on token parse rather than Identity SecurityStamp.
        if (!string.Equals(identity.AuthenticationType, IdentityConstants.ApplicationScheme, StringComparison.Ordinal))
            return true;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        return await ValidateSecurityStampAsync(userManager, authenticationState.User);
    }

    private async Task<bool> ValidateSecurityStampAsync(UserManager<ApplicationUser> userManager, ClaimsPrincipal principal)
    {
        var user = await userManager.GetUserAsync(principal);
        if (user is null)
            return false;

        if (!userManager.SupportsUserSecurityStamp)
            return true;

        var principalStamp = principal.FindFirstValue(_options.Value.ClaimsIdentity.SecurityStampClaimType);
        var userStamp = await userManager.GetSecurityStampAsync(user);
        return principalStamp == userStamp;
    }

    private async Task OnPersistingAsync()
    {
        try
        {
            if (_authenticationStateTask is null)
            {
                return;
            }

            var authState = await _authenticationStateTask;
            var principal = authState.User;
            if (principal.Identity?.IsAuthenticated != true)
            {
                _persistentState.PersistAsJson(AuthStatusResponse.PersistentStateKey, new AuthStatusResponse(false, null));
                return;
            }

            var email = principal.FindFirstValue(ClaimTypes.Email) ?? principal.Identity.Name;
            var roles = principal.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray();
            var hasCustomerClaim = Guid.TryParse(principal.FindFirstValue("customer-id"), out var customerId) && customerId != Guid.Empty;
            var canUseClient = hasCustomerClaim || roles.Any(r =>
                string.Equals(r, RoleNames.Client, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r, "Customer", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r, RoleNames.Owner, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(r, RoleNames.SuperAdmin, StringComparison.OrdinalIgnoreCase));

            if (string.IsNullOrWhiteSpace(email) || !canUseClient)
            {
                _persistentState.PersistAsJson(AuthStatusResponse.PersistentStateKey, new AuthStatusResponse(false, null));
                return;
            }

            Guid? tenantId = Guid.TryParse(principal.FindFirstValue("tenant-id"), out var tid) && tid != Guid.Empty ? tid : null;
            _persistentState.PersistAsJson(
                AuthStatusResponse.PersistentStateKey,
                new AuthStatusResponse(
                    Authenticated: true,
                    User: new AuthStatusUserDto(
                        Id: principal.FindFirstValue(ClaimTypes.NameIdentifier),
                        Email: email,
                        TenantId: tenantId,
                        CustomerId: hasCustomerClaim ? customerId : null,
                        Roles: roles)));
        }
        catch
        {
            // Prerender nie może przerwać odpowiedzi HTML przy rozłączonym obwodzie lub wygasłym stanie.
        }
    }

    public async Task MarkUserAsAuthenticatedAsync(string? userId = null, string? email = null)
    {
        try
        {
            using var response = await _httpClient.GetAsync("/api/auth/status");
            if (response.IsSuccessStatusCode)
            {
                var status = await response.Content.ReadFromJsonAsync<AuthStatusResponse>();
                if (status is { Authenticated: true, User: { } me } && !string.IsNullOrWhiteSpace(me.Email))
                {
                    var claims = new List<Claim>
                    {
                        new(ClaimTypes.NameIdentifier, me.Id ?? userId ?? string.Empty),
                        new(ClaimTypes.Email, me.Email),
                        new(ClaimTypes.Name, me.Email)
                    };
                    foreach (var role in me.Roles ?? [])
                        claims.Add(new Claim(ClaimTypes.Role, role));
                    if (me.TenantId is { } tid && tid != Guid.Empty)
                        claims.Add(new Claim("tenant-id", tid.ToString()));
                    if (me.CustomerId is { } cid && cid != Guid.Empty)
                        claims.Add(new Claim("customer-id", cid.ToString()));

                    SetAuthenticationState(Task.FromResult(
                        new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(claims, "cookie-jwt")))));
                }
            }
        }
        catch
        {
        }
    }

    public async Task<bool> MarkUserAsLoggedOutAsync()
    {
        try
        {
            using var response = await _httpClient.PostAsync("/api/auth/logout", content: null);
            if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.Unauthorized)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        SetAuthenticationState(Task.FromResult(Anonymous));
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            AuthenticationStateChanged -= OnAuthenticationStateChanged;
            _subscription.Dispose();
        }

        base.Dispose(disposing);
    }
}
