using System.Text.Json;
using Microsoft.JSInterop;
using SportRental.Shared.Models;

namespace SportRental.Shared.Services;

public partial class CartService : IAsyncDisposable
{
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly string _observer = Guid.NewGuid().ToString("N");
    private readonly HashSet<Guid> _previousHolds = [];
    private DotNetObjectReference<CartService>? _callback;
    private bool _watching;
    private bool _disposed;
    private string? _lastStored;
    private string? _ticket;
    private static readonly ReservationRefused StorageBusy =
        new("Koszyk jest aktualizowany w innym oknie. Sprawdź jego zawartość i spróbuj ponownie.");
    private static readonly CartNotPersisted WindowOnly =
        new("Zmiana jest widoczna tylko w tym oknie. Przeglądarka nie zapisała koszyka.");

    private sealed record StoredCart(string? Raw);

    private readonly record struct ChangeLease(CartService? Owner) : IAsyncDisposable
    {
        public bool Ready => Owner is not null;
        public ValueTask DisposeAsync() => Owner?.EndChangeAsync() ?? ValueTask.CompletedTask;
    }

    private static bool InteropUnavailable(Exception ex) =>
        ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException;

    // Serialize the renderer and the renewal timer locally, then serialize
    // cooperating browser tabs. Never make a stock request from a stale cart.
    private async ValueTask<ChangeLease> BeginChangeAsync()
    {
        await EnsureLoadedAsync();
        await _changes.WaitAsync();
        var entered = false;
        try
        {
            if (_disposed || !_storageLoaded)
                return default;
            if (_watching)
            {
                _ticket = Guid.NewGuid().ToString("N");
                var current = await _jsRuntime.InvokeAsync<StoredCart?>("srCart.begin", _observer, _ticket);
                if (current is null)
                    return default;
                await ReceiveAsync(current.Raw);
                _previousHolds.Clear();
                foreach (var item in _cart.Items)
                    if (item.HoldId is Guid id)
                        _previousHolds.Add(id);
            }
            if (_disposed)
                return default;
            entered = true;
            return new ChangeLease(this);
        }
        catch (Exception ex) when (InteropUnavailable(ex))
        {
            return default;
        }
        finally
        {
            if (!entered)
            {
                LastHoldError = StorageBusy.Message;
                await EndChangeAsync();
            }
        }
    }

    private async ValueTask ReleaseTicketAsync()
    {
        var ticket = _ticket;
        _ticket = null;
        try
        {
            if (ticket is not null)
                await _jsRuntime.InvokeVoidAsync("srCart.release", ticket);
        }
        catch (Exception ex) when (InteropUnavailable(ex))
        {
            // The browser also releases a lease on navigation or timeout.
        }
    }

    private async ValueTask EndChangeAsync()
    {
        try
        {
            await ReleaseTicketAsync();
        }
        finally
        {
            _changes.Release();
        }
    }

    private async Task<CartUpdateResult> PublishAsync(CartUpdateResult? result = null)
    {
        if (_watching)
        {
            var json = JsonSerializer.Serialize(_cart);
            try
            {
                if (!await _jsRuntime.InvokeAsync<bool>("srCart.commit", _ticket, json))
                    return await RecoverAfterConflictAsync();
                _lastStored = json;
            }
            catch (Exception ex) when (InteropUnavailable(ex))
            {
                // Storage may become read-only after loading. Do not silently
                // overwrite the unsaved cart on the next storage notification.
                await DisconnectAsync();
            }
        }
        CartChanged?.Invoke(this, EventArgs.Empty);
        return _watching ? result ?? new CartUpdated() : WindowOnly;
    }

    // Only a definitive false means that storage rejected our write.
    // A disconnected renderer could have persisted it before losing the reply.
    private async Task<CartUpdateResult> RecoverAfterConflictAsync()
    {
        var held = _cart.Items.Select(i => i.HoldId).OfType<Guid>().ToHashSet();
        await ReleaseTicketAsync();
        _ticket = Guid.NewGuid().ToString("N");
        LastHoldError = StorageBusy.Message;
        try
        {
            var lease = await _jsRuntime.InvokeAsync<StoredCart?>("srCart.begin", _observer, _ticket);
            var raw = lease is null
                ? await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", CART_KEY)
                : lease.Raw;
            var saved = ReadCart(raw);

            // Never undo another tab's work. Only release holds obtained by
            // this failed edit and absent from the latest browser snapshot.
            foreach (var id in held)
                if (!_previousHolds.Contains(id) && !saved.Items.Any(item => item.HoldId == id))
                    await DeleteHoldWithSessionAsync(id);

            // Removing a line or rebooking consumes the old id on the server.
            // Keep the other cart's lines but don't restore a dead reservation.
            var repaired = false;
            foreach (var item in saved.Items)
            {
                if (item.HoldId is not Guid old || held.Contains(old) || !_previousHolds.Contains(old))
                    continue;
                item.HoldId = null;
                item.HoldExpiresAtUtc = null;
                repaired = true;
            }
            if (repaired && lease is not null)
            {
                var json = JsonSerializer.Serialize(saved);
                if (await _jsRuntime.InvokeAsync<bool>("srCart.commit", _ticket, json))
                    raw = json;
                else
                {
                    raw = await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", CART_KEY);
                    saved = ReadCart(raw);
                }
            }
            await AdoptAsync(saved, raw);
        }
        catch (Exception ex) when (InteropUnavailable(ex))
        {
            // No second stock operation or speculative deletion on disconnection.
            _lastStored = null;
        }
        return StorageBusy;
    }

    private async Task LoadCartFromStorageAsync()
    {
        await _changes.WaitAsync();
        try
        {
            if (_disposed)
                return;
            _callback ??= DotNetObjectReference.Create(this);
            var current = await _jsRuntime.InvokeAsync<StoredCart?>("srCart.connect", _observer, CART_KEY, _callback);
            _watching = current is not null;
            if (_disposed)
            {
                await DisconnectAsync();
                return;
            }
            _storageLoaded = true;
            if (current is not null && _cart.Items.Count == 0)
                await ReceiveAsync(current.Raw);
        }
        catch (Exception ex) when (InteropUnavailable(ex))
        {
            // SSR prerendering has no browser yet. EnsureLoadedAsync retries interactively.
        }
        finally
        {
            _changes.Release();
        }
    }

    [JSInvokable]
    public async Task CartStorageChanged()
    {
        await _changes.WaitAsync();
        try
        {
            if (!_disposed && _watching)
                await ReceiveAsync(await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", CART_KEY));
        }
        catch (Exception ex) when (InteropUnavailable(ex))
        {
            // The next operation reads storage again after acquiring the lock.
        }
        finally
        {
            _changes.Release();
        }
    }

    private static Cart ReadCart(string? json)
    {
        if (!string.IsNullOrEmpty(json))
        {
            try
            {
                var cart = JsonSerializer.Deserialize<Cart>(json);
                if (cart?.Items is not null &&
                    cart.Items.All(i => i is not null && i.ProductId != Guid.Empty && i.Quantity > 0) &&
                    cart.Items.Select(i => i.ProductId).Distinct().Count() == cart.Items.Count)
                    return cart;
            }
            catch (JsonException)
            {
                // Old or truncated data must not prevent a new booking.
                // Only an explicit edit will replace the unreadable value.
            }
        }
        return new Cart();
    }

    private Task ReceiveAsync(string? json) =>
        string.Equals(json, _lastStored, StringComparison.Ordinal)
            ? Task.CompletedTask
            : AdoptAsync(ReadCart(json), json);

    private async Task AdoptAsync(Cart next, string? json)
    {
        if (next.Items.Count > 0 && !_disposed)
            await HydrateTenantMetadataAsync(next);
        if (_disposed)
            return;
        _lastStored = json;
        _cart = next;
        CartChanged?.Invoke(this, EventArgs.Empty);
    }

    private async ValueTask DisconnectAsync()
    {
        if (!_watching)
            return;
        _watching = false;
        try
        {
            await _jsRuntime.InvokeVoidAsync("srCart.disconnect", _observer);
        }
        catch (Exception ex) when (InteropUnavailable(ex))
        {
            // Closing the tab also destroys its JavaScript context.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        CartChanged = null;
        try
        {
            await DisconnectAsync();
        }
        finally
        {
            _callback?.Dispose();
        }
    }
}
