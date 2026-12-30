using System.Net;
using System.Text;
using System.Text.Json;
using Blazored.LocalStorage;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Moq;
using SportRental.Client.Services;
using SportRental.Shared.Legal;

namespace SportRental.Client.Tests.Services;

public class AuthServiceLegalAcceptanceTests
{
    [Fact]
    public async Task RegisterAsync_SendsCurrentLegalDocumentVersions()
    {
        string? requestBody = null;
        var handler = new DelegateHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    {
                      "expiresIn": 0,
                      "user": {
                        "id": "11111111-1111-1111-1111-111111111111",
                        "email": "jan@example.test",
                        "customerId": "22222222-2222-2222-2222-222222222222"
                      },
                      "emailConfirmationRequired": true
                    }
                    """,
                    Encoding.UTF8,
                    "application/json")
            };
        });
        var httpClient = new HttpClient(handler);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Api:BaseUrl"] = "https://api.example.test"
            })
            .Build();
        var authenticationStateProvider = new ApiAuthenticationStateProvider(
            httpClient,
            Mock.Of<ILocalStorageService>(),
            configuration);
        var service = new AuthService(
            httpClient,
            authenticationStateProvider,
            Mock.Of<ICustomerSessionService>(),
            configuration);

        var result = await service.RegisterAsync(
            "jan@example.test",
            "StableClient123",
            "Jan Kowalski");

        result.Succeeded.Should().BeTrue();
        result.EmailConfirmationRequired.Should().BeTrue();
        using var json = JsonDocument.Parse(requestBody!);
        json.RootElement.GetProperty("acceptedTermsVersion").GetString()
            .Should().Be(LegalDocumentVersions.Terms);
        json.RootElement.GetProperty("acknowledgedPrivacyVersion").GetString()
            .Should().Be(LegalDocumentVersions.Privacy);
    }

    [Fact]
    public async Task RegisterAndLoginAsync_Handle429WithEmptyOrJsonBody_WithoutExposingJsonException()
    {
        var call = 0;
        var handler = new DelegateHandler(_ =>
        {
            call++;
            var response = call switch
            {
                1 => new HttpResponseMessage(HttpStatusCode.TooManyRequests),
                2 => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"error":"Zbyt wiele prób. Odczekaj minutę."}""", Encoding.UTF8, "application/json")
                },
                _ => throw new HttpRequestException("Simulated network drop")
            };
            return Task.FromResult(response);
        });
        var httpClient = new HttpClient(handler);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Api:BaseUrl"] = "https://api.example.test" })
            .Build();
        var authState = new ApiAuthenticationStateProvider(httpClient, Mock.Of<ILocalStorageService>(), configuration);
        var service = new AuthService(httpClient, authState, Mock.Of<ICustomerSessionService>(), configuration);

        var emptyRateLimit = await service.RegisterAsync("a@example.test", "StrongPass!2026", "Jan");
        emptyRateLimit.Succeeded.Should().BeFalse();
        emptyRateLimit.ErrorCode.Should().Be("rate_limited");
        emptyRateLimit.ErrorMessage.Should().NotContain("JSON");

        var jsonRateLimit = await service.LoginAsync("a@example.test", "StrongPass!2026");
        jsonRateLimit.Succeeded.Should().BeFalse();
        jsonRateLimit.ErrorCode.Should().Be("rate_limited");
        jsonRateLimit.ErrorMessage.Should().Contain("Odczekaj minutę");

        var networkDrop = await service.LoginAsync("a@example.test", "StrongPass!2026");
        networkDrop.Succeeded.Should().BeFalse();
        networkDrop.ErrorMessage.Should().NotContain("Simulated network drop");
    }

    [Fact]
    public async Task LogoutAsync_WhenServerFails_ReturnsFalseAndPreservesSession()
    {
        var session = new Mock<ICustomerSessionService>();
        var handler = new DelegateHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var httpClient = new HttpClient(handler);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Api:BaseUrl"] = "https://api.example.test" })
            .Build();
        var authState = new ApiAuthenticationStateProvider(httpClient, Mock.Of<ILocalStorageService>(), configuration);
        var service = new AuthService(httpClient, authState, session.Object, configuration);

        var ok = await service.LogoutAsync();

        ok.Should().BeFalse();
        session.Verify(s => s.ClearAsync(), Times.Never);
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => handle(request);
    }
}
