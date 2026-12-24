using System.Text.Json;
using Microsoft.JSInterop;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Shared.Services;

public class CartService : ICartService
{
    private readonly IJSRuntime _jsRuntime;
    private readonly IApiService _apiService;
    private Cart _cart = new();
    private const string CART_KEY = "sport-rental-cart";
    private const string HOLD_SESSION_KEY = "sport-rental-hold-session";
    private static readonly TimeSpan DefaultRefreshBeforeExpiry = TimeSpan.FromMinutes(2);
    private IReadOnlyCollection<Guid> _lastUnavailableProducts = Array.Empty<Guid>();
    private string? _holdSessionId;
    private Task _loadTask;
    private bool _storageLoaded;

    public event EventHandler? CartChanged;

    public CartService(IJSRuntime jsRuntime, IApiService apiService)
    {
        _jsRuntime = jsRuntime;
        _apiService = apiService;
        _loadTask = LoadCartFromStorageAsync();
    }

    public Task EnsureLoadedAsync()
    {
        if (!_loadTask.IsCompleted)
            return _loadTask;
        if (_storageLoaded)
            return Task.CompletedTask;

        _loadTask = LoadCartFromStorageAsync();
        return _loadTask;
    }

    public async Task<string> GetHoldSessionIdAsync()
    {
        if (!string.IsNullOrWhiteSpace(_holdSessionId)) return _holdSessionId!;
        try
        {
            var existing = await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", new object?[] { HOLD_SESSION_KEY });
            if (!string.IsNullOrWhiteSpace(existing))
            {
                _holdSessionId = existing;
                return existing;
            }
            var fresh = Guid.NewGuid().ToString("N");
            await _jsRuntime.InvokeVoidAsync("localStorage.setItem", new object?[] { HOLD_SESSION_KEY, fresh });
            _holdSessionId = fresh;
            return fresh;
        }
        catch
        {
            _holdSessionId = Guid.NewGuid().ToString("N");
            return _holdSessionId;
        }
    }

    public Cart GetCart() => _cart;
    public IReadOnlyCollection<Guid> LastUnavailableProductIds => _lastUnavailableProducts;
    public string? LastHoldError { get; private set; }

    // A renderer event and the refresh timer can interleave at every await.
    // Publish a single completed state to other pages and to localStorage.
    private readonly SemaphoreSlim _changes = new(1, 1);

    private readonly record struct ChangeLease(SemaphoreSlim Gate) : IDisposable
    {
        public void Dispose() => Gate.Release();
    }

    private async ValueTask<ChangeLease> BeginChangeAsync()
    {
        await EnsureLoadedAsync();
        await _changes.WaitAsync();
        return new ChangeLease(_changes);
    }

    private async Task PublishAsync()
    {
        await SaveCartToStorageAsync();
        CartChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task AddToCartAsync(ProductDto product, int quantity = 1, DateTime? startDate = null, DateTime? endDate = null) =>
        AddItemAsync(product, quantity, startDate, endDate, null);

    public Task AddHourlyToCartAsync(ProductDto product, RentalPeriod period, int quantity = 1) =>
        AddItemAsync(product, quantity, period.PickupLocal, period.ReturnLocal, period.Hours);

    private async Task AddItemAsync(ProductDto product, int quantity, DateTime? startDate, DateTime? endDate, int? hours)
    {
        using var change = await BeginChangeAsync();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        if (startDate.HasValue && endDate.HasValue && endDate <= startDate)
            throw new ArgumentException("End date must be later than start date.", nameof(endDate));

        var existing = _cart.Items.FirstOrDefault(i => i.ProductId == product.Id);
        var template = product.TenantId == Guid.Empty
            ? existing
            : _cart.Items.FirstOrDefault(i => i.TenantId == product.TenantId) ?? existing;
        if (existing is not null && quantity > int.MaxValue - existing.Quantity)
            throw new ArgumentOutOfRangeException(nameof(quantity));

        // Stage the new line off-cart. A second page can start loading as soon
        // as a cart link becomes visible, even before the first hold returns.
        var draft = new Cart();
        if (existing is not null)
            draft.Items.Add(existing.Copy());
        draft.AddItem(product, quantity, template?.StartDate ?? startDate, template?.EndDate ?? endDate);
        var item = draft.Items[0];
        item.RentalType = template?.RentalType ?? (hours.HasValue ? RentalTypeDto.Hourly : RentalTypeDto.Daily);
        item.HoursRented = template is null ? hours : template.HoursRented;

        if (item.HoldId is Guid holdId)
        {
            await DeleteHoldWithSessionAsync(holdId);
            item.HoldId = null;
            item.HoldExpiresAtUtc = null;
        }
        LastHoldError = null;
        if (startDate.HasValue && endDate.HasValue)
            await EnsureHoldCoreAsync(item, DateTime.UtcNow);

        if (existing is null)
            _cart.Items.Add(item);
        else
            _cart.Items[_cart.Items.IndexOf(existing)] = item;
        await PublishAsync();
    }

    public async Task RemoveFromCartAsync(Guid productId)
    {
        using var change = await BeginChangeAsync();
        // Release hold if exists
        var item = _cart.Items.FirstOrDefault(i => i.ProductId == productId);
        if (item?.HoldId is Guid hid)
        {
            await DeleteHoldWithSessionAsync(hid);
        }
        _cart.RemoveItem(productId);
        await PublishAsync();
    }

    public async Task UpdateQuantityAsync(Guid productId, int quantity)
    {
        using var change = await BeginChangeAsync();
        var item = _cart.Items.FirstOrDefault(i => i.ProductId == productId);
        if (item is null || item.Quantity == quantity)
            return;
        if (item.HoldId is Guid holdId)
        {
            await DeleteHoldWithSessionAsync(holdId);
            item.HoldId = null;
            item.HoldExpiresAtUtc = null;
        }
        _cart.UpdateQuantity(productId, quantity);
        if (quantity > 0)
            await EnsureHoldsCoreAsync([item]);
        await PublishAsync();
    }

    public async Task UpdateDatesAsync(Guid productId, DateTime startDate, DateTime endDate)
    {
        using var change = await BeginChangeAsync();
        var item = _cart.Items.FirstOrDefault(i => i.ProductId == productId);
        if (item != null)
        {
            item.StartDate = startDate;
            item.EndDate = endDate;
            // Dates changed: previous hold becomes invalid; release it
            if (item.HoldId is Guid hid)
            {
                await DeleteHoldWithSessionAsync(hid);
                item.HoldId = null;
                item.HoldExpiresAtUtc = null;
            }
            await EnsureHoldsCoreAsync([item]);
            await PublishAsync();
        }
    }

    public async Task UpdateRentalTypeAsync(Guid productId, Models.RentalTypeDto rentalType, int? hoursRented)
    {
        using var change = await BeginChangeAsync();
        var item = _cart.Items.FirstOrDefault(i => i.ProductId == productId);
        if (item != null)
        {
            item.RentalType = rentalType;
            item.HoursRented = rentalType == Models.RentalTypeDto.Hourly ? hoursRented : null;
            await PublishAsync();
        }
    }

    public async Task UpdateTenantRentalTermsAsync(
        Guid tenantId,
        DateTime startDate,
        DateTime endDate,
        Models.RentalTypeDto rentalType,
        int? hoursRented)
    {
        using var change = await BeginChangeAsync();
        if (tenantId == Guid.Empty)
            throw new ArgumentException("TenantId is required.", nameof(tenantId));
        if (endDate <= startDate)
            throw new ArgumentException("End date must be later than start date.", nameof(endDate));
        if (rentalType == Models.RentalTypeDto.Hourly && hoursRented is not (>= 1 and <= 24))
            throw new ArgumentOutOfRangeException(nameof(hoursRented), "Hourly rental must last from 1 to 24 hours.");

        var tenantItems = _cart.Items.Where(item => item.TenantId == tenantId).ToList();
        if (tenantItems.Count == 0)
            return;

        foreach (var item in tenantItems)
        {
            if (item.HoldId is Guid holdId)
                await DeleteHoldWithSessionAsync(holdId);

            item.HoldId = null;
            item.HoldExpiresAtUtc = null;
            item.StartDate = startDate;
            item.EndDate = endDate;
            item.RentalType = rentalType;
            item.HoursRented = rentalType == Models.RentalTypeDto.Hourly ? hoursRented : null;
        }

        await EnsureHoldsCoreAsync(tenantItems);
        await PublishAsync();
    }

    public async Task ClearCartAsync()
    {
        using var change = await BeginChangeAsync();
        // Release all holds
        foreach (var it in _cart.Items)
        {
            if (it.HoldId is Guid hid)
            {
                await DeleteHoldWithSessionAsync(hid);
            }
        }
        _cart.Clear();
        await PublishAsync();
    }

    public async Task<bool> ValidateAvailabilityAsync()
    {
        using var change = await BeginChangeAsync();
        _lastUnavailableProducts = Array.Empty<Guid>();

        if (_cart.Items.Count == 0)
        {
            return true;
        }

        try
        {
            var requestedIds = _cart.Items.Select(i => i.ProductId).Distinct().ToList();
            var products = await Task.WhenAll(requestedIds.Select(_apiService.GetProductAsync));
            var lookup = products.Where(p => p is not null).ToDictionary(p => p!.Id, p => p!);

            var unavailable = new HashSet<Guid>();
            foreach (var cartItem in _cart.Items)
            {
                if (!lookup.TryGetValue(cartItem.ProductId, out var product) ||
                    !product.IsAvailable ||
                    product.AvailableQuantity < cartItem.Quantity)
                {
                    unavailable.Add(cartItem.ProductId);
                }
            }

            _lastUnavailableProducts = unavailable.ToList();
            return unavailable.Count == 0;
        }
        catch
        {
            // Unable to verify availability – block checkout and require retry
            _lastUnavailableProducts = _cart.Items.Select(i => i.ProductId).ToList();
            return false;
        }
    }

    public async Task<bool> EnsureHoldsAsync()
    {
        using var change = await BeginChangeAsync();
        return await EnsureHoldsCoreAsync(_cart.Items, publishChanges: true);
    }

    private async Task<bool> EnsureHoldsCoreAsync(IEnumerable<CartItem> items, bool publishChanges = false)
    {
        LastHoldError = null;
        var success = true;
        var changed = false;
        foreach (var item in items)
        {
            var before = (item.HoldId, item.HoldExpiresAtUtc);
            success &= await EnsureHoldCoreAsync(item, DateTime.UtcNow);
            changed |= before != (item.HoldId, item.HoldExpiresAtUtc);
        }
        if (changed && publishChanges)
            await PublishAsync();
        return success;
    }

    private async Task<bool> EnsureHoldCoreAsync(CartItem item, DateTime nowUtc)
    {
        var requested = RentalPeriod.ForBooking(item.StartDate, item.EndDate, nowUtc);
        if (requested is not RentalPeriod period ||
            (item.RentalType == RentalTypeDto.Hourly &&
             (item.HourlyPrice is not > 0m || !RentalPeriod.MatchesHourlyCharge(period.StartUtc, period.EndUtc, item.HoursRented))))
        {
            LastHoldError ??= requested is RentalPeriodError error ? error.Message : "Sprawdź taryfę i liczbę godzin wypożyczenia.";
            if (item.HoldId is Guid invalidHoldId)
                await DeleteHoldWithSessionAsync(invalidHoldId);
            item.HoldId = null;
            item.HoldExpiresAtUtc = null;
            return false;
        }

        if (item.HoldId.HasValue && item.HoldExpiresAtUtc > nowUtc)
            return true;
        var response = await _apiService.CreateHoldAsync(new CreateHoldRequest
        {
            ProductId = item.ProductId,
            Quantity = item.Quantity,
            StartDateUtc = period.StartUtc,
            EndDateUtc = period.EndUtc,
            TtlMinutes = 10,
            SessionId = await GetHoldSessionIdAsync()
        });
        item.HoldId = response?.Id;
        item.HoldExpiresAtUtc = response?.ExpiresAtUtc;
        if (response is null)
            LastHoldError ??= _apiService.LastHoldError;
        return response is not null;
    }

    public async Task RefreshHoldsIfNeededAsync(TimeSpan? beforeExpiry = null)
    {
        using var change = await BeginChangeAsync();
        var refreshBy = DateTime.UtcNow + (beforeExpiry ?? DefaultRefreshBeforeExpiry);
        var changed = false;
        foreach (var item in _cart.Items)
        {
            if (item.HoldId is not Guid holdId || item.HoldExpiresAtUtc > refreshBy)
                continue;
            var sessionId = await GetHoldSessionIdAsync();
            var refreshed = await _apiService.RefreshHoldAsync(holdId, sessionId, 10);
            if (refreshed is null && item.HoldExpiresAtUtc > DateTime.UtcNow)
            {
                // A failed request may be transient. Do not lose an unexpired
                // reservation or try to book another unit against our own hold.
                continue;
            }

            changed = true;
            item.HoldId = refreshed?.Id;
            item.HoldExpiresAtUtc = refreshed?.ExpiresAtUtc;
            if (refreshed is null)
                await EnsureHoldCoreAsync(item, DateTime.UtcNow);
        }
        if (changed)
            await PublishAsync();
    }

    public async Task UpdateHoldExpirationsAsync(
        IReadOnlyCollection<Guid> holdIds,
        DateTime expiresAtUtc)
    {
        using var change = await BeginChangeAsync();
        if (holdIds.Count == 0)
            return;

        var ids = holdIds.ToHashSet();
        var changed = false;
        foreach (var item in _cart.Items)
        {
            if (item.HoldId is not Guid holdId || !ids.Contains(holdId))
                continue;

            item.HoldExpiresAtUtc = expiresAtUtc;
            changed = true;
        }

        if (!changed)
            return;

        await PublishAsync();
    }

    public async Task ReleaseHoldAsync(Guid productId)
    {
        using var change = await BeginChangeAsync();
        var it = _cart.Items.FirstOrDefault(i => i.ProductId == productId);
        if (it?.HoldId is Guid hid)
        {
            await DeleteHoldWithSessionAsync(hid);
            it.HoldId = null;
            it.HoldExpiresAtUtc = null;
            await PublishAsync();
        }
    }

    private async Task DeleteHoldWithSessionAsync(Guid holdId)
    {
        var sessionId = await GetHoldSessionIdAsync();
        await _apiService.DeleteHoldAsync(holdId, sessionId);
    }

    public async Task ReleaseAllHoldsAsync()
    {
        using var change = await BeginChangeAsync();
        foreach (var it in _cart.Items)
        {
            if (it.HoldId is Guid hid)
            {
                await DeleteHoldWithSessionAsync(hid);
                it.HoldId = null;
                it.HoldExpiresAtUtc = null;
            }
        }
        await PublishAsync();
    }

    private async Task SaveCartToStorageAsync()
    {
        try
        {
            var json = JsonSerializer.Serialize(_cart);
            await _jsRuntime.InvokeVoidAsync("localStorage.setItem", new object?[] { CART_KEY, json });
        }
        catch (Exception)
        {
            // Handle JS interop errors silently
        }
    }

    private async Task LoadCartFromStorageAsync()
    {
        try
        {
            var json = await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", new object?[] { CART_KEY });
            _storageLoaded = true;
            if (!string.IsNullOrEmpty(json))
            {
                var cart = JsonSerializer.Deserialize<Cart>(json);
                if (cart != null && _cart.Items.Count == 0)
                {
                    _cart = cart;
                    await HydrateTenantMetadataAsync();
                    CartChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }
        catch (Exception)
        {
            // JS interop may be unavailable during SSR prerendering; EnsureLoadedAsync retries on first interactive render
            // without wiping any items already added in-memory.
        }
    }

    private async Task HydrateTenantMetadataAsync()
    {
        var itemsToHydrate = _cart.Items
            .Where(item => item.TenantId == Guid.Empty || string.IsNullOrWhiteSpace(item.TenantName))
            .ToList();
        if (itemsToHydrate.Count == 0)
            return;

        var changed = false;
        foreach (var item in itemsToHydrate)
        {
            ProductDto? product;
            try
            {
                product = await _apiService.GetProductAsync(item.ProductId);
            }
            catch
            {
                continue;
            }

            if (product is null || product.TenantId == Guid.Empty)
                continue;

            item.TenantId = product.TenantId;
            item.TenantName = string.IsNullOrWhiteSpace(product.TenantName)
                ? "Wypożyczalnia"
                : product.TenantName;
            item.PickupAddress = product.PickupAddress;
            item.PickupCity = product.City;
            changed = true;
        }

        if (changed)
            await SaveCartToStorageAsync();
    }
}
