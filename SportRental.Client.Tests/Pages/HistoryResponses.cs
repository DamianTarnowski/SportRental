using Moq;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Tests.Pages;

internal static class HistoryResponses
{
    internal static void Arrange(Mock<IApiService> api, params MyRentalDto[] rows)
    {
        var completed = rows.Where(x => x.Status == "Completed").ToList();
        var cancelled = rows.Where(x => x.Status == "Cancelled").ToList();
        var active = rows.Except(completed).Except(cancelled).ToList();
        var counts = new RentalHistoryCounts(active.Count, completed.Count, cancelled.Count);
        api.Setup(s => s.GetRentalHistoryAsync(It.IsAny<RentalHistoryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RentalHistoryRequest filter, CancellationToken _) =>
            {
                List<MyRentalDto> visible = filter.Status switch
                {
                    "active" => active,
                    "completed" => completed,
                    "cancelled" => cancelled,
                    _ => [.. rows]
                };
                return new RentalHistoryPage(visible, counts, 1, visible.Select(r => r.MarketplaceOrderId ?? r.Id).Distinct().Count());
            });
        api.Setup(s => s.GetRentalSelectionAsync(It.Is<Guid[]>(ids => ids.Length == 1), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid[] ids, Guid? order, CancellationToken ct) => rows.Where(r => r.Id == ids[0]).ToList());
    }
}
