using System.Net;
using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Tests.Services;

public class ApiServiceHoldTests
{
    [Fact]
    public async Task RebookHolds_UsesTheSameOperationAfterALostResponse()
    {
        var product = Guid.NewGuid();
        var hold = Guid.NewGuid();
        var start = DateTime.UtcNow.AddDays(1);
        var request = new RebookHoldsRequest(start, start.AddHours(3), RentalTypeDto.Hourly,
            Guid.NewGuid().ToString("N"), [new(product, 1, Guid.NewGuid())]);
        var handler = new RebookingHandler(call => call == 1
            ? throw new HttpRequestException("Response lost")
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new RebookedHolds(
                    DateTime.UtcNow.AddMinutes(10), [new(product, hold)]))
            });
        var api = new ApiService(new HttpClient(handler));
        api.SetBaseUrl("https://api.example.test");

        var response = await api.RebookHoldsAsync(request);
        Assert.True(response is RebookedHolds { Items: [var line] } && line.HoldId == hold);
        handler.Requests.Should().HaveCount(2);
        handler.Requests.Should().OnlyContain(r => r.OperationId == request.OperationId);
        handler.Requests[0].Should().BeEquivalentTo(handler.Requests[1]);
    }

    [Fact]
    public async Task RebookHolds_RejectsIncompleteResponsesAndNeverRepeatsBusinessRefusals()
    {
        var product = Guid.NewGuid();
        var start = DateTime.UtcNow.AddDays(1);
        var request = new RebookHoldsRequest(start, start.AddHours(3), RentalTypeDto.Hourly,
            Guid.NewGuid().ToString("N"), [new(product, 1, Guid.NewGuid()), new(Guid.NewGuid(), 2, Guid.NewGuid())]);
        var incomplete = new RebookingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new RebookedHolds(
                DateTime.UtcNow.AddMinutes(10), [new(product, Guid.NewGuid())]))
        });
        var api = new ApiService(new HttpClient(incomplete));
        api.SetBaseUrl("https://api.example.test");
        var ambiguous = await api.RebookHoldsAsync(request);
        Assert.True(ambiguous is ReservationRefused);
        incomplete.Requests.Should().HaveCount(2);

        var refused = new RebookingHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = JsonContent.Create(new { error = "Poprzednia rezerwacja pozostaje bez zmian." })
        });
        api = new ApiService(new HttpClient(refused));
        api.SetBaseUrl("https://api.example.test");
        var conflict = await api.RebookHoldsAsync(request);
        Assert.True(conflict is ReservationRefused { Message: "Poprzednia rezerwacja pozostaje bez zmian." });
        refused.Requests.Should().ContainSingle();
    }

    private sealed class RebookingHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<RebookHoldsRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.RequestUri!.AbsolutePath.Should().Be("/api/holds/rebook");
            Requests.Add((await request.Content!.ReadFromJsonAsync<RebookHoldsRequest>(ct))!);
            return respond(Requests.Count);
        }
    }

    [Fact]
    public async Task CreateHoldAsync_ExposesSafeBusinessErrorForClientFeedback()
    {
        var handler = new StaticResponseHandler(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                "{\"error\":\"Wypożyczalnia jest zamknięta o godzinie odbioru.\"}",
                Encoding.UTF8,
                "application/json")
        });
        var api = new ApiService(new HttpClient(handler));
        api.SetBaseUrl("https://api.example.test");

        var result = await api.CreateHoldAsync(new CreateHoldRequest
        {
            ProductId = Guid.NewGuid(),
            Quantity = 1,
            StartDateUtc = DateTime.UtcNow.AddDays(1),
            EndDateUtc = DateTime.UtcNow.AddDays(2)
        });

        result.Should().BeNull();
        api.LastHoldError.Should().Be("Wypożyczalnia jest zamknięta o godzinie odbioru.");
    }

    [Fact]
    public async Task CreateHoldAsync_DoesNotExposeRawHtmlError()
    {
        var handler = new StaticResponseHandler(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html>proxy details</html>")
        });
        var api = new ApiService(new HttpClient(handler));
        api.SetBaseUrl("https://api.example.test");

        await api.CreateHoldAsync(new CreateHoldRequest
        {
            ProductId = Guid.NewGuid(),
            Quantity = 1,
            StartDateUtc = DateTime.UtcNow.AddDays(1),
            EndDateUtc = DateTime.UtcNow.AddDays(2)
        });

        api.LastHoldError.Should().Be("Nie udało się zarezerwować produktu dla wybranego terminu.");
        api.LastHoldError.Should().NotContain("proxy details");
    }

    private sealed class StaticResponseHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(response);
    }
}
