namespace SportRental.Admin.Services.UI;

/// <summary>
/// A single Blazor component owns this instance. New filters supersede in-flight
/// reads, including providers that finish successfully after cancellation.
/// Never use this for writes.
/// </summary>
internal sealed class LatestRead : IDisposable
{
    private CancellationTokenSource? _active;
    private bool _disposed;

    public bool IsBusy => _active is not null;

    public async Task RunAsync<T>(
        Func<CancellationToken, Task<T>> read,
        Action<T> publish,
        Action<Exception> onFailure,
        bool debounce = false)
    {
        if (_disposed) return;

        using var request = new CancellationTokenSource();
        var previous = _active;
        _active = request;
        previous?.Cancel();
        try
        {
            if (debounce)
                await Task.Delay(TimeSpan.FromMilliseconds(225), request.Token);

            var result = await read(request.Token);
            if (!_disposed && ReferenceEquals(request, _active))
                publish(result);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // Expected when typing, navigating, or closing a component.
        }
        catch (Exception ex)
        {
            if (!_disposed && ReferenceEquals(request, _active))
                onFailure(ex);
        }
        finally
        {
            if (ReferenceEquals(request, _active))
                _active = null;
        }
    }

    public void Cancel()
    {
        var request = _active;
        _active = null;
        request?.Cancel();
    }

    public void Dispose()
    {
        _disposed = true;
        Cancel();
    }
}
