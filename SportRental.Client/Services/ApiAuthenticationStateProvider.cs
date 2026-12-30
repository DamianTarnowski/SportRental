using System.Net.Http.Json;
using System.Security.Claims;
using Blazored.LocalStorage;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Services;

// SEC-009: po migracji tokena do HttpOnly cookie (`__Host-sr_access_token`) ten provider
// nie zna samego JWT — podczas hydracji WASM odczytuje stan z PersistentComponentState (zero mignięcia i zero żądań 401),
// a po wygaśnięciu krótkiego cache'u pyta serwer przez bezszumowe GET /api/auth/status (200 OK dla gości i zalogowanych)
// lub klasyczne GET /api/auth/me -> POST /api/auth/refresh w starszych scenariuszach.
public class ApiAuthenticationStateProvider : AuthenticationStateProvider, IClientAuthStateNotifier
{
    private readonly HttpClient _httpClient;
    private readonly ILocalStorageService _localStorage;
    private readonly IConfiguration _configuration;
    private readonly AuthenticationState _anonymous = new(new ClaimsPrincipal(new ClaimsIdentity()));
    private readonly object _stateLock = new();
    private Task<AuthenticationState>? _cachedAuthenticationState;
    private AuthenticationState _lastKnownState;
    private DateTimeOffset _cacheExpiresAtUtc;
    private static readonly TimeSpan StateCacheDuration = TimeSpan.FromSeconds(30);

    public ApiAuthenticationStateProvider(
        HttpClient httpClient,
        ILocalStorageService localStorage,
        IConfiguration configuration)
        : this(httpClient, localStorage, configuration, persistentState: null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public ApiAuthenticationStateProvider(
        HttpClient httpClient,
        ILocalStorageService localStorage,
        IConfiguration configuration,
        PersistentComponentState? persistentState = null)
    {
        _httpClient = httpClient;
        _localStorage = localStorage;
        _configuration = configuration;
        _lastKnownState = _anonymous;

        if (persistentState is not null &&
            persistentState.TryTakeFromJson<AuthStatusResponse>(AuthStatusResponse.PersistentStateKey, out var persisted) &&
            persisted is not null)
        {
            var initialState = persisted is { Authenticated: true, User: { } user } && !string.IsNullOrWhiteSpace(user.Email)
                ? BuildAuthenticatedState(user)
                : _anonymous;
            _lastKnownState = initialState;

            // Buforujemy stan na 30 s dla gości (Authenticated == false — zero żądań sieciowych i zero błędów 401)
            // oraz dla użytkowników posiadających już CustomerId (aktywny klientowy cookie JWT).
            // Dla personelu przechodzącego z samym cookie Identity (Authenticated == true && CustomerId == null)
            // pomijamy bufor, aby pierwsze GetAuthenticationStateAsync() wywołało GET /api/auth/status (200 OK)
            // i wystawiło cookie __Host-sr_access_token z docelowym CustomerId.
            if (!persisted.Authenticated || persisted.User?.CustomerId is not null)
            {
                _cachedAuthenticationState = Task.FromResult(initialState);
                _cacheExpiresAtUtc = DateTimeOffset.UtcNow.Add(StateCacheDuration);
            }
        }
    }

    private string ApiBaseUrl => (_configuration["Api:BaseUrl"] ?? string.Empty).TrimEnd('/');

    private bool UseSilentStatusEndpoint =>
        string.Equals(_configuration["Api:UseSilentAuthStatus"], "true", StringComparison.OrdinalIgnoreCase);

    public override Task<AuthenticationState> GetAuthenticationStateAsync()
    {
        lock (_stateLock)
        {
            if (_cachedAuthenticationState is not null && DateTimeOffset.UtcNow < _cacheExpiresAtUtc)
            {
                return _cachedAuthenticationState;
            }

            _cachedAuthenticationState = LoadAuthenticationStateAsync();
            _cacheExpiresAtUtc = DateTimeOffset.UtcNow.Add(StateCacheDuration);
            return _cachedAuthenticationState;
        }
    }

    private async Task<AuthenticationState> LoadAuthenticationStateAsync()
    {
        if (UseSilentStatusEndpoint)
        {
            return await LoadViaSilentStatusAsync();
        }

        return await LoadViaLegacyMeEndpointAsync();
    }

    private async Task<AuthenticationState> LoadViaSilentStatusAsync()
    {
        try
        {
            using var response = await _httpClient.GetAsync($"{ApiBaseUrl}/api/auth/status");
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized
                    or System.Net.HttpStatusCode.Forbidden)
                {
                    await ClearLocalUserInfoAsync();
                    SetLastKnownState(_anonymous);
                    return _anonymous;
                }

                return GetLastKnownState();
            }

            var status = await response.Content.ReadFromJsonAsync<AuthStatusResponse>();
            if (status is null)
            {
                return GetLastKnownState();
            }

            await ClearLocalUserInfoAsync();
            if (!status.Authenticated || status.User is null || string.IsNullOrWhiteSpace(status.User.Email))
            {
                SetLastKnownState(_anonymous);
                return _anonymous;
            }

            var authenticated = BuildAuthenticatedState(status.User);
            SetLastKnownState(authenticated);
            return authenticated;
        }
        catch
        {
            return GetLastKnownState();
        }
    }

    private async Task<AuthenticationState> LoadViaLegacyMeEndpointAsync()
    {
        try
        {
            var response = await _httpClient.GetAsync($"{ApiBaseUrl}/api/auth/me");
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                response.Dispose();
                using var refreshResponse = await _httpClient.PostAsync(
                    $"{ApiBaseUrl}/api/auth/refresh",
                    content: null);
                if (refreshResponse.IsSuccessStatusCode)
                    response = await _httpClient.GetAsync($"{ApiBaseUrl}/api/auth/me");
                else if (refreshResponse.StatusCode is System.Net.HttpStatusCode.Unauthorized
                         or System.Net.HttpStatusCode.Forbidden)
                {
                    await ClearLocalUserInfoAsync();
                    SetLastKnownState(_anonymous);
                    return _anonymous;
                }
                else
                    return GetLastKnownState();
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized
                        or System.Net.HttpStatusCode.Forbidden)
                    {
                        await ClearLocalUserInfoAsync();
                        SetLastKnownState(_anonymous);
                        return _anonymous;
                    }

                    return GetLastKnownState();
                }

                var me = await response.Content.ReadFromJsonAsync<AuthStatusUserDto>();
                if (me is null || string.IsNullOrEmpty(me.Email))
                {
                    return GetLastKnownState();
                }

                await ClearLocalUserInfoAsync();

                var authenticated = BuildAuthenticatedState(me);
                SetLastKnownState(authenticated);
                return authenticated;
            }
        }
        catch
        {
            return GetLastKnownState();
        }
    }

    private static AuthenticationState BuildAuthenticatedState(AuthStatusUserDto me)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, me.Id ?? string.Empty),
            new(ClaimTypes.Email, me.Email!),
            new(ClaimTypes.Name, me.Email!)
        };
        foreach (var role in me.Roles ?? Array.Empty<string>())
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }
        if (me.TenantId is { } tenantId && tenantId != Guid.Empty)
        {
            claims.Add(new Claim("tenant-id", tenantId.ToString()));
        }
        if (me.CustomerId is { } customerId && customerId != Guid.Empty)
        {
            claims.Add(new Claim("customer-id", customerId.ToString()));
        }

        var identity = new ClaimsIdentity(claims, "cookie-jwt");
        return new AuthenticationState(new ClaimsPrincipal(identity));
    }

    public Task MarkUserAsAuthenticatedAsync(string? userId = null, string? email = null)
        => MarkUserAsAuthenticated(userId, email);

    public Task<bool> MarkUserAsLoggedOutAsync()
        => MarkUserAsLoggedOut();

    public async Task MarkUserAsAuthenticated(string? userId = null, string? email = null)
    {
        await ClearLocalUserInfoAsync();

        InvalidateCachedState();
#pragma warning disable BL0013
        NotifyAuthenticationStateChanged(GetAuthenticationStateAsync());
#pragma warning restore BL0013
    }

    public async Task<bool> MarkUserAsLoggedOut()
    {
        try
        {
            using var response = await _httpClient.PostAsync($"{ApiBaseUrl}/api/auth/logout", content: null);
            if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.Unauthorized)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        await ClearLocalUserInfoAsync();
        var anonymousTask = Task.FromResult(_anonymous);
        lock (_stateLock)
        {
            _cachedAuthenticationState = anonymousTask;
            _cacheExpiresAtUtc = DateTimeOffset.UtcNow.Add(StateCacheDuration);
            _lastKnownState = _anonymous;
        }
        NotifyAuthenticationStateChanged(anonymousTask);
        return true;
    }

    private void InvalidateCachedState()
    {
        lock (_stateLock)
        {
            _cachedAuthenticationState = null;
            _cacheExpiresAtUtc = default;
        }
    }

    private AuthenticationState GetLastKnownState()
    {
        lock (_stateLock)
        {
            return _lastKnownState;
        }
    }

    private void SetLastKnownState(AuthenticationState state)
    {
        lock (_stateLock)
        {
            _lastKnownState = state;
        }
    }

    private async Task ClearLocalUserInfoAsync()
    {
        try
        {
            await _localStorage.RemoveItemAsync("userId");
            await _localStorage.RemoveItemAsync("userEmail");
            await _localStorage.RemoveItemAsync("authToken");
            await _localStorage.RemoveItemAsync("refreshToken");
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException)
        {
        }
    }
}
