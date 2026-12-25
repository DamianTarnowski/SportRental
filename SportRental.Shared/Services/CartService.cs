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
    private readonly Lock _initialization = new();
    private Task<string>? _sessionTask;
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
        lock (_initialization)
        {
            if (_loadTask.IsCompleted && !_storageLoaded)
                _loadTask = LoadCartFromStorageAsync();
            return _loadTask;
        }
    }

    public Task<string> GetHoldSessionIdAsync()
    {
        lock (_initialization)
            return _sessionTask ??= LoadHoldSessionAsync();
    }

    private async Task<string> LoadHoldSessionAsync()
    {
        try
        {
            var existing = await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", new object?[] { HOLD_SESSION_KEY });
            if (!string.IsNullOrWhiteSpace(existing))
            {
                return existing;
            }
            var fresh = Guid.NewGuid().ToString("N");
            await _jsRuntime.InvokeVoidAsync("localStorage.setItem", new object?[] { HOLD_SESSION_KEY, fresh });
            return fresh;
        }
        catch
        {
            return Guid.NewGuid().ToString("N");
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

    public Task<CartUpdateResult> AddToCartAsync(ProductDto product, int quantity = 1, DateTime? startDate = null, DateTime? endDate = null) =>
        AddItemAsync(product, quantity, startDate, endDate, null);

    public Task<CartUpdateResult> AddHourlyToCartAsync(ProductDto product, RentalPeriod period, int quantity = 1) =>
        AddItemAsync(product, quantity, period.PickupLocal, period.ReturnLocal, period.Hours);

    private async Task<CartUpdateResult> AddItemAsync(ProductDto product, int quantity, DateTime? startDate, DateTime? endDate, int? hours)
    {
        using var change = await BeginChangeAsync();
        if (quantity <= 0)
            return new ReservationRefused("Wybierz co najmniej jedną sztukę sprzętu.");
        if (startDate.HasValue && endDate.HasValue && endDate <= startDate)
            return new ReservationRefused("Zwrot musi nastąpić po odbiorze sprzętu.");

        var existing = _cart.Items.FirstOrDefault(i => i.ProductId == product.Id);
        if (existing is null && _cart.Items.Count >= CheckoutLimits.Products)
            return new ReservationRefused(CheckoutLimits.TooManyProducts);
        if (product.TenantId != Guid.Empty && !_cart.Items.Any(i => i.TenantId == product.TenantId) &&
            _cart.Items.Select(i => i.TenantId).Where(id => id != Guid.Empty).Distinct().Count() >= CheckoutLimits.Shops)
            return new ReservationRefused(CheckoutLimits.TooManyShops);

        var template = product.TenantId == Guid.Empty
            ? existing
            : _cart.Items.FirstOrDefault(i => i.TenantId == product.TenantId) ?? existing;
        if (existing is not null && quantity > int.MaxValue - existing.Quantity)
            return new ReservationRefused("Wybierz mniejszą liczbę sztuk.");
        if (hours.HasValue && template is not null &&
            (template.RentalType != RentalTypeDto.Hourly || template.HoursRented != hours ||
             template.StartDate != startDate || template.EndDate != endDate))
            return new ReservationRefused("Termin w koszyku się zmienił. Sprawdź wspólne warunki wypożyczalni.");

        // Stage the new line off-cart. A second page can start loading as soon
        // as a cart link becomes visible, even before the first hold returns.
        var draft = new Cart();
        if (existing is not null)
            draft.Items.Add(existing.Copy());
        draft.AddItem(product, quantity, template?.StartDate ?? startDate, template?.EndDate ?? endDate);
        var item = draft.Items[0];
        item.RentalType = template?.RentalType ?? (hours.HasValue ? RentalTypeDto.Hourly : RentalTypeDto.Daily);
        item.HoursRented = template is null ? hours : template.HoursRented;

        CartUpdateResult result = new CartUpdated();
        if (template is not null || (startDate.HasValue && endDate.HasValue))
            result = await ReserveDraftsAsync([item]);
        if (result is ReservationRefused)
            return result;

        if (existing is null)
            _cart.Items.Add(item);
        else
            _cart.Items[_cart.Items.IndexOf(existing)] = item;
        await PublishAsync();
        return result;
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

    public async Task<CartUpdateResult> UpdateQuantityAsync(Guid productId, int quantity)
    {
        using var change = await BeginChangeAsync();
        var item = _cart.Items.FirstOrDefault(i => i.ProductId == productId);
        if (item is null)
            return new ReservationRefused("Produktu nie ma już w koszyku.");
        if (item.Quantity == quantity)
            return new CartUpdated();
        if (quantity <= 0)
        {
            if (item.HoldId is Guid id)
                await DeleteHoldWithSessionAsync(id);
            _cart.RemoveItem(productId);
            await PublishAsync();
            return new CartUpdated();
        }

        var draft = item.Copy();
        draft.Quantity = quantity;
        return await CommitDraftsAsync([item], [draft]);
    }

    public async Task<CartUpdateResult> UpdateDatesAsync(Guid productId, DateTime startDate, DateTime endDate)
    {
        using var change = await BeginChangeAsync();
        var item = _cart.Items.FirstOrDefault(i => i.ProductId == productId);
        if (item is null)
            return new ReservationRefused("Produktu nie ma już w koszyku.");
        var hours = item.RentalType == RentalTypeDto.Hourly &&
                    RentalPeriod.FromLocal(startDate, endDate, hourly: true) is RentalPeriod period
            ? period.Hours : (int?)null;
        return await UpdateTermsAsync(ShopItems(item), startDate, endDate, item.RentalType, hours);
    }

    public async Task<CartUpdateResult> UpdateRentalTypeAsync(Guid productId, RentalTypeDto rentalType, int? hoursRented)
    {
        using var change = await BeginChangeAsync();
        var item = _cart.Items.FirstOrDefault(i => i.ProductId == productId);
        if (item is null)
            return new ReservationRefused("Produktu nie ma już w koszyku.");
        var endDate = item.EndDate;
        if (rentalType == RentalTypeDto.Hourly)
        {
            if (RentalPeriod.ByHours(item.StartDate, hoursRented ?? 0) is not RentalPeriod period)
                return new ReservationRefused(RentalPeriod.InvalidHours);
            endDate = period.ReturnLocal;
        }
        return await UpdateTermsAsync(ShopItems(item), item.StartDate, endDate, rentalType, hoursRented);
    }

    private CartItem[] ShopItems(CartItem item) => item.TenantId == Guid.Empty
        ? [item]
        : [.. _cart.Items.Where(i => i.TenantId == item.TenantId)];

    public async Task<CartUpdateResult> UpdateTenantRentalTermsAsync(
        Guid tenantId, DateTime startDate, DateTime endDate, RentalTypeDto rentalType, int? hoursRented)
    {
        using var change = await BeginChangeAsync();
        if (tenantId == Guid.Empty)
            return new ReservationRefused("Wybierz wypożyczalnię.");
        return await UpdateTermsAsync([.. _cart.Items.Where(i => i.TenantId == tenantId)],
            startDate, endDate, rentalType, hoursRented);
    }

    private Task<CartUpdateResult> UpdateTermsAsync(
        CartItem[] originals, DateTime startDate, DateTime endDate, RentalTypeDto rentalType, int? hoursRented)
    {
        var drafts = originals.Select(i => i.Copy()).ToArray();
        foreach (var draft in drafts)
        {
            draft.StartDate = startDate;
            draft.EndDate = endDate;
            draft.RentalType = rentalType;
            draft.HoursRented = rentalType == RentalTypeDto.Hourly ? hoursRented : null;
        }
        return CommitDraftsAsync(originals, drafts);
    }

    private async Task<CartUpdateResult> CommitDraftsAsync(CartItem[] originals, CartItem[] drafts)
    {
        if (drafts.Length == 0)
            return new ReservationRefused("Brak produktów tej wypożyczalni w koszyku.");
        var result = await ReserveDraftsAsync(drafts);
        if (result is ReservationRefused)
            return result;

        for (var i = 0; i < drafts.Length; i++)
        {
            var target = originals[i];
            var source = drafts[i];
            target.StartDate = source.StartDate;
            target.EndDate = source.EndDate;
            target.RentalType = source.RentalType;
            target.HoursRented = source.HoursRented;
            target.Quantity = source.Quantity;
            target.HoldId = source.HoldId;
            target.HoldExpiresAtUtc = source.HoldExpiresAtUtc;
        }
        await PublishAsync();
        return result;
    }

    private async Task<CartUpdateResult> ReserveDraftsAsync(CartItem[] drafts)
    {
        LastHoldError = null;
        var terms = drafts[0];
        var now = DateTime.UtcNow;
        var requested = RentalPeriod.ForBooking(terms.StartDate, terms.EndDate, now);
        if (requested is not RentalPeriod period)
            return new ReservationRefused(requested is RentalPeriodError error ? error.Message : "Wybierz termin.");
        if (terms.RentalType == RentalTypeDto.Hourly &&
            (!RentalPeriod.MatchesHourlyCharge(period.StartUtc, period.EndUtc, terms.HoursRented) ||
             drafts.Any(i => i.HourlyPrice is not > 0)))
            return new ReservationRefused("Sprawdź stawkę i liczbę godzin wypożyczenia.");

        if (!drafts.Any(i => i.HoldId.HasValue && i.HoldExpiresAtUtc > now))
        {
            if (await EnsureHoldsCoreAsync(drafts))
                return new CartUpdated();
            return new CartLineWithoutHold(LastHoldError ?? "Sprzęt jest w koszyku bez aktywnej rezerwacji. Sprawdź termin.");
        }

        var request = new RebookHoldsRequest(period.StartUtc, period.EndUtc, terms.RentalType,
            await GetHoldSessionIdAsync(), [.. drafts.Select(i =>
                new RebookLine(i.ProductId, i.Quantity, i.HoldExpiresAtUtc > now ? i.HoldId : null))]);
        var response = await _apiService.RebookHoldsAsync(request);
        if (response is not RebookedHolds changed)
            return response is ReservationRefused refusal
                ? refusal : new ReservationRefused("Nie udało się potwierdzić zmiany rezerwacji.");

        var holds = changed.Items.ToDictionary(i => i.ProductId);
        foreach (var draft in drafts)
        {
            draft.HoldId = holds[draft.ProductId].HoldId;
            draft.HoldExpiresAtUtc = changed.ExpiresAtUtc;
        }
        return new CartUpdated();
    }

    public async Task CompleteCheckoutAsync(Guid cartReference)
    {
        if (cartReference == Guid.Empty)
            return;

        using var change = await BeginChangeAsync();
        // Finalization has already consumed the paid holds. No DELETE is
        // needed, and a return in another tab must not discard newer items.
        if (_cart.Items.RemoveAll(i => i.PendingCheckout == cartReference) != 0)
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

    public async Task<bool> ValidateAvailabilityAsync() => await CheckAvailabilityAsync() is CartReady;

    public async Task<CartAvailability> CheckAvailabilityAsync()
    {
        using var change = await BeginChangeAsync();
        _lastUnavailableProducts = [];
        if (_cart.Items.Count == 0)
            return new CartReady();

        try
        {
            var lookup = await ReadProductsAsync(_cart.Items);
            var missing = _cart.Items.Where(item =>
                    !lookup.TryGetValue(item.ProductId, out var product) ||
                    !product.IsAvailable || product.AvailableQuantity < item.Quantity ||
                    (item.TenantId != Guid.Empty && product.TenantId != item.TenantId) ||
                    (item.RentalType == RentalTypeDto.Hourly && !product.HasHourlyRate))
                .Select(i => i.ProductId).Distinct().ToArray();
            _lastUnavailableProducts = missing;
            return missing.Length == 0 ? new CartReady() : new UnavailableProducts(missing);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or IOException)
        {
            _lastUnavailableProducts = _cart.Items.Select(i => i.ProductId).ToArray();
            return new ReservationRefused("Nie udało się potwierdzić dostępności produktów. Spróbuj ponownie.");
        }
    }

    private async Task<Dictionary<Guid, CartProduct>> ReadProductsAsync(IEnumerable<CartItem> items)
    {
        var ids = items.Select(item => item.ProductId).ToHashSet();
        var products = await _apiService.GetCartProductsAsync([.. ids]);
        Dictionary<Guid, CartProduct> lookup = [];
        foreach (var product in products)
        {
            if (product is null || !ids.Contains(product.Id) || !lookup.TryAdd(product.Id, product))
                throw new JsonException("Invalid product lookup response.");
        }
        return lookup;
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
            var candidate = item.Copy();
            success &= await EnsureHoldCoreAsync(candidate, DateTime.UtcNow);
            changed |= (item.HoldId, item.HoldExpiresAtUtc) != (candidate.HoldId, candidate.HoldExpiresAtUtc);
            item.HoldId = candidate.HoldId;
            item.HoldExpiresAtUtc = candidate.HoldExpiresAtUtc;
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
            var candidate = item.Copy();
            candidate.HoldId = refreshed?.Id;
            candidate.HoldExpiresAtUtc = refreshed?.ExpiresAtUtc;
            if (refreshed is null)
                await EnsureHoldCoreAsync(candidate, DateTime.UtcNow);
            item.HoldId = candidate.HoldId;
            item.HoldExpiresAtUtc = candidate.HoldExpiresAtUtc;
        }
        if (changed)
            await PublishAsync();
    }

    public async Task UpdateHoldExpirationsAsync(
        IReadOnlyCollection<Guid> holdIds,
        DateTime expiresAtUtc,
        Guid? cartReference = null)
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
            if (cartReference is { } id && id != Guid.Empty)
                item.PendingCheckout = id;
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
        await _changes.WaitAsync();
        using var change = new ChangeLease(_changes);
        try
        {
            var json = await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", new object?[] { CART_KEY });
            _storageLoaded = true;
            if (!string.IsNullOrEmpty(json))
            {
                var cart = JsonSerializer.Deserialize<Cart>(json);
                if (cart?.Items is { Count: > 0 } && _cart.Items.Count == 0)
                {
                    var updated = await HydrateTenantMetadataAsync(cart);
                    _cart = cart;
                    if (updated)
                        await SaveCartToStorageAsync();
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

    private async Task<bool> HydrateTenantMetadataAsync(Cart loaded)
    {
        var itemsToHydrate = loaded.Items
            .Where(item => item.TenantId == Guid.Empty || string.IsNullOrWhiteSpace(item.TenantName))
            .ToList();
        if (itemsToHydrate.Count == 0)
            return false;

        Dictionary<Guid, CartProduct> products;
        try
        {
            products = await ReadProductsAsync(itemsToHydrate);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or IOException)
        {
            // A temporary failure must not discard the cart restored from the browser.
            return false;
        }

        var changed = false;
        foreach (var item in itemsToHydrate)
        {
            if (!products.TryGetValue(item.ProductId, out var product) || product.TenantId == Guid.Empty ||
                (item.TenantId != Guid.Empty && item.TenantId != product.TenantId))
                continue;

            item.TenantId = product.TenantId;
            item.TenantName = string.IsNullOrWhiteSpace(product.TenantName)
                ? "Wypożyczalnia"
                : product.TenantName;
            item.PickupAddress = product.PickupAddress;
            item.PickupCity = product.City;
            changed = true;
        }

        return changed;
    }
}
