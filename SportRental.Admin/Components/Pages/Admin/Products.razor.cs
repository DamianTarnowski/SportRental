using Microsoft.AspNetCore.Components;
using SportRental.Admin.Services.Search;
using SportRental.Shared.Services;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Components.Pages.Admin;

public partial class Products : IDisposable
{
    [Inject] private TimeProvider Clock { get; set; } = default!;
    [Inject] private ILogger<Products> Logger { get; set; } = default!;
    [PersistentState(AllowUpdates = false)] public PartnerProductPage? InitialState { get; set; }

    private PartnerProductPage _catalog = new(Guid.Empty, [], [], [], 1, 0);
    private readonly LatestRead _load = new();
    private (Guid? Highlight, string? Tab)? _context;
    private string? _catalogError;
    private bool IsFiltered => !string.IsNullOrWhiteSpace(search) || _selectedCategories.Any() || !cbAvailable || !cbRented || IsAvailableTab || IsServiceTab;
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

    private Task LoadPageAsync(
        int page, bool initialize = false, bool refreshCategories = false, bool debounce = false)
    {
        _catalogError = null;
        var query = new PartnerProductQuery
        {
            Search = search, Categories = [.. _selectedCategories], Highlight = HighlightProductId,
            ShowAvailable = cbAvailable, ShowRented = cbRented, ServiceOnly = IsServiceTab, AvailableOnly = IsAvailableTab
        };
        return _load.RunAsync(async ct =>
        {
            var tenantId = await GetTenantIdAsync();
            ct.ThrowIfCancellationRequested();
            if (tenantId == Guid.Empty)
                return new PartnerProductPage(Guid.Empty, [], [], [], 1, 0);

            if (initialize && InitialState is { } snapshot && snapshot.TenantId == tenantId)
            {
                InitialState = null;
                return snapshot;
            }

            await using var db = await DbFactory.CreateTenantDbContextAsync(tenantId, ct);
            var known = initialize || refreshCategories || _catalog.TenantId != tenantId ? null : _catalog.Categories;
            return await query.ReadAsync(db, tenantId, page, Clock.GetUtcNow().UtcDateTime, known, ct);
        }, result =>
        {
            _catalog = result;
            if (initialize && !RendererInfo.IsInteractive)
                InitialState = result;
        }, ex =>
        {
            Logger.LogError(ex, "Unable to load equipment page for {TenantId}", CurrentTenantId());
            _catalogError = "Nie udało się odczytać katalogu sprzętu.";
        }, debounce);
    }

    public void Dispose() => _load.Dispose();
}
