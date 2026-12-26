using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Client.Pages;

/// <summary>Products, details, map and site navigation share one allow-list for public searches.</summary>
public abstract class CatalogPageBase : ComponentBase
{
    [CascadingParameter(Name = "EnhancedCatalogNavigation")]
    private bool EnhancedCatalogNavigation { get; set; }
    protected bool DeferCatalogRead => EnhancedCatalogNavigation && !RendererInfo.IsInteractive;

    [SupplyParameterFromQuery(Name = "search")] private string? SearchQuery { get; set; }
    [SupplyParameterFromQuery(Name = "category")] private string? CategoryQuery { get; set; }
    [SupplyParameterFromQuery(Name = "tenantId")] private string? TenantIdQuery { get; set; }
    [SupplyParameterFromQuery(Name = "city")] private string? CityQuery { get; set; }
    [SupplyParameterFromQuery(Name = "voivodeship")] private string? RegionQuery { get; set; }
    [SupplyParameterFromQuery(Name = "sort")] private string? SortQuery { get; set; }
    [SupplyParameterFromQuery(Name = "available")] private string? AvailableQuery { get; set; }
    [SupplyParameterFromQuery(Name = "minPrice")] private string? MinimumQuery { get; set; }
    [SupplyParameterFromQuery(Name = "maxPrice")] private string? MaximumQuery { get; set; }
    [SupplyParameterFromQuery(Name = "page")] private string? PageQuery { get; set; }
    [SupplyParameterFromQuery(Name = "pickup")] private string? PickupQuery { get; set; }
    [SupplyParameterFromQuery(Name = "returnAt")] private string? ReturnQuery { get; set; }

    protected ProductFilterRequest ReadCatalogFilters(out string? periodError)
    {
        var minimum = ReadPrice(MinimumQuery);
        var maximum = ReadPrice(MaximumQuery);
        if (minimum > maximum)
            (minimum, maximum) = (maximum, minimum);
        var filter = new ProductFilterRequest
        {
            Search = Clean(SearchQuery),
            Category = CatalogCategory.FilterName(Clean(CategoryQuery)),
            City = Clean(CityQuery),
            Voivodeship = Clean(RegionQuery),
            TenantId = Guid.TryParse(TenantIdQuery, out var tenantId) && tenantId != Guid.Empty ? tenantId : null,
            MinPrice = minimum,
            MaxPrice = maximum,
            Available = bool.TryParse(AvailableQuery, out var available) && available ? true : null,
            Page = int.TryParse(PageQuery, out var number) && number > 0 ? number : 1,
            Sort = SortQuery is "price-asc" or "price-desc" or "period-asc" or "period-desc" or "name" or "distance" ? SortQuery : "featured"
        };
        periodError = null;
        if (PickupQuery is not null || ReturnQuery is not null)
        {
            var result = RentalPeriod.ForBooking(
                RentalPeriod.Parse(PickupQuery), RentalPeriod.Parse(ReturnQuery), DateTime.UtcNow);
            if (result is RentalPeriod period)
                filter.Period = period;
            else if (result is RentalPeriodError error)
                periodError = error.Message;
        }
        filter.Sort = ProductFilterRequest.ResolveSort(filter.Sort, filter.Period is not null);
        return filter;
    }

    private sealed class AddressEdit(string origin, string target)
    {
        public string Origin { get; } = origin;
        public string Target { get; } = target;
        public string Latest { get; set; } = target;
    }

    private AddressEdit? _edit;
    private bool _onRoute;

    // An outgoing interactive island also hears the destination query before
    // enhanced navigation removes it. This includes the site root.
    protected bool LeavingCatalogRoute(NavigationManager navigation, string route)
    {
        var path = navigation.ToBaseRelativePath(navigation.Uri).Split('?', '#')[0].TrimEnd('/');
        if (path.Equals(route, StringComparison.OrdinalIgnoreCase))
        {
            _onRoute = true;
            return false;
        }
        _edit = null;
        return _onRoute;
    }

    private static string CurrentAddress(NavigationManager navigation) =>
        navigation.ToBaseRelativePath(navigation.Uri).Split('#')[0];

    protected async Task ReplaceCatalogPathAsync(NavigationManager navigation, IJSRuntime js, string target)
    {
        // Keep only the latest local selection while the browser is confirming
        // a previous write. The view and its read request can update immediately.
        if (_edit is { } pending)
        {
            pending.Latest = target;
            return;
        }
        var origin = CurrentAddress(navigation);
        if (origin == target) return;
        var edit = _edit = new AddressEdit(origin, target);
        try
        {
            // Validate the actual browser location at the point of the write.
            // A Back action can reach the browser before a server-side event.
            var result = await js.InvokeAsync<bool?>("srReplaceCatalogQuery", origin, target);
            if (_edit != edit) return;
            if (result is null)
                navigation.NavigateTo(target, replace: true);
            else if (!result.Value)
                _edit = null;
        }
        catch (Exception ex) when (ex is JSDisconnectedException or OperationCanceledException)
        {
            if (_edit == edit) _edit = null;
        }
    }

    protected async Task<bool> SupersededNavigationAsync(NavigationManager navigation, IJSRuntime js)
    {
        if (_edit is not { } edit) return false;
        var actual = CurrentAddress(navigation);
        // Renders unrelated to routing and changes to a fragment are not
        // confirmations. A link or history change to another query wins.
        if (actual == edit.Origin) return true;
        _edit = null;
        if (actual != edit.Target || actual == edit.Latest) return false;
        await ReplaceCatalogPathAsync(navigation, js, edit.Latest);
        return true;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static decimal? ReadPrice(string? value) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var price) && price >= 0
            ? price
            : null;
}
