using System.Text.Json;
using Microsoft.JSInterop;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Shared.Services;

public partial class CartService : ICartService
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

    public Task<CartUpdateResult> AddToCartAsync(ProductDto product, int quantity = 1, DateTime? startDate = null, DateTime? endDate = null) =>
        AddItemAsync(product, quantity, startDate, endDate, null);

    public Task<CartUpdateResult> AddHourlyToCartAsync(ProductDto product, RentalPeriod period, int quantity = 1) =>
        AddItemAsync(product, quantity, period.PickupLocal, period.ReturnLocal, period.Hours);

    private async Task<CartUpdateResult> AddItemAsync(ProductDto product, int quantity, DateTime? startDate, DateTime? endDate, int? hours)
    {
        var displayedCart = _cart;
        await using var change = await BeginChangeAsync();
        if (!change.Ready) return StorageBusy;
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
        if (!ReferenceEquals(displayedCart, _cart) && template is not null && startDate.HasValue &&
            (template.StartDate != startDate || template.EndDate != endDate ||
             (template.RentalType == RentalTypeDto.Hourly) != hours.HasValue))
            return new ReservationRefused("Termin lub taryfa zostały zmienione w innym oknie. Sprawdź wspólne warunki wypożyczalni.");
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
        return await PublishAsync(result);
    }

    public Task<CartUpdateResult> RemoveFromCartAsync(Guid productId) => UpdateQuantityAsync(productId, 0);

    public Task<CartUpdateResult> UpdateQuantityAsync(Guid productId, int quantity) =>
        ChangeQuantityAsync(productId, _ => quantity);

    public Task<CartUpdateResult> AdjustQuantityAsync(Guid productId, int delta) =>
        ChangeQuantityAsync(productId, current => (long)current + delta);

    private async Task<CartUpdateResult> ChangeQuantityAsync(Guid productId, Func<int, long> apply)
    {
        await using var change = await BeginChangeAsync();
        if (!change.Ready) return StorageBusy;

        var item = _cart.Items.FirstOrDefault(i => i.ProductId == productId);
        if (item is null)
            return new ReservationRefused("Produktu nie ma już w koszyku.");
        var quantity = apply(item.Quantity);
        if (quantity > int.MaxValue)
            return new ReservationRefused("Wybierz mniejszą liczbę sztuk.");
        if (item.Quantity == quantity)
            return new CartUpdated();
        if (quantity <= 0)
        {
            if (!await TryReleaseAsync(item))
                return new ReservationRefused(LastHoldError!);
            _cart.RemoveItem(productId);
            return await PublishAsync();
        }

        var draft = item.Copy();
        draft.Quantity = (int)quantity;
        return await CommitDraftsAsync([item], [draft]);
    }

    public async Task<CartUpdateResult> UpdateDatesAsync(Guid productId, DateTime startDate, DateTime endDate)
    {
        await using var change = await BeginChangeAsync();
        if (!change.Ready) return StorageBusy;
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
        await using var change = await BeginChangeAsync();
        if (!change.Ready) return StorageBusy;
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
        await using var change = await BeginChangeAsync();
        if (!change.Ready) return StorageBusy;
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
        return await PublishAsync(result);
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

        foreach (var line in request.Items)
            if (line.PreviousHoldId is Guid previous)
                _holds.Consumed.Add(previous);
        var holds = changed.Items.ToDictionary(i => i.ProductId);
        foreach (var draft in drafts)
        {
            var replacement = holds[draft.ProductId].HoldId;
            _holds.Created.Add(replacement);
            draft.HoldId = replacement;
            draft.HoldExpiresAtUtc = changed.ExpiresAtUtc;
        }
        return new CartUpdated();
    }

    public async Task<CartUpdateResult> CompleteCheckoutAsync(Guid cartReference)
    {
        if (cartReference == Guid.Empty)
            return new CartUpdated();

        await using var change = await BeginChangeAsync();
        if (!change.Ready) return StorageBusy;
        // Finalization has already consumed the paid holds. No DELETE is
        // needed, and a return in another tab must not discard newer items.
        _holds.PaidOrder = cartReference;
        return _cart.Items.RemoveAll(i => i.HoldId.HasValue && i.PendingCheckout == cartReference) != 0
            ? await PublishAsync()
            : new CartUpdated();
    }

    public async Task SettlePaidAsync()
    {
        await EnsureLoadedAsync();
        foreach (var payment in _cart.Items.Select(i => i.PendingCheckout).OfType<Guid>().Distinct().ToList())
        {
            if (await _apiService.IsCheckoutPaidAsync(payment))
                await CompleteCheckoutAsync(payment);
        }
    }

    public Task<CartUpdateResult> ClearCartAsync() => ReleaseAsync(remove: true);

    public async Task<bool> ValidateAvailabilityAsync() => await CheckAvailabilityAsync() is CartReady;

    public async Task<CartAvailability> CheckAvailabilityAsync()
    {
        await using var change = await BeginChangeAsync();
        if (!change.Ready) return StorageBusy;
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
        await using var change = await BeginChangeAsync();
        if (!change.Ready) return false;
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
        if (changed && publishChanges && await PublishAsync() is ReservationRefused)
            return false;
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
            if (item.HoldId is Guid invalidHoldId && await DeleteHoldWithSessionAsync(invalidHoldId))
            {
                _holds.Consumed.Add(invalidHoldId);
                item.HoldId = null;
                item.HoldExpiresAtUtc = null;
            }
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
        else
            _holds.Created.Add(response.Id);
        return response is not null;
    }

    public async Task RefreshHoldsIfNeededAsync(TimeSpan? beforeExpiry = null)
    {
        await using var change = await BeginChangeAsync();
        if (!change.Ready) return;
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

    public async Task<CartUpdateResult> UpdateHoldExpirationsAsync(
        IReadOnlyCollection<Guid> holdIds,
        DateTime expiresAtUtc,
        Guid? cartReference = null)
    {
        await using var change = await BeginChangeAsync();
        if (!change.Ready) return StorageBusy;
        if (holdIds.Count == 0)
            return new CartUpdated();

        var ids = holdIds.ToHashSet();
        var changed = false;
        foreach (var item in _cart.Items)
        {
            if (item.HoldId is not Guid holdId || !ids.Contains(holdId))
                continue;

            item.HoldExpiresAtUtc = expiresAtUtc;
            if (cartReference is { } id && id != Guid.Empty)
                item.PendingCheckout = id;
            _holds.Extensions[holdId] = (expiresAtUtc, item.PendingCheckout);
            changed = true;
        }

        return changed ? await PublishAsync() : new CartUpdated();
    }

    public Task<CartUpdateResult> ReleaseHoldAsync(Guid productId) => ReleaseAsync(productId);

    public Task<CartUpdateResult> ReleaseAllHoldsAsync() => ReleaseAsync();

    private async Task<CartUpdateResult> ReleaseAsync(Guid? productId = null, bool remove = false)
    {
        await using var change = await BeginChangeAsync();
        if (!change.Ready) return StorageBusy;
        LastHoldError = null;
        var changed = false;
        foreach (var item in _cart.Items.ToArray())
        {
            if (productId.HasValue && item.ProductId != productId || !remove && !item.HoldId.HasValue)
                continue;
            if (!await TryReleaseAsync(item))
                continue;
            if (remove)
                _cart.RemoveItem(item.ProductId);
            changed = true;
        }

        CartUpdateResult outcome = LastHoldError is { } problem ? new ReservationRefused(problem) : new CartUpdated();
        return changed ? await PublishAsync(outcome) : outcome;
    }

    private async Task<bool> TryReleaseAsync(CartItem item)
    {
        if (item.HoldId is not Guid id)
            return true;
        // The browser's clock may be ahead, or another tab may have bound
        // this hold to a payment since the last local expiry was read.
        if (!await DeleteHoldWithSessionAsync(id))
        {
            LastHoldError = _apiService.LastHoldError ??
                "Nie udało się zwolnić rezerwacji. Sprawdź stan płatności i spróbuj ponownie.";
            return false;
        }
        _holds.Consumed.Add(id);
        item.HoldId = null;
        item.HoldExpiresAtUtc = null;
        return true;
    }

    private async Task<bool> DeleteHoldWithSessionAsync(Guid holdId) =>
        await _apiService.DeleteHoldAsync(holdId, await GetHoldSessionIdAsync());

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
