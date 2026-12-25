using FluentAssertions;
using SportRental.Admin.Services.UI;

namespace SportRental.Admin.Tests.Services;

public sealed class LatestReadTests
{
    [Fact]
    public async Task SlowResult_CannotReplaceNewerFiltersEvenWhenTheProviderIgnoresCancellation()
    {
        using var view = new LatestRead();
        var older = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken previous = default;
        List<int> values = [];
        List<Exception> failures = [];
        var previousRead = view.RunAsync(ct =>
        {
            previous = ct;
            return older.Task;
        }, values.Add, failures.Add);
        view.IsBusy.Should().BeTrue();
        await view.RunAsync(_ => Task.FromResult(2), values.Add, failures.Add);
        previous.IsCancellationRequested.Should().BeTrue();
        older.SetResult(1);
        await previousRead;
        failures.Should().BeEmpty();
        values.Should().Equal(2);
        view.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task ClosingAView_DiscardsBothLateFailuresAndSubsequentRequests()
    {
        var view = new LatestRead();
        var pending = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbacks = 0;
        var load = view.RunAsync(_ => pending.Task, _ => callbacks++, _ => callbacks++);
        view.Dispose();
        pending.SetException(new InvalidOperationException("Request completed after navigation"));
        await load;
        await view.RunAsync(_ => Task.FromResult(++callbacks), _ => callbacks++, _ => callbacks++);
        callbacks.Should().Be(0);
        view.IsBusy.Should().BeFalse();
    }
}
