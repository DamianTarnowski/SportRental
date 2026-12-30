using System.Net;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using SportRental.Admin.Payments;
using SportRental.Admin.Tests.Integration.Infrastructure;
using Stripe;

namespace SportRental.Admin.Tests.Api;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class WebhookAndCustomDomainReadinessTests(PostgresFixture pg)
{
    private const string TestWebhookSecret = "test-only-hmac-webhook-signing-key-0123456789";
    private const string TestJwtSigningKey = "webhook-domain-readiness-jwt-signing-key-32bytes!";

    [Fact]
    public async Task StripeWebhook_CloverApiVersionAndAsyncPaymentEvents_VerifyHmacSignatureWithoutDeserializationCrash()
    {
        await pg.ResetDataAsync();
        await using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["Stripe:WebhookSecret"] = TestWebhookSecret,
            ["Stripe:SecretKey"] = ""
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        const string cloverPaymentIntentPayload = """
            {
              "id": "evt_test_clover_pi_001",
              "object": "event",
              "api_version": "2025-09-30.clover",
              "created": 1763445600,
              "type": "payment_intent.created",
              "data": {
                "object": {
                  "id": "pi_test_clover_001",
                  "object": "payment_intent",
                  "amount": 7200,
                  "currency": "pln",
                  "clover_future_field": { "nested": [1, 2, 3] }
                }
              }
            }
            """;

        // 1) Tampered signature and replay-expired signature (>300s old) must be rejected with 400 BadRequest.
        using (var tamperedReq = CreateWebhookRequest(cloverPaymentIntentPayload, "t=1763445600,v1=deadbeef"))
        {
            var tamperedResp = await client.SendAsync(tamperedReq);
            tamperedResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        using (var expiredTimestampReq = CreateSignedWebhookRequest(
                   cloverPaymentIntentPayload,
                   DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds()))
        {
            var expiredResp = await client.SendAsync(expiredTimestampReq);
            expiredResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // 2) Validly signed 2025-09-30.clover non-checkout event must return 200 OK (no ConstructEvent API-version/NRE throw).
        using (var cloverReq = CreateSignedWebhookRequest(cloverPaymentIntentPayload))
        {
            var cloverResp = await client.SendAsync(cloverReq);
            cloverResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 3) Validly signed checkout.session.completed with payment_status="unpaid" (async Przelewy24 redirect)
        //    must acknowledge with 200 OK instead of calling FinalizeAsync prematurely.
        const string asyncUnpaidCheckoutPayload = """
            {
              "id": "evt_test_clover_cs_unpaid_001",
              "object": "event",
              "api_version": "2025-09-30.clover",
              "type": "checkout.session.completed",
              "data": {
                "object": {
                  "id": "cs_test_async_p24_unpaid_001",
                  "object": "checkout.session",
                  "payment_status": "unpaid",
                  "payment_method_types": ["card", "blik", "p24"]
                }
              }
            }
            """;
        using (var unpaidReq = CreateSignedWebhookRequest(asyncUnpaidCheckoutPayload))
        {
            var unpaidResp = await client.SendAsync(unpaidReq);
            unpaidResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 4) Validly signed checkout.session.completed (paid) and checkout.session.async_payment_succeeded
        //    must dispatch into CheckoutFinalizationService (which fails closed with 500 when Stripe:SecretKey is empty).
        const string paidCheckoutPayload = """
            {
              "id": "evt_test_clover_cs_paid_001",
              "object": "event",
              "api_version": "2025-09-30.clover",
              "type": "checkout.session.completed",
              "data": {
                "object": {
                  "id": "cs_test_paid_001",
                  "object": "checkout.session",
                  "payment_status": "paid"
                }
              }
            }
            """;
        using (var paidReq = CreateSignedWebhookRequest(paidCheckoutPayload))
        {
            var paidResp = await client.SendAsync(paidReq);
            paidResp.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        }

        const string asyncSucceededPayload = """
            {
              "id": "evt_test_clover_cs_async_ok_001",
              "object": "event",
              "api_version": "2025-09-30.clover",
              "type": "checkout.session.async_payment_succeeded",
              "data": {
                "object": {
                  "id": "cs_test_async_p24_paid_001",
                  "object": "checkout.session",
                  "payment_status": "paid"
                }
              }
            }
            """;
        using (var asyncOkReq = CreateSignedWebhookRequest(asyncSucceededPayload))
        {
            var asyncOkResp = await client.SendAsync(asyncOkReq);
            asyncOkResp.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        }

        // 5) Validly signed checkout.session.async_payment_failed must be logged and acknowledged with 200 OK.
        const string asyncFailedPayload = """
            {
              "id": "evt_test_clover_cs_failed_001",
              "object": "event",
              "api_version": "2025-09-30.clover",
              "type": "checkout.session.async_payment_failed",
              "data": {
                "object": {
                  "id": "cs_test_async_p24_failed_001",
                  "object": "checkout.session",
                  "payment_status": "unpaid"
                }
              }
            }
            """;
        using (var failedReq = CreateSignedWebhookRequest(asyncFailedPayload))
        {
            var failedResp = await client.SendAsync(failedReq);
            failedResp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 6) Fallback predicate for unactivated BLIK/P24 methods triggers only on 400 payment-method errors when multiple methods are requested.
        var unactivatedBlikEx = new StripeException(
            HttpStatusCode.BadRequest,
            new StripeError { Param = "payment_method_types", Message = "The payment method type \"blik\" is invalid." },
            "The payment method type \"blik\" is invalid.");
        StripeCheckoutOptionsBuilder.ShouldRetryCheckoutWithCardOnly(unactivatedBlikEx, ["card", "blik", "p24"]).Should().BeTrue();
        StripeCheckoutOptionsBuilder.ShouldRetryCheckoutWithCardOnly(unactivatedBlikEx, ["card"]).Should().BeFalse();

        var authErrorEx = new StripeException(
            HttpStatusCode.Unauthorized,
            new StripeError { Message = "Invalid API Key" },
            "Invalid API Key");
        StripeCheckoutOptionsBuilder.ShouldRetryCheckoutWithCardOnly(authErrorEx, ["card", "blik", "p24"]).Should().BeFalse();
    }

    [Fact]
    public async Task CanonicalHostMiddleware_RedirectsPublicGetRequests301_AndExemptsHealthWebhooksSmsAndWellKnown()
    {
        await pg.ResetDataAsync();
        await using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["App:CanonicalHost"] = "rentspot.test",
            ["App:PublicBaseUrl"] = "https://rentspot.test",
            ["App:AllowedPublicHosts"] = "rentspot.test,www.rentspot.test,legacy-host.azurewebsites.net",
            ["Stripe:WebhookSecret"] = TestWebhookSecret
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://www.rentspot.test"),
            AllowAutoRedirect = false
        });

        var wwwResp = await client.GetAsync("https://www.rentspot.test/products?cat=sup");
        wwwResp.StatusCode.Should().Be(HttpStatusCode.MovedPermanently);
        wwwResp.Headers.Location.Should().Be(new Uri("https://rentspot.test/products?cat=sup"));

        var legacyResp = await client.GetAsync("https://legacy-host.azurewebsites.net/home");
        legacyResp.StatusCode.Should().Be(HttpStatusCode.MovedPermanently);
        legacyResp.Headers.Location.Should().Be(new Uri("https://rentspot.test/home"));

        var canonicalResp = await client.GetAsync("https://rentspot.test/terms");
        canonicalResp.StatusCode.Should().Be(HttpStatusCode.OK);

        // Exempt probes, /api/* endpoints (including SMSAPI callbacks), /signin-google OAuth callback, and /.well-known ACME paths.
        var healthResp = await client.GetAsync("https://legacy-host.azurewebsites.net/health");
        healthResp.StatusCode.Should().NotBe(HttpStatusCode.MovedPermanently);

        var legalApiResp = await client.GetAsync("https://legacy-host.azurewebsites.net/api/legal/info");
        legalApiResp.StatusCode.Should().Be(HttpStatusCode.OK);

        var smsGetResp = await client.GetAsync("https://legacy-host.azurewebsites.net/api/sms/callback?MsgId=msg-123&status=404&to=48500100200");
        smsGetResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await smsGetResp.Content.ReadAsStringAsync()).Should().Be("OK");

        using var smsPostContent = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["MsgId"] = "msg-456",
            ["status"] = "404",
            ["to"] = "48500100200"
        });
        var smsPostResp = await client.PostAsync("https://legacy-host.azurewebsites.net/api/sms/callback", smsPostContent);
        smsPostResp.StatusCode.Should().Be(HttpStatusCode.OK);
        (await smsPostResp.Content.ReadAsStringAsync()).Should().Be("OK");

        var oauthCallbackResp = await client.GetAsync("https://legacy-host.azurewebsites.net/signin-google");
        oauthCallbackResp.StatusCode.Should().NotBe(HttpStatusCode.MovedPermanently);

        var wellKnownResp = await client.GetAsync("https://www.rentspot.test/.well-known/acme-challenge/domain-token");
        wellKnownResp.StatusCode.Should().NotBe(HttpStatusCode.MovedPermanently);
    }

    [Fact]
    public async Task SeoAndCanonicalHeadTags_EmitAbsoluteSitemapInRobotsTxt_AndCanonicalLinkOnPublicSsrPages()
    {
        await pg.ResetDataAsync();
        await using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["App:PublicBaseUrl"] = "https://rentspot.test",
            ["App:AllowedPublicHosts"] = "rentspot.test,alt.rentspot.test"
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://rentspot.test"),
            AllowAutoRedirect = false
        });

        var robotsPrimary = await client.GetStringAsync("https://rentspot.test/robots.txt");
        robotsPrimary.Should().Contain("Sitemap: https://rentspot.test/sitemap.xml");
        robotsPrimary.Should().Contain("Disallow: /admin/");
        robotsPrimary.Should().Contain("Disallow: /confirm/");

        // Even when visited via a secondary allowed alias before 301 is enabled, SEO endpoints and
        // <link rel="canonical"> must point to the single primary canonical domain, never the alias or spoofed host.
        var robotsAlt = await client.GetStringAsync("https://alt.rentspot.test/robots.txt");
        robotsAlt.Should().Contain("Sitemap: https://rentspot.test/sitemap.xml");
        robotsAlt.Should().NotContain("alt.rentspot.test");

        var robotsSpoofed = await client.GetStringAsync("https://spoofed-host.example/robots.txt");
        robotsSpoofed.Should().Contain("Sitemap: https://rentspot.test/sitemap.xml");
        robotsSpoofed.Should().NotContain("spoofed-host.example");

        var homePrimaryHtml = await client.GetStringAsync("https://rentspot.test/home");
        homePrimaryHtml.Should().Contain("<link rel=\"canonical\" href=\"https://rentspot.test/home\"");
        homePrimaryHtml.Should().Contain("<meta property=\"og:url\" content=\"https://rentspot.test/home\"");

        var homeAliasHtml = await client.GetStringAsync("https://alt.rentspot.test/home");
        homeAliasHtml.Should().Contain("<link rel=\"canonical\" href=\"https://rentspot.test/home\"");
        homeAliasHtml.Should().Contain("<meta property=\"og:url\" content=\"https://rentspot.test/home\"");
    }

    private static HttpRequestMessage CreateSignedWebhookRequest(string json, long? timestampOverride = null)
    {
        var timestamp = timestampOverride ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signedPayload = $"{timestamp}.{json}";
        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(TestWebhookSecret),
            Encoding.UTF8.GetBytes(signedPayload));
        var signatureHeader = $"t={timestamp},v1={Convert.ToHexString(hash).ToLowerInvariant()}";
        return CreateWebhookRequest(json, signatureHeader);
    }

    private static HttpRequestMessage CreateWebhookRequest(string json, string signatureHeader)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/payments/webhook")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.TryAddWithoutValidation("Stripe-Signature", signatureHeader);
        return req;
    }

    private WebApplicationFactory<Program> CreateFactory(Dictionary<string, string?> configOverrides) =>
        new PostgresReadinessWebAppFactory(pg.ConnectionString, configOverrides);

    private sealed class PostgresReadinessWebAppFactory(
        string connectionString,
        Dictionary<string, string?> configOverrides) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["Kombajn:RunId"] = "webhook-domain-readiness-run",
                    ["Kombajn:QaMode"] = "false",
                    ["Jwt:SigningKey"] = TestJwtSigningKey,
                    ["Jwt:Issuer"] = "SportRental",
                    ["Jwt:Audience"] = "SportRental.Client",
                    ["Email:Smtp:Enabled"] = "false",
                    ["Sms:Provider"] = "Console",
                    ["BackgroundServices:Enabled"] = "false"
                };

                foreach (var kv in configOverrides)
                    settings[kv.Key] = kv.Value;

                cfg.AddInMemoryCollection(settings);
            });
        }
    }
}
