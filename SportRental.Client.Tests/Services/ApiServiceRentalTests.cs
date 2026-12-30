using System.Net;
using System.Text;
using AwesomeAssertions;
using SportRental.Shared.Services;
using SportRental.Shared.Models;

namespace SportRental.Client.Tests.Services;

public class ApiServiceRentalTests
{
    [Fact]
    public async Task CancelRentalAsync_ReturnsTrueAfterSuccessfulDelete()
    {
        HttpRequestMessage? capturedRequest = null;
        var service = CreateService(request =>
        {
            capturedRequest = request;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var rentalId = Guid.NewGuid();

        var result = await service.CancelRentalAsync(rentalId);

        result.Should().BeTrue();
        capturedRequest.Should().NotBeNull();
        capturedRequest!.Method.Should().Be(HttpMethod.Delete);
        capturedRequest.RequestUri.Should().Be($"https://api.example.test/api/rentals/{rentalId}");
    }

    [Fact]
    public async Task CancelRentalAsync_PropagatesSafeApiError()
    {
        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(
                "{\"error\":\"Wpłaconego wynajmu nie można anulować automatycznie.\"}",
                Encoding.UTF8,
                "application/json")
        });

        var action = () => service.CancelRentalAsync(Guid.NewGuid());

        var exception = await action.Should().ThrowAsync<HttpRequestException>();
        exception.Which.StatusCode.Should().Be(HttpStatusCode.Conflict);
        exception.Which.Message.Should().Be("Wpłaconego wynajmu nie można anulować automatycznie.");
    }

    [Fact]
    public async Task HistoryFilter_CanonicalizesStatusAndEncodesTheQueryWhileSelectionNeverFallsBackToAllRentals()
    {
        var paths = new List<string>();
        var service = CreateService(req =>
        {
            paths.Add(req.RequestUri!.PathAndQuery);
            var body = req.RequestUri.AbsolutePath.EndsWith("/history", StringComparison.Ordinal)
                ? """{"items":[],"counts":{"active":0,"completed":0,"cancelled":0},"page":1,"orders":0}"""
                : "[]";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var history = await service.GetRentalHistoryAsync(new() { Search = "  Łódź #1&2  ", Status = "ACTIVE", Page = 2 });
        history.Counts.All.Should().Be(0);
        history.Pages.Should().Be(1);
        await service.GetRentalSelectionAsync([]);
        await service.GetRentalSelectionAsync([Guid.Empty]);
        await service.GetRentalSelectionAsync([.. Enumerable.Range(0, CheckoutLimits.Shops + 1).Select(_ => Guid.NewGuid())]);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await service.GetRentalSelectionAsync([first, first, second]);
        var order = Guid.NewGuid();
        await service.GetRentalSelectionAsync([], order);
        paths.Should().Equal("/api/my-rentals/history?q=%C5%81%C3%B3d%C5%BA%20%231%262&status=active&page=2",
            $"/api/my-rentals?ids={first:N},{second:N}", $"/api/my-rentals?orderId={order:D}");
    }

    [Fact]
    public async Task CustomerCancellation_SeparatesABusinessConflictFromAnUnconfirmedRequest()
    {
        var calls = 0;
        var service = CreateService(req =>
        {
            calls++;
            return calls switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.Conflict)
                    { Content = new StringContent("""{"error":"Sprzęt już wydano."}""", Encoding.UTF8, "application/json") },
                2 => throw new HttpRequestException("offline"),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
            };
        });

        Assert.True(await service.RequestCancellationAsync(Guid.NewGuid()) is ReservationRefused { Message: "Sprzęt już wydano." });
        Assert.True(await service.RequestCancellationAsync(Guid.NewGuid()) is CancellationUnconfirmed);
        Assert.True(await service.RequestCancellationAsync(Guid.NewGuid()) is BookingCancelled);
        calls.Should().Be(3);
    }

    private static ApiService CreateService(Func<HttpRequestMessage, HttpResponseMessage> handle)
    {
        var service = new ApiService(new HttpClient(new DelegateHandler(handle)));
        service.SetBaseUrl("https://api.example.test");
        return service;
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(handle(request));
    }
}
