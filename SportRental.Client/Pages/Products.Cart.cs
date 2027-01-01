using MudBlazor;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Client.Pages;

public partial class Products
{
    private readonly record struct CartPosition(
        Guid Shop, string Name, int Quantity, DateTime Pickup, DateTime Return, RentalTypeDto Tariff, DateTime? Until);

    private Dictionary<Guid, CartPosition> _inCart = [];
    private StockClock _stock = default!;
    private bool _watchingCart;
    private bool _refreshingStock;
    private bool _fromSnapshot;
    private Guid? _lastAdded;

    private bool MatchesPeriod(CartPosition item) => _filters.Period is not { } period ||
        item.Pickup == period.PickupLocal && item.Return == period.ReturnLocal && item.Tariff == RentalTypeDto.Daily;

    private CartPosition? CartLine(ProductDto product)
    {
        if (!_inCart.TryGetValue(product.Id, out var item) || item.Shop != product.TenantId || !MatchesPeriod(item))
            return null;
        return item.Until > _stock.UtcNow ? item : item with { Until = null };
    }

    private bool LastUnitInCart(ProductDto product) =>
        product.FullyBooked && CartLine(product)?.Until > _stock.UtcNow;

    private string StockNote(ProductDto product) => LastUnitInCart(product)
        ? "Brak dodatkowych sztuk." : product.AvailabilityMessage ?? $"Wolne sztuki: {product.AvailableQuantity}";

    // "Only available" can remove the very card that the customer just added.
    private CartPosition? MovedToCart => !isLoading && _lastAdded is Guid id &&
        _inCart.TryGetValue(id, out var position) && position.Until > _stock.UtcNow &&
        MatchesPeriod(position) && !filteredProducts.Any(p => p.Id == id) ? position : null;

    private void ScheduleExpiry()
    {
        var now = _stock.UtcNow;
        var next = _inCart.Values.Select(item => item.Until).Where(until => until > now).Min();
        _stock.Schedule(next, () => SyncCartAsync(refresh: true));
    }

    private bool CaptureCart()
    {
        var before = _inCart;
        var now = _stock.UtcNow;
        _inCart = [];
        foreach (var item in CartService.GetCart().Items)
        {
            var expiry = item.HoldId.HasValue ? item.HoldExpiresAtUtc : null;
            _inCart[item.ProductId] = new(item.TenantId, item.ProductName, item.Quantity, item.StartDate,
                item.EndDate, item.RentalType, expiry);
        }
        ScheduleExpiry();
        // A TTL extension replaces the alarm without changing the amount in stock.
        return before.Count != _inCart.Count || _inCart.Any(pair =>
            !before.TryGetValue(pair.Key, out var old) || (old.Until > now) != (pair.Value.Until > now) ||
            (old with { Until = pair.Value.Until }) != pair.Value);
    }

    private void CartChanged(object? sender, EventArgs args)
    {
        if (!_disposed)
            _ = InvokeAsync(() => SyncCartAsync());
    }

    private async Task SyncCartAsync(bool refresh = false)
    {
        if (_disposed || _adding)
            return;
        var changed = CaptureCart();
        if (!changed && !refresh)
            return;
        if (changed && !refresh)
            _cartNotice = null;
        if (_filters.Period is not null)
        {
            var pending = RequestProductsAsync(quiet: true);
            if (!pending.IsCompleted) StateHasChanged();
            await pending;
        }
        if (!_disposed)
            StateHasChanged();
    }

    private async Task AddToCart(ProductDto product)
    {
        if (CannotAdd(product))
            return;

        var view = _lastPath;
        var period = _filters.Period;
        _adding = true;
        var submitted = false;
        _lastAdded = null;
        _cartNotice = null;
        try
        {
            await CartService.EnsureLoadedAsync();
            if (_disposed || view != _lastPath || _periodError is not null)
                return;
            var existing = CartService.GetCart().Items.FirstOrDefault(item => item.TenantId == product.TenantId);
            if (existing is not null && period is not null &&
                (existing.StartDate != period.PickupLocal || existing.EndDate != period.ReturnLocal ||
                 existing.RentalType != RentalTypeDto.Daily))
            {
                _cartNotice = $"W koszyku jest już sprzęt z {TenantDisplayName(product)} na inny termin lub w taryfie godzinowej. Zmień warunki dla całej wypożyczalni w koszyku.";
                return;
            }
            if (existing?.RentalType == RentalTypeDto.Hourly && product.HourlyPrice is not > 0)
            {
                _cartNotice = "Ten sprzęt jest dostępny tylko na dni. Zmień taryfę tej wypożyczalni w koszyku.";
                return;
            }

            if (existing is null && period is null)
            {
                period = await ApiService.GetFirstPeriodAsync(product.Id) ?? RentalPeriod.Usual(PolishRentalTime.FromUtc(_stock.UtcNow));
                if (_disposed || view != _lastPath) return;
            }
            var pickup = existing?.StartDate ?? period?.PickupLocal;
            var dropoff = existing?.EndDate ?? period?.ReturnLocal;
            if (RentalPeriod.ForBooking(pickup, dropoff, _stock.UtcNow) is RentalPeriodError error)
            {
                Snackbar.Add(error.Message, Severity.Warning);
                return;
            }

            submitted = true;
            var update = await CartService.AddToCartAsync(product, 1, pickup, dropoff);
            if (_disposed || view != _lastPath) return;
            if (update.Problem is { } message)
            {
                Snackbar.Add(message, Severity.Error);
                return;
            }
            var added = CartService.GetCart().Items.FirstOrDefault(item => item.ProductId == product.Id);
            if (added?.HoldId is null)
            {
                Snackbar.Add("Koszyk się zmienił. Sprawdź aktualną rezerwację.", Severity.Warning);
                return;
            }

            _lastAdded = added.ProductId;
        }
        catch (Exception)
        {
            if (_disposed || view != _lastPath) return;
            Snackbar.Add($"Nie udało się dodać produktu {product.Name} do koszyka. Spróbuj ponownie.", Severity.Error);
        }
        finally
        {
            _adding = false;
            if (!_disposed)
                await SyncCartAsync(refresh: submitted);
        }
    }
}
