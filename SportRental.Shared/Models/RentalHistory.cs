namespace SportRental.Shared.Models;

/// <summary>Filter values shared by the customer's URL and the history endpoint.</summary>
public sealed record RentalHistoryRequest
{
    public const int SearchLimit = 100;
    public const int PageSize = 10;
    public int Page { get; init => field = Math.Max(1, value); } = 1;
    public string Status
    {
        get;
        init => field = value is "active" or "completed" or "cancelled" ? value : "all";
    } = "all";
    public string Search
    {
        get;
        init
        {
            var text = value?.Trim() ?? "";
            field = text.Length <= SearchLimit ? text : text[..SearchLimit];
        }
    } = "";

    public string QueryString()
    {
        List<string> parts = [];
        if (Search.Length > 0) parts.Add("q=" + Uri.EscapeDataString(Search));
        if (Status != "all") parts.Add("status=" + Status);
        if (Page > 1) parts.Add($"page={Page}");
        return parts.Count == 0 ? "" : "?" + string.Join('&', parts);
    }
}

public sealed record RentalHistoryCounts(int Active, int Completed, int Cancelled)
{
    public int All => Active + Completed + Cancelled;
}

/// <summary>Counts are bookings matching the search. Paging is by complete order within the chosen status.</summary>
public sealed record RentalHistoryPage(
    List<MyRentalDto> Items, RentalHistoryCounts Counts, int Page, int Orders)
{
    public int Pages => PageCount(Orders);
    public static int PageCount(int orders) => orders <= 0 ? 1 : (orders - 1) / RentalHistoryRequest.PageSize + 1;
}

public sealed record BookingCancelled;
public sealed record CancellationUnconfirmed;
public union BookingCancellation(BookingCancelled, ReservationRefused, CancellationUnconfirmed);
