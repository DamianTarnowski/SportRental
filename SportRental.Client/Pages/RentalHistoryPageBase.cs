using Microsoft.AspNetCore.Components;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Pages;

/// <summary>Keep the current search, state and page when following a booking and coming back.</summary>
public abstract class RentalHistoryPageBase : ComponentBase, IAsyncDisposable
{
    [SupplyParameterFromQuery(Name = "q")] private string? Search { get; set; }
    [SupplyParameterFromQuery(Name = "status")] private string? Status { get; set; }
    [SupplyParameterFromQuery(Name = "page")] private string? Page { get; set; }

    private readonly LatestRead _load = new();
    private bool _interactive;
    protected bool Disposed { get; private set; }
    protected bool Loading => !_interactive || _load.IsBusy;
    protected bool SignInRequired { get; private set; }
    /// <summary>Konto jest zalogowane, ale nigdy nic nie zarezerwowało, np. właściciel wypożyczalni.</summary>
    protected bool NeverBooked { get; private set; }
    protected bool Failed { get; private set; }

    // Keep the initial route inside AuthorizeRouteView on the server. Only
    // fetch this customer's data after the browser is ready to make requests.
    protected sealed override Task OnParametersSetAsync() =>
        _interactive && !Disposed ? LoadRouteAsync() : Task.CompletedTask;

    protected sealed override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || Disposed)
            return;
        _interactive = true;
        await LoadRouteAsync();
        if (Disposed)
            return;
        StateHasChanged();
        await OnReadyAsync();
    }

    protected abstract Task LoadRouteAsync();
    protected virtual ValueTask OnReadyAsync() => ValueTask.CompletedTask;
    protected virtual ValueTask DetachAsync() => ValueTask.CompletedTask;

    protected Task ReadAsync<T>(Func<CancellationToken, Task<T>> read, Action<T> publish)
    {
        Failed = SignInRequired = NeverBooked = false;
        return _load.RunAsync(read, publish, ex =>
        {
            NeverBooked = ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden };
            SignInRequired = ex is HttpRequestException
                { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden };
            Failed = true;
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Disposed)
            return;
        Disposed = true;
        _load.Dispose();
        await DetachAsync();
        GC.SuppressFinalize(this);
    }

    protected RentalHistoryRequest ReadFilters() => new()
    {
        Page = int.TryParse(Page, out var number) ? number : 1,
        Status = Status ?? "all",
        Search = Search ?? ""
    };

    protected static string HistoryUrl(RentalHistoryRequest request) =>
        "my-rentals" + request.QueryString();
}
