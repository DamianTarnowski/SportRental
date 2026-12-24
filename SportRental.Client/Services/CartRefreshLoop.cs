using Microsoft.JSInterop;

namespace SportRental.Client.Services;

/// <summary>Owned by an interactive page. Keep JS calls and cart events on its renderer context.</summary>
internal sealed class CartRefreshLoop : IAsyncDisposable
{
    private readonly PeriodicTimer _timer = new(TimeSpan.FromMinutes(1));
    private readonly Task _loop;

    public CartRefreshLoop(Func<Task> refresh) => _loop = RunAsync(refresh);

    private async Task RunAsync(Func<Task> refresh)
    {
        while (await _timer.WaitForNextTickAsync())
        {
            try
            {
                await refresh();
            }
            catch (JSDisconnectedException)
            {
                return;
            }
            catch (HttpRequestException)
            {
                // Preserve the last confirmed state and try again on the next tick.
            }
            catch (OperationCanceledException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _timer.Dispose();
        await _loop;
    }
}
