using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SportRental.Admin.Services.Invoices.Ksef;
using SportRental.Infrastructure.Domain;
using Xunit;

namespace SportRental.Admin.Tests.Services.Invoices;

/// <summary>
/// Testy kryptografii RSA-OAEP-SHA256 / AES-256-CBC oraz pełnego protokołu sieciowego KSeF API 2.0 (v2.10.0).
/// </summary>
public sealed class KsefV2Tests
{
    [Fact]
    public void KsefV2Crypto_EncryptsTokenAndSymmetricKeyWithRsaOaepSha256_AndAes256CbcInvoiceRoundTrips()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=KSeF Unit Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10));
        var certBase64 = Convert.ToBase64String(cert.RawData);

        using var reloaded = KsefV2Crypto.LoadCertificateFromBase64Der(certBase64);

        const string token = "20261119-SAMPLE-KSEF-TOKEN-999999";
        const long timestampMs = 1795075200123L;
        var encryptedTokenB64 = KsefV2Crypto.EncryptTokenForChallenge(token, timestampMs, reloaded);
        var decryptedTokenPayload = Encoding.UTF8.GetString(
            rsa.Decrypt(Convert.FromBase64String(encryptedTokenB64), RSAEncryptionPadding.OaepSHA256));
        decryptedTokenPayload.Should().Be($"{token}|{timestampMs}");

        var (key32, iv16) = KsefV2Crypto.GenerateSymmetricKeyAndIv();
        key32.Should().HaveCount(32);
        iv16.Should().HaveCount(16);

        var encryptedKeyB64 = KsefV2Crypto.EncryptSymmetricKey(key32, reloaded);
        var decryptedKey = rsa.Decrypt(Convert.FromBase64String(encryptedKeyB64), RSAEncryptionPadding.OaepSHA256);
        decryptedKey.Should().Equal(key32);

        var xmlBytes = Encoding.UTF8.GetBytes("<Faktura><Naglowek><KodFormularza>FA</KodFormularza></Naglowek></Faktura>");
        var pkg = KsefV2Crypto.EncryptInvoiceAes256Cbc(xmlBytes, key32, iv16);

        pkg.PlainSize.Should().Be(xmlBytes.LongLength);
        pkg.PlainSha256Base64.Should().Be(KsefV2Crypto.ComputeSha256Base64(xmlBytes));
        pkg.EncryptedSize.Should().Be(pkg.EncryptedBytes.LongLength);
        pkg.EncryptedSha256Base64.Should().Be(KsefV2Crypto.ComputeSha256Base64(pkg.EncryptedBytes));
        pkg.EncryptedBytes.Should().NotEqual(xmlBytes);

        var restored = KsefV2Crypto.DecryptInvoiceAes256Cbc(pkg.EncryptedBytes, key32, iv16);
        restored.Should().Equal(xmlBytes);
    }

    [Fact]
    public async Task KsefV2ApiClient_ExecutesFullV210Protocol_CachesCertificates_SurfacesExtensions_AndParsesProblemDetails()
    {
        await using var server = await LoopbackKsefV2Server.StartAsync();
        server.AuthPendingPollsBeforeSuccess = 1; // weryfikuje pętlę pollingu GET /auth/rev2/{ref}: 100 -> 200

        var services = new ServiceCollection();
        services.AddHttpClient(KsefV2ApiClient.HttpClientName);
        await using var sp = services.BuildServiceProvider();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ksef:TestBaseUrl"] = server.BaseUrl
            })
            .Build();

        var client = new KsefV2ApiClient(
            sp.GetRequiredService<IHttpClientFactory>(),
            config,
            NullLogger<KsefV2ApiClient>.Instance);

        client.ResolveBaseUrl(KsefEnvironment.Test).Should().Be(server.BaseUrl);
        client.ResolveBaseUrl(KsefEnvironment.Demo).Should().Be(KsefV2ApiClient.DefaultDemoBaseUrl);
        client.ResolveBaseUrl(KsefEnvironment.Production).Should().Be(KsefV2ApiClient.DefaultProductionBaseUrl);

        // 1. Auth (w tym pobieranie + cache certyfikatów i polling rev2)
        var access = await client.AuthenticateWithKsefTokenAsync(
            KsefEnvironment.Test,
            "5261040828",
            server.ExpectedToken);
        access.AccessToken.Should().Be("ksef-v2-access-token-valid");

        // 2. Wysłanie faktury online — certyfikaty powinny przyjść z cache (1 zapytanie HTTP mimo 2 operacji)
        var sampleFa3 = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?><Faktura><P_2>FV/2026/11/0001</P_2></Faktura>");
        var submit = await client.SubmitInvoiceOnlineAsync(KsefEnvironment.Test, access.AccessToken, sampleFa3);
        submit.SessionReferenceNumber.Should().StartWith("20261119-SO-");
        submit.InvoiceReferenceNumber.Should().StartWith("20261119-EE-");
        server.CertificateRequestCount.Should().Be(1);
        server.ClosedSessions.Should().Contain(submit.SessionReferenceNumber);
        server.ReceivedFa3Xmls.Should().ContainSingle().Which.Should().Contain("FV/2026/11/0001");

        // 3. Status 200 + pobranie UPO XML
        var status = await client.GetInvoiceStatusAsync(
            KsefEnvironment.Test,
            access.AccessToken,
            submit.SessionReferenceNumber,
            submit.InvoiceReferenceNumber);
        status.StatusCode.Should().Be(200);
        status.KsefNumber.Should().StartWith("5261040828-20261119-");

        var upoBytes = await client.DownloadInvoiceUpoAsync(
            KsefEnvironment.Test,
            access.AccessToken,
            submit.SessionReferenceNumber,
            submit.InvoiceReferenceNumber);
        Encoding.UTF8.GetString(upoBytes).Should().Contain("<Potwierdzenie").And.Contain(status.KsefNumber!);

        // 4. Rozszerzenia statusu (np. duplikat 440 z originalKsefNumber)
        server.NextInvoiceStatusCode = 440;
        server.NextInvoiceStatusDescription = "Duplikat faktury";
        server.NextInvoiceStatusExtensions = new Dictionary<string, string>
        {
            ["originalKsefNumber"] = status.KsefNumber!
        };
        var dupStatus = await client.GetInvoiceStatusAsync(
            KsefEnvironment.Test,
            access.AccessToken,
            submit.SessionReferenceNumber,
            submit.InvoiceReferenceNumber);
        dupStatus.StatusCode.Should().Be(440);
        dupStatus.Details.Should().Contain($"originalKsefNumber={status.KsefNumber}");

        // 5. Problem Details przy błędnym tokenie
        var act = () => client.AuthenticateWithKsefTokenAsync(KsefEnvironment.Test, "5261040828", "INVALID-TOKEN-VALUE");
        var ex = await act.Should().ThrowAsync<KsefApiException>();
        ex.Which.Message.Should().Contain("Nieprawidłowy token KSeF");
    }
}
