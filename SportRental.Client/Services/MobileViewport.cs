using Microsoft.JSInterop;

namespace SportRental.Client.Services;

/// <summary>One mobile layout subscription per rendered page, including during enhanced navigation.</summary>
internal sealed class MobileViewport<T>(IJSRuntime js, T component) : IAsyncDisposable where T : class
{
    private readonly string _id = Guid.NewGuid().ToString("N");
    private readonly DotNetObjectReference<T> _reference = DotNetObjectReference.Create(component);

    public async ValueTask StartAsync()
    {
        try
        {
            await js.InvokeVoidAsync("setupMobileDetection", _reference, _id);
        }
        catch (JSDisconnectedException) { }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await js.InvokeVoidAsync("removeMobileDetection", _id);
        }
        catch (JSDisconnectedException) { }
        catch (OperationCanceledException) { }
        finally
        {
            _reference.Dispose();
        }
    }
}
