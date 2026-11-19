using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SportRental.Admin.Services.Invoices.Ksef;

namespace SportRental.Admin.Tests.Services.Invoices;

/// <summary>
/// Realistyczny, deterministyczny serwer loopback KSeF API 2.0 (v2.10.0) na Kestrel (<c>http://127.0.0.1:0</c>).
/// Weryfikuje pełną kryptografię RSA-OAEP-SHA256 + AES-256-CBC + SHA-256 zgodnie ze specyfikacją MF
/// i odszyfrowuje przesyłane faktury FA(3) XML do asercji w testach integracyjnych.
/// </summary>
public sealed class LoopbackKsefV2Server : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly RSA _tokenRsa;
    private readonly RSA _symRsa;
    private readonly X509Certificate2 _tokenCert;
    private readonly X509Certificate2 _symCert;
    private readonly string _tokenPublicKeyId;
    private readonly string _symPublicKeyId;

    private readonly ConcurrentDictionary<string, long> _challenges = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _authPolls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (byte[] Key32, byte[] Iv16)> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StoredInvoice> _invoices = new(StringComparer.Ordinal);
    private readonly ConcurrentBag<string> _closedSessions = [];
    private readonly ConcurrentQueue<string> _receivedFa3Xmls = new();

    private int _certRequests;
    private int _totalSubmissions;

    public string BaseUrl { get; }
    public string ExpectedToken { get; set; } = "20261119-TEST-KSEF-TOKEN-ABCDEF123456";
    public int AuthPendingPollsBeforeSuccess { get; set; } = 0;
    public int NextInvoiceStatusCode { get; set; } = 200;
    public string NextInvoiceStatusDescription { get; set; } = "Sukces";
    public Dictionary<string, string>? NextInvoiceStatusExtensions { get; set; }
    public bool FailUpoDownloadOnce { get; set; }
    public int SubmitDelayMs { get; set; }

    public int CertificateRequestCount => Volatile.Read(ref _certRequests);
    public int TotalSubmissionCount => Volatile.Read(ref _totalSubmissions);
    public IReadOnlyCollection<string> ClosedSessions => _closedSessions.ToArray();
    public IReadOnlyList<string> ReceivedFa3Xmls => _receivedFa3Xmls.ToArray();

    private sealed class StoredInvoice
    {
        public required string SessionRef { get; init; }
        public required string InvoiceRef { get; init; }
        public required string KsefNumber { get; init; }
        public required string PlainXml { get; init; }
    }

    private LoopbackKsefV2Server(
        WebApplication app,
        string baseUrl,
        RSA tokenRsa,
        RSA symRsa,
        X509Certificate2 tokenCert,
        X509Certificate2 symCert)
    {
        _app = app;
        BaseUrl = baseUrl;
        _tokenRsa = tokenRsa;
        _symRsa = symRsa;
        _tokenCert = tokenCert;
        _symCert = symCert;
        _tokenPublicKeyId = Convert.ToBase64String(SHA256.HashData(tokenCert.RawData));
        _symPublicKeyId = Convert.ToBase64String(SHA256.HashData(symCert.RawData));
    }

    public static async Task<LoopbackKsefV2Server> StartAsync()
    {
        var tokenRsa = RSA.Create(2048);
        var symRsa = RSA.Create(2048);
        var tokenCert = CreateSelfSignedCert(tokenRsa, "CN=KSeF Token Test Cert");
        var symCert = CreateSelfSignedCert(symRsa, "CN=KSeF Symmetric Test Cert");

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        LoopbackKsefV2Server? holder = null;

        app.MapGet("/v2/security/public-key-certificates", () =>
        {
            var s = holder!;
            Interlocked.Increment(ref s._certRequests);
            var now = DateTimeOffset.UtcNow;
            return Results.Ok(new[]
            {
                new
                {
                    certificate = Convert.ToBase64String(s._tokenCert.RawData),
                    certificateId = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("tok-cert"))),
                    publicKeyId = s._tokenPublicKeyId,
                    validFrom = now.AddDays(-1),
                    validTo = now.AddDays(30),
                    usage = new[] { "KsefTokenEncryption" }
                },
                new
                {
                    certificate = Convert.ToBase64String(s._symCert.RawData),
                    certificateId = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("sym-cert"))),
                    publicKeyId = s._symPublicKeyId,
                    validFrom = now.AddDays(-1),
                    validTo = now.AddDays(30),
                    usage = new[] { "SymmetricKeyEncryption" }
                }
            });
        });

        app.MapPost("/v2/auth/challenge", () =>
        {
            var s = holder!;
            var now = DateTimeOffset.UtcNow;
            var tsMs = now.ToUnixTimeMilliseconds();
            var challenge = $"20261119-CR-{Guid.NewGuid():N}"[..36];
            s._challenges[challenge] = tsMs;
            return Results.Ok(new
            {
                challenge,
                timestamp = now,
                timestampMs = tsMs,
                clientIp = "127.0.0.1"
            });
        });

        app.MapPost("/v2/auth/ksef-token", async (HttpRequest req) =>
        {
            var s = holder!;
            using var doc = await JsonDocument.ParseAsync(req.Body);
            var root = doc.RootElement;
            var challenge = root.GetProperty("challenge").GetString() ?? string.Empty;
            var encryptedTokenB64 = root.GetProperty("encryptedToken").GetString() ?? string.Empty;

            if (!s._challenges.TryGetValue(challenge, out var expectedTsMs))
            {
                return Problem(400, "Nieprawidłowe wyzwanie", "Challenge nieznany lub wygasły.");
            }

            string decrypted;
            try
            {
                var cipherBytes = Convert.FromBase64String(encryptedTokenB64);
                var plainBytes = s._tokenRsa.Decrypt(cipherBytes, RSAEncryptionPadding.OaepSHA256);
                decrypted = Encoding.UTF8.GetString(plainBytes);
            }
            catch
            {
                return Problem(400, "Błąd szyfrowania", "Nieprawidłowy szyfrogram RSA-OAEP-SHA256.");
            }

            var expectedPlain = $"{s.ExpectedToken}|{expectedTsMs}";
            if (!string.Equals(decrypted, expectedPlain, StringComparison.Ordinal))
            {
                return Problem(401, "Nieprawidłowy token KSeF", "Token lub znacznik czasu niezgodny.");
            }

            var authRef = $"20261119-AU-{Guid.NewGuid():N}"[..36];
            s._authPolls[authRef] = 0;
            return Results.Json(new
            {
                referenceNumber = authRef,
                authenticationToken = new
                {
                    token = $"op-{authRef}",
                    validUntil = DateTimeOffset.UtcNow.AddMinutes(10)
                }
            }, statusCode: 202);
        });

        app.MapGet("/v2/auth/rev2/{referenceNumber}", (string referenceNumber, HttpRequest req) =>
        {
            var s = holder!;
            if (!HasBearer(req, $"op-{referenceNumber}"))
                return Problem(401, "Unauthorized", "Brak poprawnego tokenu operacyjnego.");

            var pollNum = s._authPolls.AddOrUpdate(referenceNumber, 1, (_, c) => c + 1);
            if (pollNum <= s.AuthPendingPollsBeforeSuccess)
            {
                return Results.Ok(new
                {
                    status = new { code = 100, description = "Uwierzytelnianie w toku" }
                });
            }

            return Results.Ok(new
            {
                status = new { code = 200, description = "Uwierzytelnianie zakończone sukcesem" }
            });
        });

        app.MapPost("/v2/auth/token/redeem", (HttpRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.Headers.Authorization))
                return Problem(401, "Unauthorized", "Brak tokenu operacyjnego.");

            return Results.Ok(new
            {
                accessToken = new
                {
                    token = "ksef-v2-access-token-valid",
                    validUntil = DateTimeOffset.UtcNow.AddMinutes(15)
                },
                refreshToken = new
                {
                    token = "ksef-v2-refresh-token-valid",
                    validUntil = DateTimeOffset.UtcNow.AddDays(7)
                }
            });
        });

        app.MapPost("/v2/sessions/online", async (HttpRequest req) =>
        {
            var s = holder!;
            if (!HasBearer(req, "ksef-v2-access-token-valid"))
                return Problem(401, "Unauthorized", "Brak poprawnego accessToken.");

            using var doc = await JsonDocument.ParseAsync(req.Body);
            var root = doc.RootElement;
            var formCode = root.GetProperty("formCode");
            if (!string.Equals(formCode.GetProperty("systemCode").GetString(), "FA (3)", StringComparison.Ordinal))
            {
                return Problem(400, "Nieprawidłowy schemat", "Oczekiwano FA (3).");
            }

            var enc = root.GetProperty("encryption");
            var encKeyBytes = Convert.FromBase64String(enc.GetProperty("encryptedSymmetricKey").GetString()!);
            var iv = Convert.FromBase64String(enc.GetProperty("initializationVector").GetString()!);
            var symKey = s._symRsa.Decrypt(encKeyBytes, RSAEncryptionPadding.OaepSHA256);

            var sessionRef = $"20261119-SO-{Guid.NewGuid():N}"[..36];
            s._sessions[sessionRef] = (symKey, iv);

            return Results.Json(new
            {
                referenceNumber = sessionRef,
                validUntil = DateTimeOffset.UtcNow.AddHours(1)
            }, statusCode: 201);
        });

        app.MapPost("/v2/sessions/online/{sessionRef}/invoices", async (string sessionRef, HttpRequest req) =>
        {
            var s = holder!;
            if (!HasBearer(req, "ksef-v2-access-token-valid"))
                return Problem(401, "Unauthorized", "Brak poprawnego accessToken.");

            if (s.SubmitDelayMs > 0)
            {
                await Task.Delay(s.SubmitDelayMs);
            }

            if (!s._sessions.TryGetValue(sessionRef, out var crypto))
                return Problem(404, "Nieznana sesja", "Sesja nie istnieje.");

            using var doc = await JsonDocument.ParseAsync(req.Body);
            var root = doc.RootElement;
            var plainHash = root.GetProperty("invoiceHash").GetString()!;
            var plainSize = root.GetProperty("invoiceSize").GetInt64();
            var encHash = root.GetProperty("encryptedInvoiceHash").GetString()!;
            var encSize = root.GetProperty("encryptedInvoiceSize").GetInt64();
            var encBytes = Convert.FromBase64String(root.GetProperty("encryptedInvoiceContent").GetString()!);

            if (encBytes.LongLength != encSize || KsefV2Crypto.ComputeSha256Base64(encBytes) != encHash)
                return Problem(400, "Błąd skrótu", "Skrót lub rozmiar zaszyfrowanej faktury nie zgadza się.");

            var plainBytes = KsefV2Crypto.DecryptInvoiceAes256Cbc(encBytes, crypto.Key32, crypto.Iv16);
            if (plainBytes.LongLength != plainSize || KsefV2Crypto.ComputeSha256Base64(plainBytes) != plainHash)
                return Problem(400, "Błąd skrótu", "Skrót lub rozmiar odszyfrowanej faktury FA(3) nie zgadza się.");

            var plainXml = Encoding.UTF8.GetString(plainBytes);
            s._receivedFa3Xmls.Enqueue(plainXml);
            Interlocked.Increment(ref s._totalSubmissions);

            var invoiceRef = $"20261119-EE-{Guid.NewGuid():N}"[..36];
            var ksefNum = $"5261040828-20261119-{Guid.NewGuid():N}"[..35].ToUpperInvariant();
            s._invoices[$"{sessionRef}|{invoiceRef}"] = new StoredInvoice
            {
                SessionRef = sessionRef,
                InvoiceRef = invoiceRef,
                KsefNumber = ksefNum,
                PlainXml = plainXml
            };

            return Results.Json(new { referenceNumber = invoiceRef }, statusCode: 202);
        });

        app.MapPost("/v2/sessions/online/{sessionRef}/close", (string sessionRef, HttpRequest req) =>
        {
            var s = holder!;
            if (!HasBearer(req, "ksef-v2-access-token-valid"))
                return Problem(401, "Unauthorized", "Brak poprawnego accessToken.");

            s._closedSessions.Add(sessionRef);
            return Results.NoContent();
        });

        app.MapGet("/v2/sessions/{sessionRef}/invoices/{invoiceRef}", (string sessionRef, string invoiceRef, HttpRequest req) =>
        {
            var s = holder!;
            if (!HasBearer(req, "ksef-v2-access-token-valid"))
                return Problem(401, "Unauthorized", "Brak poprawnego accessToken.");

            if (!s._invoices.TryGetValue($"{sessionRef}|{invoiceRef}", out var stored))
                return Problem(404, "Not Found", "Nie znaleziono faktury w sesji.");

            var code = s.NextInvoiceStatusCode;
            return Results.Ok(new
            {
                ordinalNumber = 1,
                referenceNumber = stored.InvoiceRef,
                ksefNumber = code == 200 ? stored.KsefNumber : null,
                acquisitionDate = code == 200 ? DateTimeOffset.UtcNow : (DateTimeOffset?)null,
                status = new
                {
                    code,
                    description = s.NextInvoiceStatusDescription,
                    details = code >= 400 ? new[] { "Błąd semantyczny w polu P_2" } : Array.Empty<string>(),
                    extensions = s.NextInvoiceStatusExtensions
                }
            });
        });

        app.MapGet("/v2/sessions/{sessionRef}/invoices/{invoiceRef}/upo", (string sessionRef, string invoiceRef, HttpRequest req) =>
        {
            var s = holder!;
            if (!HasBearer(req, "ksef-v2-access-token-valid"))
                return Problem(401, "Unauthorized", "Brak poprawnego accessToken.");

            if (!s._invoices.TryGetValue($"{sessionRef}|{invoiceRef}", out var stored))
                return Problem(404, "Not Found", "Nie znaleziono faktury.");

            if (s.FailUpoDownloadOnce)
            {
                s.FailUpoDownloadOnce = false;
                return Problem(503, "Service Unavailable", "Chwilowy błąd generowania UPO.");
            }

            var upoXml = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <Potwierdzenie xmlns="http://upo.schematy.mf.gov.pl/KSeF/v4-3">
                  <NazwaPodmiotuPrzyjmujacego>Ministerstwo Finansów (Sandbox Test Loopback)</NazwaPodmiotuPrzyjmujacego>
                  <NumerReferencyjnySesji>{stored.SessionRef}</NumerReferencyjnySesji>
                  <Dokument>
                    <NumerKSeFDokumentu>{stored.KsefNumber}</NumerKSeFDokumentu>
                    <NumerReferencyjnyDokumentu>{stored.InvoiceRef}</NumerReferencyjnyDokumentu>
                  </Dokument>
                </Potwierdzenie>
                """;
            return Results.Text(upoXml, "application/xml", Encoding.UTF8);
        });

        app.MapGet("/v2/sessions/{sessionRef}/invoices/ksef/{ksefNumber}/upo", (string sessionRef, string ksefNumber, HttpRequest req) =>
        {
            if (!HasBearer(req, "ksef-v2-access-token-valid"))
                return Problem(401, "Unauthorized", "Brak poprawnego accessToken.");

            var upoXml = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <Potwierdzenie xmlns="http://upo.schematy.mf.gov.pl/KSeF/v4-3">
                  <NazwaPodmiotuPrzyjmujacego>Ministerstwo Finansów (Sandbox Test Loopback 440)</NazwaPodmiotuPrzyjmujacego>
                  <NumerReferencyjnySesji>{sessionRef}</NumerReferencyjnySesji>
                  <Dokument>
                    <NumerKSeFDokumentu>{ksefNumber}</NumerKSeFDokumentu>
                  </Dokument>
                </Potwierdzenie>
                """;
            return Results.Text(upoXml, "application/xml", Encoding.UTF8);
        });

        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        holder = new LoopbackKsefV2Server(app, $"{address.TrimEnd('/')}/v2", tokenRsa, symRsa, tokenCert, symCert);
        return holder;
    }

    private static bool HasBearer(HttpRequest req, string expected) =>
        string.Equals(req.Headers.Authorization.ToString(), $"Bearer {expected}", StringComparison.Ordinal);

    private static IResult Problem(int status, string title, string detail) =>
        Results.Json(new { status, title, detail }, contentType: "application/problem+json", statusCode: status);

    private static X509Certificate2 CreateSelfSignedCert(RSA rsa, string subject)
    {
        var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        _tokenCert.Dispose();
        _symCert.Dispose();
        _tokenRsa.Dispose();
        _symRsa.Dispose();
    }
}
