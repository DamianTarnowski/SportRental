using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using SportRental.Infrastructure.Data;
using SportRental.Shared.Services;

namespace SportRental.Admin.Components.Account;

internal sealed class IdentityRevalidatingAuthenticationStateProvider(
        ILoggerFactory loggerFactory,
        IServiceScopeFactory scopeFactory,
        IOptions<IdentityOptions> options)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory), IClientAuthStateNotifier
{
    private static readonly AuthenticationState Anonymous = new(new ClaimsPrincipal(new ClaimsIdentity()));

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

        await using var scope = scopeFactory.CreateAsyncScope();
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

        var principalStamp = principal.FindFirstValue(options.Value.ClaimsIdentity.SecurityStampClaimType);
        var userStamp = await userManager.GetSecurityStampAsync(user);
        return principalStamp == userStamp;
    }

    public async Task MarkUserAsAuthenticatedAsync(string? userId = null, string? email = null)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var httpClient = scope.ServiceProvider.GetService<HttpClient>();
            if (httpClient is not null)
            {
                using var response = await httpClient.GetAsync("/api/auth/me");
                if (response.IsSuccessStatusCode)
                {
                    var me = await response.Content.ReadFromJsonAsync<MeDto>();
                    if (me is not null && !string.IsNullOrWhiteSpace(me.Email))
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
                        return;
                    }
                }
            }
        }
        catch
        {
        }

        if (!string.IsNullOrWhiteSpace(email))
        {
            var fallbackClaims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, userId ?? string.Empty),
                new(ClaimTypes.Email, email),
                new(ClaimTypes.Name, email)
            };
            SetAuthenticationState(Task.FromResult(
                new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(fallbackClaims, "cookie-jwt")))));
        }
    }

    public async Task MarkUserAsLoggedOutAsync()
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var httpClient = scope.ServiceProvider.GetService<HttpClient>();
            if (httpClient is not null)
                await httpClient.PostAsync("/api/auth/logout", content: null);
        }
        catch
        {
        }

        SetAuthenticationState(Task.FromResult(Anonymous));
    }

    private sealed record MeDto(string? Id, string? Email, Guid? TenantId, Guid? CustomerId, string[]? Roles);
}
