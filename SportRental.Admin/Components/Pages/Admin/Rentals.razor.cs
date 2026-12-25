using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using SportRental.Admin.Services.Rentals;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Components.Pages.Admin;

public partial class Rentals
{
    [Parameter, SupplyParameterFromQuery] public string? CustomerId { get; set; }
    [Parameter, SupplyParameterFromQuery(Name = "productId")] public Guid? ProductId { get; set; }
    [SupplyParameterFromQuery(Name = "new")] private string? OpenNew { get; set; }
    [SupplyParameterFromQuery(Name = "focus")] private string? Focus { get; set; }
    [SupplyParameterFromQuery(Name = "highlight")] private string? Highlight { get; set; }
    [SupplyParameterFromQuery(Name = "view")] private string? ViewKey { get; set; }

    private RentalListPage _list = new([], 1, 0);
    private RentalView _view = new RentalView.All();
    private (string? Customer, Guid? Product, RentalView View) _loadedContext;
    private CancellationTokenSource? _listRequest;
    private bool _disposed;
    private bool _initializing = true;
    private bool _loadingList => _initializing || !_viewportReady || _listRequest is not null;
    private string? _listError;
    private string? searchTerm;
    private bool cbStarted = true;
    private bool cbEnded = true;
    private bool cbIncoming = true;
    private bool cbActionNeeded;
    private string? loadError;
    private List<Rental> rentals => _list.Rows;

    private (string? Customer, Guid? Product, RentalView View) Location =>
        (CustomerId, ProductId, RentalView.Parse(Focus ?? Highlight, ViewKey));

    private void ReadListContext()
    {
        _loadedContext = Location;
        _view = _loadedContext.View;
        searchTerm = null;
        cbStarted = cbEnded = cbIncoming = true;
        cbActionNeeded = false;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (loadError is not null || CurrentTenantId() == Guid.Empty || _disposed)
            return;

        if (_loadedContext != Location)
        {
            ReadListContext();
            await LoadRentalsAsync(1);
        }

        if (OpenNew == "true" && !dialogOpen)
        {
            // Consume the shortcut. Refreshing or going back must not reopen an empty form.
            NavigationManager.NavigateTo("/admin/rentals", replace: true);
            await CreateNew();
        }
    }

    private Task SearchChangedAsync(string? value)
    {
        searchTerm = value;
        return LoadRentalsAsync(1, debounce: !string.IsNullOrWhiteSpace(value));
    }

    private Task FilterChangedAsync() => LoadRentalsAsync(1);

    private Task PageChangedAsync(int page) => LoadRentalsAsync(page);

    private RentalListQuery CurrentQuery() => new(_view)
    {
        CustomerId = Guid.TryParse(CustomerId, out var customerId) ? customerId : null,
        ProductId = ProductId,
        Search = searchTerm,
        Active = cbStarted,
        Completed = cbEnded,
        Upcoming = cbIncoming,
        NeedsAttention = cbActionNeeded
    };

    private async Task LoadRentalsAsync(int? page = null, bool debounce = false)
    {
        var tenantId = CurrentTenantId();
        if (tenantId == Guid.Empty || _disposed)
            return;

        using var request = new CancellationTokenSource();
        var previous = _listRequest;
        _listRequest = request;
        previous?.Cancel();
        _listError = null;
        var query = CurrentQuery();

        try
        {
            if (debounce)
                await Task.Delay(TimeSpan.FromMilliseconds(225), request.Token);

            await using var db = await DbFactory.CreateTenantDbContextAsync(tenantId, request.Token);
            var result = await query.ReadAsync(db, page ?? _list.Number, DateTime.UtcNow, request.Token);
            if (ReferenceEquals(_listRequest, request) && !_disposed)
                _list = result;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // A newer location, search or filter owns the next render.
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_listRequest, request) && !_disposed)
            {
                Logger.LogError(ex, "Unable to load rental list for tenant {TenantId}", tenantId);
                _listError = "Nie udało się wczytać wynajmów. Spróbuj ponownie.";
            }
        }
        finally
        {
            if (ReferenceEquals(_listRequest, request))
                _listRequest = null;
        }
    }

    private async Task RefreshRentals()
    {
        if (_disposed || CurrentTenantId() == Guid.Empty)
            return;

        await LoadRentalsAsync();
        if (_listError is not null || _loadingList || _disposed)
            return;

        try
        {
            var tenantId = CurrentTenantId();
            await using var db = await DbFactory.CreateTenantDbContextAsync(tenantId);
            _smsConfirmationEnabled = await db.CompanyInfos.AsNoTracking()
                .Where(ci => ci.TenantId == tenantId)
                .Select(ci => ci.SmsConfirmationEnabled)
                .SingleOrDefaultAsync();
            Snackbar.Add("Lista wynajmów odświeżona", Severity.Info);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Unable to refresh SMS settings");
            Snackbar.Add("Nie udało się odświeżyć ustawień SMS.", Severity.Warning);
        }
    }
}
