using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Client.Pages;

public partial class Products
{
    private const int MaxCollapsedDesktopCategories = 10;
    private ProductFilterRequest _filters = new();
    private ProductsPagedResponse _results = new();
    private ProductCatalogFacetsDto? _facets;
    private string? _lastPath;
    private string? _periodError;
    private string? _loadError;
    private string? _cartNotice;
    private string searchText = string.Empty;
    private bool isLoading = true;
    private bool _adding;
    private bool _isMobile => Screen.Phone;
    private bool _showMobileFilters;
    private ElementReference _mobileResults;
    private bool _focusResults;
    private bool _showAllCategories;
    private bool _showMoreFilters;
    private bool _disposed;
    private int _pickerKey;
    private int _request;
    private double? userLat;
    private double? userLon;
    private MobileViewport<Products>? _viewport;

    private List<string> voivodeships = [];
    private List<string> filteredCities = [];
    private List<TenantOption> tenants = [];
    private sealed record TenantOption(Guid Id, string Name);
    private sealed record UserLocationData(double Lat, double Lon);

    private int totalPages => Math.Max(1, _results.TotalPages);
    private int totalProductCount => _results.TotalCount;
    private int availableProductCount => _results.AvailableCount;
    private decimal resultMinPrice => _results.MinimumPrice;
    private decimal avgPrice => _results.AveragePrice;

    // A partial page sorted by name or by the base rate cannot establish the
    // minimum for the whole rental. Offer the exact period sort in that case.
    private decimal? LowestPeriodAmount
    {
        get
        {
            if (_filters.Period is null || isLoading || _loadError is not null || availableProductCount == 0)
                return null;
            var offers = filteredProducts.Where(p => p.IsAvailable && p.AvailableQuantity > 0 && p.PeriodPrice.HasValue)
                .Select(p => p.PeriodPrice).ToArray();
            return offers.Length == availableProductCount || (_filters.Sort == "period-asc" && _filters.Page == 1)
                ? offers.Min() : null;
        }
    }

    private Task FindLowestAmountAsync()
    {
        _showMoreFilters = true;
        return SortChanged("period-asc");
    }
    private List<ProductDto> filteredProducts => _results.Items;
    private string SelectedTenantDisplayName => _filters.TenantId.HasValue
        ? tenants.FirstOrDefault(tenant => tenant.Id == _filters.TenantId)?.Name ?? "Wybrana wypożyczalnia"
        : "Wszystkie wypożyczalnie";

    private bool HasActiveFilters() =>
        _filters.Search is not null || _filters.Category is not null ||
        _filters.City is not null || _filters.Voivodeship is not null || _filters.TenantId.HasValue ||
        _filters.Available == true || _filters.MinPrice.HasValue || _filters.MaxPrice.HasValue;

    private bool CannotAdd(ProductDto product) =>
        !_watchingCart || _refreshingStock || _adding || _periodError is not null ||
        product.AvailableQuantity <= 0 || !product.IsAvailable ||
        CartLine(product) is { Until: null };

    private bool HasPendingSearch =>
        !string.Equals(searchText?.Trim() ?? "", _filters.Search ?? "", StringComparison.Ordinal);

    private string MapPath => HasPendingSearch
        ? (_filters with { Search = searchText?.Trim(), Page = 1 }).ToMapPath()
        : _filters.ToMapPath();

    private Task ShowMobileResultsAsync()
    {
        if (_disposed || !_isMobile) return Task.CompletedTask;
        _showMobileFilters = false;
        _focusResults = true;
        return HasPendingSearch ? SearchProducts() : Task.CompletedTask;
    }

    private void ToggleMobileFilters()
    {
        _showMobileFilters = !_showMobileFilters;
        if (_showMobileFilters) _focusResults = false;
    }

    private void OpenMobileTenantFilter() => _showMobileFilters = true;

    private List<string> GetCategoryChips() => _facets?.Categories ?? [];

    private List<string> GetVisibleDesktopCategoryChips(List<string> all)
    {
        if (_showAllCategories || all.Count <= MaxCollapsedDesktopCategories)
            return all;
        var visible = all.Take(MaxCollapsedDesktopCategories).ToList();
        if (_filters.Category is { } active && all.Contains(active) && !visible.Contains(active))
            visible.Add(active);
        return visible;
    }

    [PersistentState(AllowUpdates = false)]
    public ProductCatalogInitialSnapshot? InitialState { get; set; }

    public sealed class ProductCatalogInitialSnapshot
    {
        public string Path { get; set; } = string.Empty;
        public ProductCatalogFacetsDto Facets { get; set; } = new();
        public ProductsPagedResponse FirstPage { get; set; } = new();
    }

    protected override void OnInitialized() => _stock = new(Clock);

    protected override async Task OnParametersSetAsync()
    {
        if (_disposed) return;
        if (LeavingCatalogRoute(Navigation, "products"))
        {
            _request++;
            _lastPath = null;
            return;
        }
        var next = ReadCatalogFilters(out var error);
        var path = next.ToCatalogPath();
        if (await SupersededNavigationAsync(Navigation, JS) || (path == _lastPath && error == _periodError))
            return;

        _lastPath = path;
        _filters = next;
        _showMoreFilters = next.MinPrice.HasValue || next.MaxPrice.HasValue ||
                           next.TenantId.HasValue || next.Sort is not "featured";
        _periodError = error;
        searchText = next.Search ?? string.Empty;
        _pickerKey++;
        _cartNotice = null;
        _lastAdded = null;
        if (DeferCatalogRead) return;
        var snapshot = InitialState;
        InitialState = null;
        if (snapshot?.Path == path)
        {
            ApplyFacets(snapshot.Facets);
            ApplyResults(snapshot.FirstPage);
            _fromSnapshot = true;
            _stock.Observe(snapshot.FirstPage.StockCheckedAtUtc);
            isLoading = false;
            return;
        }
        UpdateFilteredCities();
        await LoadProductsAsync();
    }

    private void ApplyFacets(ProductCatalogFacetsDto facets)
    {
        _facets = facets;
        voivodeships = facets.Locations
            .Where(item => !string.IsNullOrWhiteSpace(item.Voivodeship))
            .Select(item => item.Voivodeship!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name)
            .ToList();
        tenants = facets.Tenants
            .Where(tenant => tenant.TenantId != Guid.Empty && !string.IsNullOrWhiteSpace(tenant.Name))
            .Select(tenant => new TenantOption(tenant.TenantId, tenant.Name))
            .OrderBy(tenant => tenant.Name)
            .ToList();
        UpdateFilteredCities();
    }

    private void UpdateFilteredCities()
    {
        filteredCities = _facets?.Locations
            .Where(item => !string.IsNullOrWhiteSpace(item.City) && (_filters.Voivodeship is null ||
                string.Equals(item.Voivodeship, _filters.Voivodeship, StringComparison.OrdinalIgnoreCase)))
            .Select(item => item.City!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
            .ToList() ?? [];
    }

    private void ApplyResults(ProductsPagedResponse results)
    {
        _results = results;
        _filters = _filters with { Page = Math.Clamp(results.Page, 1, totalPages) };
    }

    private Task LoadProductsAsync() => RequestProductsAsync(quiet: false);

    private async Task RequestProductsAsync(bool quiet)
    {
        var request = ++_request;
        _refreshingStock = quiet;
        if (!quiet) isLoading = true;
        _loadError = null;
        var filter = _filters with { UserLat = userLat, UserLon = userLon };
        try
        {
            var facets = _facets is null ? ApiService.GetProductCatalogFacetsAsync() : Task.FromResult(_facets);
            var results = ApiService.GetProductsPagedAsync(filter);
            await Task.WhenAll(facets, results);
            if (_disposed || request != _request)
                return;
            if (_facets is null)
                ApplyFacets(facets.Result);
            ApplyResults(results.Result);
            _fromSnapshot = false;
            if (results.Result.StockCheckedAtUtc is { } asOf)
            {
                _stock.Observe(asOf);
                // Do not absorb a pending storage event into an older response.
                // Only SyncCartAsync can advance the cart snapshot after startup.
                if (_watchingCart)
                    ScheduleExpiry();
            }
            if (!RendererInfo.IsInteractive)
            {
                InitialState = new ProductCatalogInitialSnapshot
                {
                    Path = filter.ToCatalogPath(), Facets = facets.Result, FirstPage = results.Result
                };
            }
        }
        catch (Exception ex)
        {
            if (_disposed || request != _request)
                return;
            _loadError = "Sprawdź połączenie i ponów próbę.";
            Console.Error.WriteLine($"Nie udało się pobrać katalogu: {ex.Message}");
        }
        finally
        {
            if (!_disposed && request == _request)
                _refreshingStock = isLoading = false;
        }
    }

    // Only the most recent request may update the cards, totals or error state.
    // Replace the list's history entry, so Back from a product restores its search.
    private Task ApplyAsync(ProductFilterRequest next, bool keepPage = false)
    {
        if (HasPendingSearch && next.Search == _filters.Search)
        {
            searchText = searchText?.Trim() ?? string.Empty;
            next = next with { Search = searchText.Length == 0 ? null : searchText };
            keepPage = false;
        }
        _filters = keepPage ? next : next with { Page = 1 };
        _cartNotice = null;
        _lastAdded = null;
        UpdateFilteredCities();
        var path = _filters.ToCatalogPath();
        var changed = _lastPath != path || _periodError is not null;
        _lastPath = path;
        _periodError = null;
        var address = changed ? ReplaceCatalogPathAsync(Navigation, JS, path) : Task.CompletedTask;
        return Task.WhenAll(address, LoadProductsAsync());
    }

    private Task ChangePeriodAsync(RentalPeriod? period)
    {
        _periodError = null;
        return ApplyAsync(_filters with
        {
            Period = period,
            Sort = ProductFilterRequest.ResolveSort(_filters.Sort, period is not null)
        });
    }

    private Task SelectCategory(string category) =>
        ApplyAsync(_filters with { Category = string.IsNullOrEmpty(category) ? null : CatalogCategory.FilterName(category) });

    private Task SortChanged(string? sort) => ApplyAsync(_filters with { Sort = sort ?? "featured" });
    private Task AvailabilityChanged(bool only) => ApplyAsync(_filters with { Available = only ? true : null });
    private Task CityChanged(string? city) => ApplyAsync(_filters with { City = city });
    private Task RegionChanged(string? region) => ApplyAsync(_filters with { Voivodeship = region, City = null });

    private Task OnMinPriceChanged(decimal? value) => ApplyAsync(_filters with { MinPrice = value });
    private Task OnMaxPriceChanged(decimal? value) => ApplyAsync(_filters with { MaxPrice = value });
    private Task PageChanged(int page) => ApplyAsync(_filters with { Page = Math.Clamp(page, 1, totalPages) }, keepPage: true);

    private Task SearchProducts()
    {
        searchText = searchText?.Trim() ?? string.Empty;
        return ApplyAsync(_filters with { Search = searchText.Length == 0 ? null : searchText });
    }

    private Task OnSearchKeyDown(KeyboardEventArgs args) =>
        args.Key == "Enter" ? SearchProducts() : Task.CompletedTask;

    private async Task OnTenantChangedAsync(Guid? tenantId)
    {
        if (_filters.TenantId == tenantId)
            return;
        var selection = tenants.FirstOrDefault(option => option.Id == tenantId);
        var load = ApplyAsync(_filters with { TenantId = tenantId });
        await Task.WhenAll(load, selection is null
            ? TenantService.ClearSelectedTenantAsync()
            : TenantService.SetSelectedTenantAsync(selection.Id.ToString("D"), selection.Name));
    }

    private async Task ClearFilters()
    {
        searchText = string.Empty;
        _showMoreFilters = false;
        _pickerKey++;
        _periodError = null;
        await Task.WhenAll(ApplyAsync(new ProductFilterRequest { Sort = "featured" }), TenantService.ClearSelectedTenantAsync());
    }

    private void NavigateToProduct(Guid id) => Navigation.NavigateTo(_filters.ToCatalogPath(id));

    private static string TenantDisplayName(ProductDto product) =>
        string.IsNullOrWhiteSpace(product.TenantName) ? "Wypożyczalnia" : product.TenantName;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_focusResults)
        {
            _focusResults = false;
            if (!_disposed && _isMobile)
            {
                try { await _mobileResults.FocusAsync(); }
                catch (JSDisconnectedException) { }
                catch (OperationCanceledException) { }
                catch (JSException) when (_disposed || !_isMobile) { }
            }
        }
        if (!firstRender)
            return;

        _viewport = new MobileViewport<Products>(JS, this);
        await _viewport.StartAsync();
        if (_disposed)
            return;
        await CartService.EnsureLoadedAsync();
        if (_disposed)
            return;
        CartService.CartChanged += CartChanged;
        _watchingCart = true;
        if (CaptureCart() && (_fromSnapshot || isLoading) && _filters.Period is not null)
            await RequestProductsAsync(quiet: true);
        if (!_disposed) StateHasChanged();
        if (_disposed)
            return;
        try
        {
            var location = await JS.InvokeAsync<UserLocationData?>("leafletMap.getUserLocation");
            if (!_disposed && location is { Lat: not 0, Lon: not 0 })
            {
                userLat = location.Lat;
                userLon = location.Lon;
                if (_filters.Sort is "distance" or "featured")
                {
                    _filters = _filters with { Sort = "distance" };
                    await LoadProductsAsync();
                }
                if (!_disposed)
                    StateHasChanged();
            }
        }
        catch (JSDisconnectedException) { }
        catch (OperationCanceledException) { }
        catch (JSException) { }
    }

    [JSInvokable]
    public void OnScreenResize(bool isMobile)
    {
        if (_isMobile == isMobile || _disposed)
            return;
        Screen.Phone = isMobile;
        _ = InvokeAsync(StateHasChanged);
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        _stock.Stop();
        CartService.CartChanged -= CartChanged;
        if (_viewport is not null)
            await _viewport.DisposeAsync();
    }

    private static string ProductNoun(int count)
    {
        var absolute = Math.Abs(count);
        var lastTwoDigits = absolute % 100;
        return absolute == 1
            ? "produkt"
            : lastTwoDigits is >= 12 and <= 14
                ? "produktów"
                : absolute % 10 is >= 2 and <= 4
                    ? "produkty"
                    : "produktów";
    }

    private static string AvailabilityAdjective(int count)
    {
        var absolute = Math.Abs(count);
        var lastTwoDigits = absolute % 100;
        return absolute == 1
            ? "dostępny"
            : lastTwoDigits is >= 12 and <= 14
                ? "dostępnych"
                : absolute % 10 is >= 2 and <= 4
                    ? "dostępne"
                    : "dostępnych";
    }
}
