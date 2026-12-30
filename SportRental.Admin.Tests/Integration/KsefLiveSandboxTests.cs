using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SportRental.Admin.Services.Invoices;
using SportRental.Admin.Services.Invoices.Ksef;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using Xunit;
using Xunit.Abstractions;

namespace SportRental.Admin.Tests.Integration;

/// <summary>
/// Testy integracyjne na żywo przeciwko oficjalnej piaskownicy Ministerstwa Finansów KSeF API 2.0
/// (<c>https://api-test.ksef.mf.gov.pl/v2</c>). Oznaczone <c>Category=RequiresLiveServices</c>
/// i jawnie wyłączone z offline'owej bramki deterministycznej w <c>kombajn.toml</c>.
/// </summary>
[Trait("Category", "RequiresLiveServices")]
public sealed class KsefLiveSandboxTests(ITestOutputHelper output)
{
    [Fact]
    public async Task LiveMfSandbox_FetchesRealPublicCertificates_RequestsChallenge_AndEncryptsPayloadWithMfRsaKeys()
    {
        var services = new ServiceCollection();
        services.AddHttpClient(KsefV2ApiClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(30));
        await using var sp = services.BuildServiceProvider();

        var config = new ConfigurationBuilder().Build();
        var client = new KsefV2ApiClient(
            sp.GetRequiredService<IHttpClientFactory>(),
            config,
            NullLogger<KsefV2ApiClient>.Instance);

        var certs = await client.GetPublicKeyCertificatesAsync(KsefEnvironment.Test);
        certs.Should().NotBeEmpty();
        certs.Should().Contain(c => c.Usage.Contains("KsefTokenEncryption", StringComparer.OrdinalIgnoreCase));
        certs.Should().Contain(c => c.Usage.Contains("SymmetricKeyEncryption", StringComparer.OrdinalIgnoreCase));

        var challenge = await client.RequestChallengeAsync(KsefEnvironment.Test);
        challenge.Challenge.Should().NotBeNullOrWhiteSpace();
        challenge.TimestampMs.Should().BeGreaterThan(1_700_000_000_000L);

        var tokenCertInfo = certs.First(c => c.Usage.Contains("KsefTokenEncryption", StringComparer.OrdinalIgnoreCase));
        using var tokenCert = KsefV2Crypto.LoadCertificateFromBase64Der(tokenCertInfo.CertificateBase64);
        var encryptedToken = KsefV2Crypto.EncryptTokenForChallenge("sandbox-probe-token", challenge.TimestampMs, tokenCert);
        encryptedToken.Should().NotBeNullOrWhiteSpace();

        var symCertInfo = certs.First(c => c.Usage.Contains("SymmetricKeyEncryption", StringComparer.OrdinalIgnoreCase));
        using var symCert = KsefV2Crypto.LoadCertificateFromBase64Der(symCertInfo.CertificateBase64);
        var (key32, _) = KsefV2Crypto.GenerateSymmetricKeyAndIv();
        var encryptedKey = KsefV2Crypto.EncryptSymmetricKey(key32, symCert);
        encryptedKey.Should().NotBeNullOrWhiteSpace();

        output.WriteLine($"Live KSeF TE v2 OK: {certs.Count} certs, challenge={challenge.Challenge}, ts={challenge.Timestamp:O}");
    }

    [Fact]
    public async Task LiveMfSandbox_EndToEnd_SubmitsSportRentalFa3Xml_AndReceivesRealKsefNumberAndUpo()
    {
        var services = new ServiceCollection();
        services.AddHttpClient(KsefV2ApiClient.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(45));
        await using var sp = services.BuildServiceProvider();
        var httpFactory = sp.GetRequiredService<IHttpClientFactory>();
        var config = new ConfigurationBuilder().Build();
        var ksefClient = new KsefV2ApiClient(httpFactory, config, NullLogger<KsefV2ApiClient>.Instance);

        var envNip = Environment.GetEnvironmentVariable("SR_KSEF_TEST_NIP")?.Trim();
        var envToken = Environment.GetEnvironmentVariable("SR_KSEF_TEST_TOKEN")?.Trim();

        string sellerNip;
        string ksefToken;

        if (!string.IsNullOrWhiteSpace(envNip) && !string.IsNullOrWhiteSpace(envToken))
        {
            sellerNip = envNip;
            ksefToken = envToken;
            output.WriteLine($"Using configured SR_KSEF_TEST_NIP={sellerNip}");
        }
        else
        {
            sellerNip = GenerateRandomValidPolishNip();
            output.WriteLine($"Provisioning ephemeral TE sandbox NIP={sellerNip} via self-signed XAdES-BES...");
            ksefToken = await ProvisionSandboxKsefTokenViaXadesAsync(httpFactory, ksefClient, sellerNip);
            output.WriteLine($"Minted real TE sandbox KSeF token (len={ksefToken.Length}) for NIP={sellerNip}");
        }

        // Wygenerowanie pełnej faktury FA(3) przez produkcyjny KsefInvoiceExportService
        var tenantId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var rentalId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        var dbOpts = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"ksef-live-{Guid.NewGuid():N}")
            .Options;
        var dbFactory = new InMemoryFactory(dbOpts);

        var buyerNip = GenerateRandomValidPolishNip();
        var today = DateTime.UtcNow.Date;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.RequireTenant(tenantId);
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "RentSpot Live Sandbox", IsDemo = false });
            db.CompanyInfos.Add(new CompanyInfo
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = "RentSpot Sandbox Sp. z o.o.",
                NIP = sellerNip,
                Address = "ul. Testowa 1",
                PostalCode = "00-001",
                City = "Warszawa",
                Email = "sandbox@rentspot.example.test",
                PhoneNumber = "+48 22 000 00 00"
            });
            db.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = tenantId,
                FullName = "Nabywca Testowy Sp. z o.o.",
                CompanyName = "Nabywca Testowy Sp. z o.o.",
                Nip = buyerNip,
                Address = "ul. Przykładowa 5, 30-001 Kraków",
                Email = "nabywca@example.test"
            });
            db.Rentals.Add(new Rental
            {
                Id = rentalId,
                TenantId = tenantId,
                CustomerId = customerId,
                StartDateUtc = today.AddDays(-1),
                EndDateUtc = today,
                TotalAmount = 246m,
                PaidAmount = 246m,
                PaymentStatus = "Paid",
                PaymentMethod = "Card",
                Status = RentalStatus.Completed
            });
            db.Invoices.Add(new Invoice
            {
                Id = invoiceId,
                TenantId = tenantId,
                RentalId = rentalId,
                CustomerId = customerId,
                Number = $"FV/{today:yyyy}/{today:MM}/SANDBOX-{Random.Shared.Next(1000, 9999)}",
                IssuedAtUtc = DateTime.UtcNow,
                DueAtUtc = DateTime.UtcNow.AddDays(14),
                NetAmount = 200m,
                VatAmount = 46m,
                GrossAmount = 246m,
                VatRate = "23%",
                Status = InvoiceStatus.Paid,
                SellerName = "RentSpot Sandbox Sp. z o.o.",
                SellerNip = sellerNip,
                SellerAddress = "ul. Testowa 1",
                SellerPostalCode = "00-001",
                SellerCity = "Warszawa",
                BuyerFullName = "Nabywca Testowy Sp. z o.o.",
                BuyerCompanyName = "Nabywca Testowy Sp. z o.o.",
                BuyerNip = buyerNip,
                BuyerAddress = "ul. Przykładowa 5, 30-001 Kraków",
                BuyerEmail = "nabywca@example.test"
            });
            await db.SaveChangesAsync();
        }

        var exporter = new KsefInvoiceExportService(dbFactory);
        var (fa3Bytes, fileName, invoiceNumber) = await exporter.GenerateKsefFa3XmlAsync(invoiceId, tenantId);
        output.WriteLine($"Generated FA(3) XML: {fileName} ({fa3Bytes.Length} bytes) for {invoiceNumber}");

        // 1. Produkcyjna autoryzacja tokenem KSeF 2.0 (RSA-OAEP-SHA256)
        var access = await ksefClient.AuthenticateWithKsefTokenAsync(KsefEnvironment.Test, sellerNip, ksefToken);
        access.AccessToken.Should().NotBeNullOrWhiteSpace();
        output.WriteLine("Authenticated via production KsefV2ApiClient.AuthenticateWithKsefTokenAsync!");

        // 2. Produkcyjna wysyłka zaszyfrowanej faktury FA(3) (AES-256-CBC + RSA-OAEP) i zamknięcie sesji
        var submitted = await ksefClient.SubmitInvoiceOnlineAsync(KsefEnvironment.Test, access.AccessToken, fa3Bytes);
        submitted.SessionReferenceNumber.Should().NotBeNullOrWhiteSpace();
        submitted.InvoiceReferenceNumber.Should().NotBeNullOrWhiteSpace();
        output.WriteLine($"Submitted to live MF TE: session={submitted.SessionReferenceNumber}, invoiceRef={submitted.InvoiceReferenceNumber}");

        // 3. Odpytanie statusu aż do finalnego kodu (200 = zaakceptowana)
        KsefInvoiceStatusResult? finalStatus = null;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (DateTimeOffset.UtcNow < deadline)
        {
            finalStatus = await ksefClient.GetInvoiceStatusAsync(
                KsefEnvironment.Test,
                access.AccessToken,
                submitted.SessionReferenceNumber,
                submitted.InvoiceReferenceNumber);

            output.WriteLine($"Poll status: code={finalStatus.StatusCode}, desc={finalStatus.Description}, ksefNumber={finalStatus.KsefNumber}, details=[{string.Join("; ", finalStatus.Details)}]");
            if (finalStatus.StatusCode == 200 || finalStatus.StatusCode >= 400)
                break;

            await Task.Delay(1500);
        }

        finalStatus.Should().NotBeNull();
        finalStatus!.StatusCode.Should().Be(200, $"MF KSeF TE odrzucił fakturę FA(3): {finalStatus.Description} ({string.Join("; ", finalStatus.Details)})");
        finalStatus.KsefNumber.Should().NotBeNullOrWhiteSpace();

        // 4. Pobranie oficjalnego UPO XML z bramki MF
        var upoBytes = await ksefClient.DownloadInvoiceUpoAsync(
            KsefEnvironment.Test,
            access.AccessToken,
            submitted.SessionReferenceNumber,
            submitted.InvoiceReferenceNumber);
        var upoXml = Encoding.UTF8.GetString(upoBytes);
        upoXml.Should().Contain("Potwierdzenie");
        upoXml.Should().Contain(finalStatus.KsefNumber!);

        output.WriteLine($"SUCCESS! Real MF KSeF Number = {finalStatus.KsefNumber}, UPO XML = {upoBytes.Length} bytes");
    }

    private async Task<string> ProvisionSandboxKsefTokenViaXadesAsync(
        IHttpClientFactory httpFactory,
        KsefV2ApiClient ksefClient,
        string nip)
    {
        var baseUrl = ksefClient.ResolveBaseUrl(KsefEnvironment.Test);
        var challenge = await ksefClient.RequestChallengeAsync(KsefEnvironment.Test);

        using var rsa = RSA.Create(2048);
        var dnBuilder = new X500DistinguishedNameBuilder();
        dnBuilder.AddOrganizationName("SportRental Sandbox Sp. z o.o.");
        dnBuilder.Add("2.5.4.97", $"VATPL-{nip}");
        dnBuilder.AddCommonName($"SportRental Sandbox {nip}");
        dnBuilder.AddCountryOrRegion("PL");

        var certReq = new CertificateRequest(dnBuilder.Build(), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        certReq.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation,
            critical: true));
        using var cert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));

        var signedXml = BuildXadesBesAuthTokenRequest(challenge.Challenge, nip, cert, rsa);

        using var http = httpFactory.CreateClient(KsefV2ApiClient.HttpClientName);

        // 1. POST /auth/xades-signature?verifyCertificateChain=false
        using var authReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/auth/xades-signature?verifyCertificateChain=false");
        authReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        authReq.Headers.TryAddWithoutValidation("X-Error-Format", "problem-details");
        authReq.Content = new StringContent(signedXml, Encoding.UTF8, "application/xml");

        using var authResp = await http.SendAsync(authReq);
        var authRaw = await authResp.Content.ReadAsStringAsync();
        authResp.IsSuccessStatusCode.Should().BeTrue($"XAdES auth init failed ({(int)authResp.StatusCode}): {authRaw}");

        using var authDoc = JsonDocument.Parse(authRaw);
        var authRef = authDoc.RootElement.GetProperty("referenceNumber").GetString()!;
        var opToken = authDoc.RootElement.GetProperty("authenticationToken").GetProperty("token").GetString()!;

        // 2. Poll GET /auth/rev2/{ref}
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var pollReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/auth/rev2/{Uri.EscapeDataString(authRef)}");
            pollReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opToken);
            pollReq.Headers.TryAddWithoutValidation("X-Error-Format", "problem-details");
            using var pollResp = await http.SendAsync(pollReq);
            var pollRaw = await pollResp.Content.ReadAsStringAsync();
            pollResp.IsSuccessStatusCode.Should().BeTrue($"XAdES poll failed ({(int)pollResp.StatusCode}): {pollRaw}");

            using var pollDoc = JsonDocument.Parse(pollRaw);
            var code = pollDoc.RootElement.GetProperty("status").GetProperty("code").GetInt32();
            if (code == 200)
                break;
            if (code >= 400)
                throw new InvalidOperationException($"XAdES sandbox auth rejected ({code}): {pollRaw}");

            await Task.Delay(400);
        }

        // 3. POST /auth/token/redeem
        using var redeemReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/auth/token/redeem");
        redeemReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opToken);
        using var redeemResp = await http.SendAsync(redeemReq);
        var redeemRaw = await redeemResp.Content.ReadAsStringAsync();
        redeemResp.IsSuccessStatusCode.Should().BeTrue($"Redeem failed ({(int)redeemResp.StatusCode}): {redeemRaw}");

        using var redeemDoc = JsonDocument.Parse(redeemRaw);
        var xadesAccessToken = redeemDoc.RootElement.GetProperty("accessToken").GetProperty("token").GetString()!;

        // 4. POST /tokens/rev2 -> wygenerowanie tokenu KSeF (InvoiceWrite + InvoiceRead)
        using var tokReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/tokens/rev2");
        tokReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", xadesAccessToken);
        tokReq.Headers.TryAddWithoutValidation("X-Error-Format", "problem-details");
        tokReq.Content = JsonContent.Create(new
        {
            permissions = new[] { "InvoiceWrite", "InvoiceRead" },
            description = "SportRental Live Sandbox E2E Test Token"
        });

        using var tokResp = await http.SendAsync(tokReq);
        var tokRaw = await tokResp.Content.ReadAsStringAsync();
        tokResp.IsSuccessStatusCode.Should().BeTrue($"Token generation failed ({(int)tokResp.StatusCode}): {tokRaw}");

        using var tokDoc = JsonDocument.Parse(tokRaw);
        var tokenRef = tokDoc.RootElement.GetProperty("referenceNumber").GetString()!;
        var tokenValue = tokDoc.RootElement.GetProperty("token").GetString()!;

        // 5. Poczekaj aż token osiągnie status Active (GET /tokens/rev2/{ref})
        var tokDeadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (DateTimeOffset.UtcNow < tokDeadline)
        {
            using var statusReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/tokens/rev2/{Uri.EscapeDataString(tokenRef)}");
            statusReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", xadesAccessToken);
            using var statusResp = await http.SendAsync(statusReq);
            if (statusResp.IsSuccessStatusCode)
            {
                using var statusDoc = JsonDocument.Parse(await statusResp.Content.ReadAsStringAsync());
                var statusEl = statusDoc.RootElement.GetProperty("status");
                var st = statusEl.ValueKind == JsonValueKind.Object
                    ? statusEl.GetProperty("code").GetString()
                    : statusEl.GetString();
                if (string.Equals(st, "Active", StringComparison.OrdinalIgnoreCase))
                    break;
            }
            await Task.Delay(500);
        }

        return tokenValue;
    }

    private static string BuildXadesBesAuthTokenRequest(string challenge, string nip, X509Certificate2 cert, RSA rsa)
    {
        const string authNs = "http://ksef.mf.gov.pl/auth/token/2.0";
        const string dsNs = "http://www.w3.org/2000/09/xmldsig#";
        const string xadesNs = "http://uri.etsi.org/01903/v1.3.2#";

        var certDerB64 = Convert.ToBase64String(cert.RawData);
        var certDigestB64 = Convert.ToBase64String(SHA256.HashData(cert.RawData));
        var signingTime = DateTimeOffset.UtcNow.AddSeconds(-2).ToString("yyyy-MM-ddTHH:mm:ssZ");

        // 1. Canonical (Exc-C14N) form of <AuthTokenRequest> without <ds:Signature>
        var docCanonical =
            $"<AuthTokenRequest xmlns=\"{authNs}\"><Challenge>{challenge}</Challenge><ContextIdentifier><Nip>{nip}</Nip></ContextIdentifier><SubjectIdentifierType>certificateSubject</SubjectIdentifierType></AuthTokenRequest>";
        var docDigestB64 = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(docCanonical)));

        // 2. Canonical (Exc-C14N) form of <xades:SignedProperties>
        var signedPropsCanonical =
            $"<xades:SignedProperties xmlns:xades=\"{xadesNs}\" Id=\"SignedProperties-1\">" +
            "<xades:SignedSignatureProperties>" +
            $"<xades:SigningTime>{signingTime}</xades:SigningTime>" +
            "<xades:SigningCertificateV2><xades:Cert><xades:CertDigest>" +
            $"<ds:DigestMethod xmlns:ds=\"{dsNs}\" Algorithm=\"http://www.w3.org/2001/04/xmlenc#sha256\"></ds:DigestMethod>" +
            $"<ds:DigestValue xmlns:ds=\"{dsNs}\">{certDigestB64}</ds:DigestValue>" +
            "</xades:CertDigest></xades:Cert></xades:SigningCertificateV2>" +
            "</xades:SignedSignatureProperties>" +
            "</xades:SignedProperties>";
        var signedPropsDigestB64 = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(signedPropsCanonical)));

        // 3. Canonical (Exc-C14N) form of <ds:SignedInfo>
        var signedInfoCanonical =
            $"<ds:SignedInfo xmlns:ds=\"{dsNs}\">" +
            "<ds:CanonicalizationMethod Algorithm=\"http://www.w3.org/2001/10/xml-exc-c14n#\"></ds:CanonicalizationMethod>" +
            "<ds:SignatureMethod Algorithm=\"http://www.w3.org/2001/04/xmldsig-more#rsa-sha256\"></ds:SignatureMethod>" +
            "<ds:Reference Id=\"Reference-Doc\" URI=\"\">" +
            "<ds:Transforms>" +
            "<ds:Transform Algorithm=\"http://www.w3.org/2000/09/xmldsig#enveloped-signature\"></ds:Transform>" +
            "<ds:Transform Algorithm=\"http://www.w3.org/2001/10/xml-exc-c14n#\"></ds:Transform>" +
            "</ds:Transforms>" +
            "<ds:DigestMethod Algorithm=\"http://www.w3.org/2001/04/xmlenc#sha256\"></ds:DigestMethod>" +
            $"<ds:DigestValue>{docDigestB64}</ds:DigestValue>" +
            "</ds:Reference>" +
            "<ds:Reference Type=\"http://uri.etsi.org/01903#SignedProperties\" URI=\"#SignedProperties-1\">" +
            "<ds:Transforms>" +
            "<ds:Transform Algorithm=\"http://www.w3.org/2001/10/xml-exc-c14n#\"></ds:Transform>" +
            "</ds:Transforms>" +
            "<ds:DigestMethod Algorithm=\"http://www.w3.org/2001/04/xmlenc#sha256\"></ds:DigestMethod>" +
            $"<ds:DigestValue>{signedPropsDigestB64}</ds:DigestValue>" +
            "</ds:Reference>" +
            "</ds:SignedInfo>";

        var sigBytes = rsa.SignData(Encoding.UTF8.GetBytes(signedInfoCanonical), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var sigValueB64 = Convert.ToBase64String(sigBytes);

        // 4. Final enveloped XML document
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
               $"<AuthTokenRequest xmlns=\"{authNs}\">" +
               $"<Challenge>{challenge}</Challenge>" +
               $"<ContextIdentifier><Nip>{nip}</Nip></ContextIdentifier>" +
               "<SubjectIdentifierType>certificateSubject</SubjectIdentifierType>" +
               $"<ds:Signature xmlns:ds=\"{dsNs}\" Id=\"Signature-1\">" +
               signedInfoCanonical +
               $"<ds:SignatureValue>{sigValueB64}</ds:SignatureValue>" +
               $"<ds:KeyInfo><ds:X509Data><ds:X509Certificate>{certDerB64}</ds:X509Certificate></ds:X509Data></ds:KeyInfo>" +
               $"<ds:Object><xades:QualifyingProperties xmlns:xades=\"{xadesNs}\" Target=\"#Signature-1\">" +
               signedPropsCanonical +
               "</xades:QualifyingProperties></ds:Object>" +
               "</ds:Signature>" +
               "</AuthTokenRequest>";
    }

    private static string GenerateRandomValidPolishNip()
    {
        int[] weights = [6, 5, 7, 2, 3, 4, 5, 6, 7];
        while (true)
        {
            var digits = new int[10];
            digits[0] = Random.Shared.Next(1, 10);
            for (var i = 1; i < 9; i++)
                digits[i] = Random.Shared.Next(0, 10);

            var sum = 0;
            for (var i = 0; i < 9; i++)
                sum += digits[i] * weights[i];

            var check = sum % 11;
            if (check < 10)
            {
                digits[9] = check;
                return string.Concat(digits);
            }
        }
    }

    private sealed class InMemoryFactory(DbContextOptions<ApplicationDbContext> options) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);
        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ApplicationDbContext(options));
    }
}
