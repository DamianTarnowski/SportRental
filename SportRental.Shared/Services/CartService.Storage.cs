using System.Text.Json;
using Microsoft.JSInterop;
using SportRental.Shared.Models;

namespace SportRental.Shared.Services;

public partial class CartService : IAsyncDisposable
{
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly string _observer = Guid.NewGuid().ToString("N");
    private readonly HoldChanges _holds = new();
    private UnconfirmedWrite? _unconfirmed;
    private bool _needsSync;
    private string? _abandonedTicket;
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

    // A changed browser snapshot is not evidence that a hold was released.
    // Only the API can confirm creation, consumption or replacement.
    private sealed class HoldChanges
    {
        public HashSet<Guid> Created { get; } = [];
        public HashSet<Guid> Consumed { get; } = [];
        public Guid? PaidOrder { get; set; }
        public Dictionary<Guid, (DateTime Expires, Guid? Reference)> Extensions { get; } = [];

        public void Reset()
        {
            Created.Clear();
            Consumed.Clear();
            Extensions.Clear();
            PaidOrder = null;
        }

        public bool Repair(Cart saved)
        {
            var changed = PaidOrder is Guid paid &&
                saved.Items.RemoveAll(i => i.HoldId.HasValue && i.PendingCheckout == paid) > 0;
            foreach (var item in saved.Items)
            {
                if (item.HoldId is not Guid id)
                    continue;
                if (Consumed.Contains(id))
                {
                    item.HoldId = null;
                    item.HoldExpiresAtUtc = null;
                    changed = true;
                }
                else if (Extensions.TryGetValue(id, out var payment) &&
                    (!item.PendingCheckout.HasValue || item.PendingCheckout == payment.Reference))
                {
                    if (item.HoldExpiresAtUtc is null || item.HoldExpiresAtUtc < payment.Expires)
                    {
                        item.HoldExpiresAtUtc = payment.Expires;
                        changed = true;
                    }
                    if (payment.Reference.HasValue && !item.PendingCheckout.HasValue)
                    {
                        item.PendingCheckout = payment.Reference;
                        changed = true;
                    }
                }
            }
            return changed;
        }
    }

    private sealed record UnconfirmedWrite(string? Before, string Proposed);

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
                if (_abandonedTicket is { } abandoned)
                {
                    await _jsRuntime.InvokeVoidAsync("srCart.release", abandoned);
                    _abandonedTicket = null;
                }
                _ticket = Guid.NewGuid().ToString("N");
                var current = await _jsRuntime.InvokeAsync<StoredCart?>("srCart.begin", _observer, _ticket);
                if (current is null)
                    return default;
                if (_needsSync)
                {
                    if (!await ReconcileAsync(current.Raw, canWrite: true))
                        return default;
                }
                else
                {
                    await ReceiveAsync(current.Raw);
                }
            }
            if (_disposed)
                return default;
            _holds.Reset();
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
            // The next operation releases it before waiting on a new ticket.
            // Navigation and a browser timeout are the last line of defense.
            _abandonedTicket = ticket;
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
            catch (JSException)
            {
                // Storage can become read-only after loading. Do not silently
                // discard this cart on the next storage notification.
                await DisconnectAsync();
            }
            catch (Exception ex) when (InteropUnavailable(ex))
            {
                // A missing reply does not tell us whether the write persisted.
                // Re-read under a new lock before the next stock operation.
                _unconfirmed = new UnconfirmedWrite(_lastStored, json);
                _needsSync = true;
            }
        }
        CartChanged?.Invoke(this, EventArgs.Empty);
        if (result is { } outcome && outcome is not CartUpdated)
            return outcome;
        return _watching && !_needsSync ? new CartUpdated() : WindowOnly;
    }

    private async Task<CartUpdateResult> RecoverAfterConflictAsync()
    {
        _needsSync = true;
        await ReleaseTicketAsync();
        _ticket = Guid.NewGuid().ToString("N");
        try
        {
            var lease = await _jsRuntime.InvokeAsync<StoredCart?>("srCart.begin", _observer, _ticket);
            var raw = lease is null
                ? await _jsRuntime.InvokeAsync<string?>("localStorage.getItem", CART_KEY)
                : lease.Raw;
            if (await ReconcileAsync(raw, canWrite: lease is not null) &&
                (_holds.PaidOrder.HasValue ||
                 _holds.Extensions.Count > 0 && _holds.Extensions.All(extension => _cart.Items.Any(i =>
                     i.HoldId == extension.Key && i.HoldExpiresAtUtc >= extension.Value.Expires &&
                     i.PendingCheckout == extension.Value.Reference))))
                return new CartUpdated();
        }
        catch (Exception ex) when (InteropUnavailable(ex))
        {
            // The very first read can also fail. Show the previous confirmed
            // items, minus any consumed holds, until a fresh read is possible.
            var previous = ReadCart(_lastStored);
            _holds.Repair(previous);
            await AdoptAsync(previous, _lastStored);
        }
        LastHoldError = StorageBusy.Message;
        return StorageBusy;
    }

    // One bounded reconciliation. Do not infer server state from browser time
    // or repeat a create, rebooking or payment while restoring the snapshot.
    private async Task<bool> ReconcileAsync(string? raw, bool canWrite)
    {
        var next = ReadCart(raw);
        string? repair = null;
        if (_unconfirmed is { } write)
        {
            // Replay only the storage write, and only if nobody changed its baseline.
            if (raw == write.Before)
            {
                repair = write.Proposed;
                next = ReadCart(repair);
            }
        }
        else
        {
            // Only a definitive rejection lets us release an unpublished hold.
            foreach (var id in _holds.Created)
                if (!next.Items.Any(i => i.HoldId == id))
                    await DeleteHoldWithSessionAsync(id);
            _holds.Created.Clear();
        }
        if (_holds.Repair(next))
            repair = JsonSerializer.Serialize(next);

        try
        {
            if (repair is not null)
            {
                if (!canWrite || !await _jsRuntime.InvokeAsync<bool>("srCart.commit", _ticket, repair))
                    return false;
                raw = repair;
            }
            _needsSync = false;
            _unconfirmed = null;
            return true;
        }
        catch (JSException)
        {
            await DisconnectAsync();
            return false;
        }
        finally
        {
            // Even a second collision must not leave the rejected draft or a
            // compensated hold visible. _needsSync forces another locked read.
            await AdoptAsync(next, raw);
        }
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
        if (!_disposed && _watching && _needsSync)
        {
            // Recover on the first notification after a lost reply as well as
            // on the next explicit edit. Do not run repair without a lock.
            await using var recovery = await BeginChangeAsync();
            return;
        }

        await _changes.WaitAsync();
        try
        {
            if (!_disposed && _watching && !_needsSync)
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
