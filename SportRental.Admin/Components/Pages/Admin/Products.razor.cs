using Microsoft.AspNetCore.Components;
using SportRental.Admin.Services.Search;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Components.Pages.Admin;

public partial class Products : IDisposable
{
    [Inject] private ILogger<Products> Logger { get; set; } = default!;
    [PersistentState(AllowUpdates = false)] public PartnerProductPage? InitialState { get; set; }

    private PartnerProductPage _catalog = new(Guid.Empty, [], [], [], 1, 0);
    private CancellationTokenSource? _catalogRequest;
    private (Guid? Highlight, string? Tab)? _context;
    private bool _disposed;
    private string? _catalogError;
    private bool IsAvailableTab => string.Equals(TabQuery, "available", StringComparison.OrdinalIgnoreCase);
    private IReadOnlyList<Product> products => _catalog.Products;
    private IReadOnlyList<string> AvailableCategories => _catalog.Categories;
    private int Free(Product product) => _catalog.Stock.GetValueOrDefault(product.Id)?.Free ?? 0;
    private bool IsCurrentlyRented(Guid id) => _catalog.Stock.GetValueOrDefault(id)?.Issued > 0;
    private long Reserved(Guid id) => _catalog.Stock.GetValueOrDefault(id)?.Reserved ?? 0;

    protected override async Task OnParametersSetAsync()
    {
        if (_context == (HighlightProductId, TabQuery))
            return;

        _context = (HighlightProductId, TabQuery);
        _selectedIds.Clear();
        _selectedCategories = [];
        search = null;
        cbAvailable = cbRented = true;
        await LoadPageAsync(1, initialize: true);
    }

    private Task ReloadProductsAsync() => LoadPageAsync(_catalog.Page, refreshCategories: true);
    private Task ChangePageAsync(int next) => LoadPageAsync(next);

    private Task ChangeSearchAsync(string? value)
    {
        search = value;
        _selectedIds.Clear();
        return LoadPageAsync(1, debounce: !string.IsNullOrWhiteSpace(value));
    }

    private Task OnSelectedCategoriesChanged(IEnumerable<string>? values)
    {
        _selectedCategories = values?.Where(v => !string.IsNullOrWhiteSpace(v)).ToList() ?? [];
        return FiltersChangedAsync();
    }

    private Task FiltersChangedAsync()
    {
        _selectedIds.Clear();
        return LoadPageAsync(1);
    }

    private async Task LoadPageAsync(
        int page, bool initialize = false, bool refreshCategories = false, bool debounce = false)
    {
        if (_disposed) return;
        using var request = new CancellationTokenSource();
        var previous = _catalogRequest;
        _catalogRequest = request;
        previous?.Cancel();
        _catalogError = null;
        var query = new PartnerProductQuery
        {
            Search = search, Categories = [.. _selectedCategories], Highlight = HighlightProductId,
            ShowAvailable = cbAvailable, ShowRented = cbRented, ServiceOnly = IsServiceTab, AvailableOnly = IsAvailableTab
        };
        try
        {
            var tenantId = await GetTenantIdAsync();
            request.Token.ThrowIfCancellationRequested();
            if (tenantId == Guid.Empty)
            {
                _catalog = new(Guid.Empty, [], [], [], 1, 0);
                return;
            }

            if (initialize && InitialState is { } snapshot && snapshot.TenantId == tenantId)
            {
                InitialState = null;
                _catalog = snapshot;
                return;
            }

            if (debounce)
                await Task.Delay(TimeSpan.FromMilliseconds(225), request.Token);

            await using var db = await DbFactory.CreateTenantDbContextAsync(tenantId, request.Token);
            var known = initialize || refreshCategories || _catalog.TenantId != tenantId ? null : _catalog.Categories;
            var result = await query.ReadAsync(db, tenantId, page, DateTime.UtcNow, known, request.Token);
            if (!ReferenceEquals(request, _catalogRequest) || _disposed)
                return;

            _catalog = result;
            if (initialize && !RendererInfo.IsInteractive)
                InitialState = result;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            // The next response or navigation owns the view.
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_catalogRequest, request) && !_disposed)
            {
                Logger.LogError(ex, "Unable to load equipment page for {TenantId}", CurrentTenantId());
                _catalogError = "Nie udało się odczytać katalogu sprzętu.";
            }
        }
        finally
        {
            if (ReferenceEquals(_catalogRequest, request))
                _catalogRequest = null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _catalogRequest?.Cancel();
    }
}
