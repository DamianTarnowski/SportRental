using SportRental.Shared.Models;

namespace SportRental.Client.Pages;

public partial class ProductDetails
{
    // CartService can update a line in place. Keep the last rendered values
    // separately so changes from another tab can invalidate the stock preview.
    private readonly record struct CartReservation(Guid? Id, DateTime? Expiry, int Quantity);
    private CartReservation? _reservation;
    private CartItem? _cartTemplate;
    private CancellationTokenSource? _expiryWatch;
    private bool _cartChangedWhileBusy;
    private TimeSpan _stockClockOffset;
    private DateTime UtcNow => Clock.GetUtcNow().UtcDateTime + _stockClockOffset;

    // A customer device may be minutes ahead or behind. Use the same timestamp
    // as the stock query, never the older timestamp from prerendered HTML.
    private void ObserveStockTime(ProductDto? offer)
    {
        if (offer?.StockCheckedAtUtc is not { } asOf)
            return;
        _stockClockOffset = asOf - Clock.GetUtcNow().UtcDateTime;
        if (_reservation.HasValue)
            TrackReservation(restart: true);
    }

    private void TrackReservation(bool restart = false)
    {
        CartReservation? current = ProductLine is { } line
            ? new CartReservation(line.HoldExpiresAtUtc > UtcNow ? line.HoldId : null, line.HoldExpiresAtUtc, line.Quantity)
            : null;
        if (!restart && current == _reservation)
            return;
        StopWatching();
        _reservation = current;
        if (current is { Id: not null, Expiry: DateTime expiry } && expiry > UtcNow)
            _ = WatchExpiryAsync(expiry);
    }

    private CartItem? ProductLine => product is not { } current ? null :
        CartService.GetCart().Items.FirstOrDefault(line =>
            line.ProductId == current.Id && line.TenantId == current.TenantId);

    private int HeldQuantity => _reservation is { Id: Guid hold } && _period is { } period &&
        _periodError is null && !HourlyRateMissing && ProductLine is { } line &&
        line.HoldId == hold && line.HoldExpiresAtUtc > UtcNow &&
        line.StartDate == period.PickupLocal && line.EndDate == period.ReturnLocal &&
        line.RentalType == (RentalTypeDto)selectedRentalType
            ? line.Quantity : 0;

    // Adding an unconfirmed line again would silently increase its quantity.
    private bool NeedsConfirmation => _reservation.HasValue && ProductLine is { } item &&
        (item.HoldId is null || item.HoldExpiresAtUtc is not { } until || until <= UtcNow);

    private void StopWatching()
    {
        var watch = _expiryWatch;
        _expiryWatch = null;
        watch?.Cancel();
    }

    private async Task WatchExpiryAsync(DateTime expiry)
    {
        using var watch = new CancellationTokenSource();
        _expiryWatch = watch;
        try
        {
            // Only wake up when the displayed reservation expires. A cart refresh
            // in another tab replaces this wait. Browsing never renews the hold.
            while (expiry > UtcNow)
            {
                var delay = (expiry - UtcNow).TotalMilliseconds;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(delay), 1, 86_400_000)),
                    Clock, watch.Token);
            }
            if (_disposed || _expiryWatch != watch || !NeedsConfirmation)
                return;
            if (_adding || isLoading)
            {
                _cartChangedWhileBusy = true;
                return;
            }
            _expiryWatch = null;
            var version = _loadVersion;
            await ApplyCartTermsAsync(version);
            if (!_disposed && version == _loadVersion)
                StateHasChanged();
        }
        catch (OperationCanceledException) when (watch.IsCancellationRequested) { }
        finally
        {
            if (_expiryWatch == watch)
                _expiryWatch = null;
        }
    }

    private void CartChanged(object? sender, EventArgs args)
    {
        if (_disposed)
            return;

        _ = InvokeAsync(async () =>
        {
            if (_disposed)
                return;
            if (_adding || isLoading)
            {
                _cartChangedWhileBusy = true;
                return;
            }
            if (product is null)
                return;
            await ApplyCartTermsAsync(_loadVersion, justLoaded: true);
            if (!_disposed) StateHasChanged();
        });
    }

    private Task CatchUpWithCartAsync() =>
        _cartChangedWhileBusy && !_disposed && !isLoading && !_adding && product is not null
            ? ApplyCartTermsAsync(_loadVersion) : Task.CompletedTask;

    private Task PreviewCartTermsAsync()
    {
        // Unlike a form event, a timer or another tab does not render for us
        // while the query is pending. Disable the old controls immediately.
        var request = DatesChangedAsync();
        if (!request.IsCompleted && !_disposed)
            StateHasChanged();
        return request;
    }

    private async Task ApplyCartTermsAsync(int version, bool justLoaded = false, bool fromSnapshot = false)
    {
        await CartService.EnsureLoadedAsync();
        if (_disposed || version != _loadVersion || product is not { } current)
            return;

        var changedWhileBusy = _cartChangedWhileBusy;
        _cartChangedWhileBusy = false;
        var previous = _reservation;
        TrackReservation();

        _cartTemplate = CartService.GetCart().Items.FirstOrDefault(item => item.TenantId == current.TenantId);
        if (_cartTemplate is not { } template)
        {
            if (previous.HasValue || !justLoaded || changedWhileBusy)
                await PreviewCartTermsAsync();
            return;
        }

        // Extending the same reservation does not affect the number of free units.
        var sameStock = previous?.Id == _reservation?.Id && previous?.Quantity == _reservation?.Quantity;
        var freshLoad = isLoading && !NeedsConfirmation && (!fromSnapshot || !_reservation.HasValue);
        if (justLoaded && !changedWhileBusy && (sameStock || freshLoad) &&
            _periodError is null && _period is { } currentPeriod &&
            currentPeriod.PickupLocal == template.StartDate && currentPeriod.ReturnLocal == template.EndDate &&
            (RentalTypeDto)selectedRentalType == template.RentalType &&
            (template.RentalType != RentalTypeDto.Hourly || selectedHours == template.HoursRented))
            return;

        startDate = template.StartDate;
        endDate = template.EndDate;
        selectedRentalType = (int)template.RentalType;
        selectedHours = template.HoursRented ?? 1;
        await PreviewCartTermsAsync();
    }
}
