using System.Net.Http.Json;
using Blazored.LocalStorage;
using Microsoft.JSInterop;

namespace SportRental.Client.Services;

public class TenantService
{
    private readonly HttpClient _httpClient;
    private readonly ILocalStorageService _localStorage;
    private const string TENANT_KEY = "selected_tenant_id";
    private const string TENANT_NAME_KEY = "selected_tenant_name";

    public TenantService(HttpClient httpClient, ILocalStorageService localStorage)
    {
        _httpClient = httpClient;
        _localStorage = localStorage;
    }

    public async Task<List<TenantInfo>> GetAvailableTenantsAsync()
    {
        var response = await _httpClient.GetFromJsonAsync<List<TenantInfo>>("/api/tenants");
        return response ?? new List<TenantInfo>();
    }

    public async Task<string?> GetSelectedTenantIdAsync()
    {
        try
        {
            return await _localStorage.GetItemAsync<string>(TENANT_KEY);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException)
        {
            // During Static SSR / Pass 1 prerendering, browser localStorage is not connected yet.
            return null;
        }
    }

    public async Task<string?> GetSelectedTenantNameAsync()
    {
        try
        {
            return await _localStorage.GetItemAsync<string>(TENANT_NAME_KEY);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException)
        {
            return null;
        }
    }

    public async Task SetSelectedTenantAsync(string tenantId, string tenantName)
    {
        try
        {
            await _localStorage.SetItemAsync(TENANT_KEY, tenantId);
            await _localStorage.SetItemAsync(TENANT_NAME_KEY, tenantName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException)
        {
        }
    }

    public async Task ClearSelectedTenantAsync()
    {
        try
        {
            await _localStorage.RemoveItemAsync(TENANT_KEY);
            await _localStorage.RemoveItemAsync(TENANT_NAME_KEY);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException)
        {
        }
    }
}

public class TenantInfo
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? LogoUrl { get; set; }
    public string? PrimaryColor { get; set; }
    public string? SecondaryColor { get; set; }
}
