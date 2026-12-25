using Microsoft.AspNetCore.Components;
using SportRental.Shared.Models;

namespace SportRental.Client.Pages;

/// <summary>Keep the current search, state and page when following a booking and coming back.</summary>
public abstract class RentalHistoryPageBase : ComponentBase
{
    [SupplyParameterFromQuery(Name = "q")] private string? Search { get; set; }
    [SupplyParameterFromQuery(Name = "status")] private string? Status { get; set; }
    [SupplyParameterFromQuery(Name = "page")] private string? Page { get; set; }

    protected RentalHistoryRequest ReadFilters() => new()
    {
        Page = int.TryParse(Page, out var number) ? number : 1,
        Status = Status ?? "all",
        Search = Search ?? ""
    };

    protected static string HistoryUrl(RentalHistoryRequest request) =>
        "my-rentals" + request.QueryString();
}
