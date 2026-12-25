using System.Text.Json;
using Microsoft.JSInterop;
using SportRental.Shared.Models;

namespace SportRental.Shared.Services;

public partial class CartService : IAsyncDisposable
{
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly string _observer = Guid.NewGuid().ToString("N");
    private DotNetObjectReference<CartService>? _callback;
    private bool _watching;
    private bool _disposed;
    private string? _lastStored;
    private string? _ticket;
    private static readonly ReservationRefused StorageBusy =
        new("Koszyk jest aktualizowany w innym oknie. Sprawdź jego zawartość i spróbuj ponownie.");

    private sealed record StoredCart(string? Raw);

    private readonly record struct ChangeLease(CartService? Owner) : IAsyncDisposable
    {
        public bool Ready => Owner is not null;
        public ValueTask DisposeAsync() => Owner?.EndChangeAsync() ?? ValueTask.CompletedTask;
    }

    // Serialize the renderer and the renewal timer locally, then serialize
    // cooperating browser tabs. Never make a stock request from a stale cart.
    private async ValueTask<ChangeLease> BeginChangeAsync()
    {
        await EnsureLoadedAsync();
        await _changes.WaitAsync();
        var entered = false;
        try
        {
            if (_disposed)
                return default;
            if (_watching)
            {
                _ticket = Guid.NewGuid().ToString("N");
                var current = await _jsRuntime.InvokeAsync<StoredCart?>("srCart.begin", _observer, _ticket);
                if (current is null)
                    return default;
                await ReceiveAsync(current.Raw);
            }
            if (_disposed)
                return default;
            entered = true;
            return new ChangeLease(this);
        }
        catch (Exception ex) when (ex is JSException or OperationCanceledException or JsonException)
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

    private async ValueTask EndChangeAsync()
    {
        var ticket = _ticket;
        _ticket = null;
        try
        {
            if (ticket is not null)
                await _jsRuntime.InvokeVoidAsync("srCart.release", ticket);
        }
        catch (Exception ex) when (ex is JSException or OperationCanceledException or ObjectDisposedException)
        {
            // The browser also releases a lease on navigation or timeout.
        }
        finally
        {
            _changes.Release();
        }
    }

    private async Task<CartUpdateResult> PublishAsync(CartUpdateResult? result = null)
    {
        var json = JsonSerializer.Serialize(_cart);
        try
        {
            if (_watching)
            {
                if (!await _jsRuntime.InvokeAsync<bool>("srCart.commit", _ticket, json))
                {
                    LastHoldError = StorageBusy.Message;
                    var saved = await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", CART_KEY);
                    await ReceiveAsync(saved, force: true);
                    return StorageBusy;
                }
            }
            else
            {
                await _jsRuntime.InvokeVoidAsync("localStorage.setItem", CART_KEY, json);
            }
            _lastStored = json;
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or OperationCanceledException)
        {
            // In private browsing with storage disabled the current cart is still usable.
            CartChanged?.Invoke(this, EventArgs.Empty);
            return new CartNotPersisted("Koszyk jest dostępny tylko w tym oknie. Nie udało się zapisać zmiany w przeglądarce.");
        }
        CartChanged?.Invoke(this, EventArgs.Empty);
        return result ?? new CartUpdated();
    }

    private async Task LoadCartFromStorageAsync()
    {
        await _changes.WaitAsync();
        try
        {
            if (_disposed)
                return;
            _callback ??= DotNetObjectReference.Create(this);
            _watching = await _jsRuntime.InvokeAsync<bool>("srCart.connect", _observer, CART_KEY, _callback);
            var json = await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", CART_KEY);
            _storageLoaded = true;
            if (_cart.Items.Count == 0)
                await ReceiveAsync(json);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or OperationCanceledException or JsonException)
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
        catch (Exception ex) when (ex is JSException or OperationCanceledException or ObjectDisposedException or JsonException)
        {
            // The next operation reads storage again after acquiring the lock.
        }
        finally
        {
            _changes.Release();
        }
    }

    private async Task ReceiveAsync(string? json, bool force = false)
    {
        if (!force && string.Equals(json, _lastStored, StringComparison.Ordinal))
            return;

        var next = string.IsNullOrEmpty(json) ? new Cart() : JsonSerializer.Deserialize<Cart>(json);
        if (next?.Items is null || next.Items.Any(i => i is null))
            throw new JsonException("Invalid stored cart.");

        if (next.Items.Count > 0)
            await HydrateTenantMetadataAsync(next);
        if (_disposed)
            return;
        _lastStored = json;
        _cart = next;
        CartChanged?.Invoke(this, EventArgs.Empty);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            if (_watching)
                await _jsRuntime.InvokeVoidAsync("srCart.disconnect", _observer);
        }
        catch (Exception ex) when (ex is JSException or OperationCanceledException or InvalidOperationException)
        {
            // Closing the tab also destroys its JavaScript context.
        }
        finally
        {
            _callback?.Dispose();
            CartChanged = null;
        }
    }
}
