using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using SportRental.Admin.Services.Rentals;
using SportRental.Shared.Services;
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
    private readonly LatestRead _load = new();
    private bool _disposed;
    private bool _initializing = true;
    private bool _loadingList => _initializing || !_viewportReady || _load.IsBusy;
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

    private Task LoadRentalsAsync(int? page = null, bool debounce = false)
    {
        var tenantId = CurrentTenantId();
        if (tenantId == Guid.Empty || _disposed)
            return Task.CompletedTask;

        _listError = null;
        var query = CurrentQuery();
        var number = page ?? _list.Number;
        return _load.RunAsync(async ct =>
        {
            await using var db = await DbFactory.CreateTenantDbContextAsync(tenantId, ct);
            var result = await query.ReadAsync(db, number, Clock.GetUtcNow().UtcDateTime, ct);
            var index = await CounterLookup.ForPageAsync(db, result, query.ProductId, query.CustomerId, ct);
            return (Page: result, Index: index);
        }, result =>
        {
            _list = result.Page;
            customersDict = result.Index.Customers;
            _productNames = result.Index.ProductNames;
        }, ex =>
        {
            Logger.LogError(ex, "Unable to load rental list for tenant {TenantId}", tenantId);
            _listError = "Nie udało się wczytać wynajmów. Spróbuj ponownie.";
        }, debounce);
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
            await ReadSmsSettingsAsync(CurrentTenantId());
            Snackbar.Add("Lista wynajmów odświeżona", Severity.Info);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Unable to refresh SMS settings");
            Snackbar.Add("Nie udało się odświeżyć ustawień SMS.", Severity.Warning);
        }
    }
}
