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
    private Guid? _lastAdded;

    private CartPosition? CartLine(ProductDto product)
    {
        if (!_inCart.TryGetValue(product.Id, out var item) || item.Shop != product.TenantId)
            return null;
        return _filters.Period is not { } period ||
            item.Pickup == period.PickupLocal && item.Return == period.ReturnLocal && item.Tariff == RentalTypeDto.Daily
                ? item : null;
    }

    private bool LastUnitInCart(ProductDto product) =>
        product.FullyBooked && CartLine(product)?.Until > _stock.UtcNow;

    private string StockNote(ProductDto product) => LastUnitInCart(product)
        ? "Brak dodatkowych sztuk." : product.AvailabilityMessage ?? $"Wolne sztuki: {product.AvailableQuantity}";

    // "Only available" can remove the very card that the customer just added.
    private CartPosition? MovedToCart => !isLoading && _lastAdded is Guid id &&
        _inCart.TryGetValue(id, out var position) && !filteredProducts.Any(p => p.Id == id) ? position : null;

    private bool CaptureCart()
    {
        var before = _inCart;
        var now = _stock.UtcNow;
        DateTime? next = null;
        _inCart = [];
        foreach (var item in CartService.GetCart().Items)
        {
            var expiry = item.HoldId.HasValue && item.HoldExpiresAtUtc > now ? item.HoldExpiresAtUtc : null;
            _inCart[item.ProductId] = new(item.TenantId, item.ProductName, item.Quantity, item.StartDate,
                item.EndDate, item.RentalType, expiry);
            if (expiry.HasValue && (!next.HasValue || expiry < next))
                next = expiry;
        }
        _stock.Schedule(next, () => SyncCartAsync(refresh: true));
        // A TTL extension replaces the alarm without changing the amount in stock.
        return before.Count != _inCart.Count || _inCart.Any(pair =>
            !before.TryGetValue(pair.Key, out var old) || old.Until.HasValue != pair.Value.Until.HasValue ||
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
        if (_filters.Period is not null)
            await RequestProductsAsync(quiet: true);
        if (!_disposed)
            StateHasChanged();
    }

    private async Task AddToCart(ProductDto product)
    {
        if (CannotAdd(product))
            return;

        _adding = true;
        var submitted = false;
        _lastAdded = null;
        _cartNotice = null;
        try
        {
            await CartService.EnsureLoadedAsync();
            var existing = CartService.GetCart().Items.FirstOrDefault(item => item.TenantId == product.TenantId);
            var period = _filters.Period;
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

            var today = PolishRentalTime.TodayLocal;
            var pickup = existing?.StartDate ?? period?.PickupLocal ?? today.AddDays(1).AddHours(9);
            var dropoff = existing?.EndDate ?? period?.ReturnLocal ?? today.AddDays(2).AddHours(17);
            if (RentalPeriod.ForBooking(pickup, dropoff, DateTime.UtcNow) is RentalPeriodError error)
            {
                Snackbar.Add(error.Message, Severity.Warning);
                return;
            }

            submitted = true;
            var update = await CartService.AddToCartAsync(product, 1, pickup, dropoff);
            if (_disposed) return;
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
