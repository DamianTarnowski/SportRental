namespace SportRental.Client.Services;

/// <summary>
/// A single alarm for the next hold expiry. The device clock may be fast or
/// slow. Anchor it to the instant at which the API counted active holds.
/// Call only from the owning component's renderer context.
/// </summary>
internal sealed class StockClock(TimeProvider time)
{
    private TimeSpan _offset;
    private CancellationTokenSource? _pending;

    internal DateTime UtcNow => time.GetUtcNow().UtcDateTime + _offset;

    internal void Observe(DateTime? asOfUtc) =>
        _offset = asOfUtc is { } asOf ? asOf - time.GetUtcNow().UtcDateTime : TimeSpan.Zero;

    internal void Stop()
    {
        var pending = _pending;
        _pending = null;
        pending?.Cancel();
    }

    internal void Schedule(DateTime? expiry, Func<Task> onExpired)
    {
        Stop();
        if (expiry is { } until && until > UtcNow)
            _ = WaitAsync(until, onExpired);
    }

    private async Task WaitAsync(DateTime expiry, Func<Task> onExpired)
    {
        using var watch = new CancellationTokenSource();
        _pending = watch;
        try
        {
            while (expiry > UtcNow)
            {
                var delay = (expiry - UtcNow).TotalMilliseconds;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(delay), 1, 86_400_000)),
                    time, watch.Token);
            }
            if (_pending != watch)
                return;
            _pending = null;
            await onExpired();
        }
        catch (OperationCanceledException) when (watch.IsCancellationRequested) { }
        finally
        {
            if (_pending == watch)
                _pending = null;
        }
    }
}
