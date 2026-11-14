using Bunit;

namespace Bunit;

public abstract class AsyncBunitContext : BunitContext, Xunit.IAsyncLifetime
{
    public virtual Task InitializeAsync() => Task.CompletedTask;

    Task Xunit.IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();
}
