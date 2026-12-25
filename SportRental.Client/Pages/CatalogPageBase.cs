using System.Globalization;
using Microsoft.AspNetCore.Components;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Client.Pages;

/// <summary>Both product routes use the same allow-list for filters, search links and return navigation.</summary>
public abstract class CatalogPageBase : ComponentBase
{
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

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static decimal? ReadPrice(string? value) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var price) && price >= 0
            ? price
            : null;
}
