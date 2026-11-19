using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Invoices.Ksef;

public sealed class KsefApiException(
    string message,
    HttpStatusCode? statusCode = null,
    int? ksefStatusCode = null,
    IReadOnlyList<string>? details = null,
    Exception? innerException = null)
    : Exception(message, innerException)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public int? KsefStatusCode { get; } = ksefStatusCode;
    public IReadOnlyList<string> Details { get; } = details ?? [];
}

public sealed record KsefPublicKeyCertificateInfo(
    string CertificateBase64,
    string CertificateId,
    string PublicKeyId,
    DateTimeOffset ValidFrom,
    DateTimeOffset ValidTo,
    IReadOnlyList<string> Usage);

public sealed record KsefChallengeResult(
    string Challenge,
    DateTimeOffset Timestamp,
    long TimestampMs,
    string? ClientIp);

public sealed record KsefAccessTokenResult(
    string AccessToken,
    DateTimeOffset ValidUntilUtc,
    string? RefreshToken);

public sealed record KsefOnlineSubmitResult(
    string SessionReferenceNumber,
    string InvoiceReferenceNumber);

public sealed record KsefInvoiceStatusResult(
    int StatusCode,
    string Description,
    IReadOnlyList<string> Details,
    string? KsefNumber,
    DateTimeOffset? AcquisitionDateUtc,
    string? UpoDownloadUrl,
    IReadOnlyDictionary<string, string>? Extensions = null);

public interface IKsefV2ApiClient
{
    string ResolveBaseUrl(KsefEnvironment environment);

    Task<IReadOnlyList<KsefPublicKeyCertificateInfo>> GetPublicKeyCertificatesAsync(
        KsefEnvironment environment,
        CancellationToken ct = default);

    Task<KsefChallengeResult> RequestChallengeAsync(
        KsefEnvironment environment,
        CancellationToken ct = default);

    Task<KsefAccessTokenResult> AuthenticateWithKsefTokenAsync(
        KsefEnvironment environment,
        string sellerNip,
        string ksefToken,
        bool bypassCache = false,
        CancellationToken ct = default);

    Task<KsefOnlineSubmitResult> SubmitInvoiceOnlineAsync(
        KsefEnvironment environment,
        string accessToken,
        byte[] fa3XmlBytes,
        Func<string, Task>? onSessionOpened = null,
        CancellationToken ct = default);

    Task<KsefInvoiceStatusResult> GetInvoiceStatusAsync(
        KsefEnvironment environment,
        string accessToken,
        string sessionReferenceNumber,
        string invoiceReferenceNumber,
        CancellationToken ct = default);

    Task<byte[]> DownloadInvoiceUpoAsync(
        KsefEnvironment environment,
        string accessToken,
        string sessionReferenceNumber,
        string invoiceReferenceNumber,
        CancellationToken ct = default);

    Task<byte[]> DownloadInvoiceUpoByKsefNumberAsync(
        KsefEnvironment environment,
        string accessToken,
        string sessionReferenceNumber,
        string ksefNumber,
        CancellationToken ct = default);
}

/// <summary>
/// Produkcyjny klient HTTP dla oficjalnego API KSeF 2.0 (v2.10.0) Ministerstwa Finansów:
/// <list type="bullet">
///   <item>Obsługuje środowiska <c>Test</c> (<c>api-test.ksef.mf.gov.pl/v2</c>), <c>Demo</c> i <c>Production</c> (z możliwością nadpisania bazowego URL w konfiguracji dla testów deterministycznych).</item>
///   <item>Buforuje certyfikaty klucza publicznego MF per środowisko z automatycznym odświeżaniem przed wygaśnięciem.</item>
///   <item>Używa rewizji <c>GET /auth/rev2/{referenceNumber}</c> i nagłówka <c>X-Error-Format: problem-details</c>.</item>
/// </list>
/// </summary>
public sealed class KsefV2ApiClient : IKsefV2ApiClient
{
    public const string HttpClientName = "KsefV2";

    public const string DefaultTestBaseUrl = "https://api-test.ksef.mf.gov.pl/v2";
    public const string DefaultDemoBaseUrl = "https://api-demo.ksef.mf.gov.pl/v2";
    public const string DefaultProductionBaseUrl = "https://api.ksef.mf.gov.pl/v2";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private sealed record CachedCertificates(
        IReadOnlyList<KsefPublicKeyCertificateInfo> Certificates,
        DateTimeOffset CachedUntilUtc);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<KsefV2ApiClient> _logger;
    private readonly ConcurrentDictionary<string, CachedCertificates> _certCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, KsefAccessTokenResult> _accessTokenCache = new(StringComparer.Ordinal);

    public KsefV2ApiClient(
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<KsefV2ApiClient> logger)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    public string ResolveBaseUrl(KsefEnvironment environment)
    {
        var configured = environment switch
        {
            KsefEnvironment.Test => _configuration["Ksef:TestBaseUrl"] ?? DefaultTestBaseUrl,
            KsefEnvironment.Demo => _configuration["Ksef:DemoBaseUrl"] ?? DefaultDemoBaseUrl,
            KsefEnvironment.Production => _configuration["Ksef:ProductionBaseUrl"] ?? DefaultProductionBaseUrl,
            _ => throw new InvalidOperationException("Integracja KSeF 2.0 jest wyłączona dla tej wypożyczalni.")
        };

        return configured.Trim().TrimEnd('/');
    }

    public async Task<IReadOnlyList<KsefPublicKeyCertificateInfo>> GetPublicKeyCertificatesAsync(
        KsefEnvironment environment,
        CancellationToken ct = default)
    {
        var baseUrl = ResolveBaseUrl(environment);
        var now = DateTimeOffset.UtcNow;

        if (_certCache.TryGetValue(baseUrl, out var cached) && cached.CachedUntilUtc > now)
        {
            return cached.Certificates;
        }

        using var client = CreateClient();
        using var req = CreateRequest(HttpMethod.Get, $"{baseUrl}/security/public-key-certificates");
        using var resp = await client.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, "pobieranie certyfikatów klucza publicznego KSeF", ct);

        var items = await resp.Content.ReadFromJsonAsync<List<PublicKeyCertificateWire>>(JsonOptions, ct)
            ?? throw new KsefApiException("Bramka KSeF zwróciła pustą listę certyfikatów publicznych.");

        var mapped = items
            .Where(i => !string.IsNullOrWhiteSpace(i.Certificate))
            .Select(i => new KsefPublicKeyCertificateInfo(
                CertificateBase64: i.Certificate!,
                CertificateId: i.CertificateId ?? string.Empty,
                PublicKeyId: i.PublicKeyId ?? string.Empty,
                ValidFrom: i.ValidFrom,
                ValidTo: i.ValidTo,
                Usage: i.Usage ?? []))
            .ToList();

        if (mapped.Count == 0)
        {
            throw new KsefApiException("Brak aktywnych certyfikatów publicznych w odpowiedzi KSeF.");
        }

        var earliestExpiry = mapped.Min(c => c.ValidTo);
        var cacheUntil = now.AddHours(6);
        if (earliestExpiry > now && earliestExpiry < cacheUntil)
        {
            cacheUntil = earliestExpiry.AddMinutes(-5);
        }

        _certCache[baseUrl] = new CachedCertificates(mapped, cacheUntil);
        return mapped;
    }

    public async Task<KsefChallengeResult> RequestChallengeAsync(
        KsefEnvironment environment,
        CancellationToken ct = default)
    {
        var baseUrl = ResolveBaseUrl(environment);
        using var client = CreateClient();
        using var req = CreateRequest(HttpMethod.Post, $"{baseUrl}/auth/challenge");
        using var resp = await client.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, "pobieranie wyzwania autoryzacyjnego KSeF (/auth/challenge)", ct);

        var wire = await resp.Content.ReadFromJsonAsync<ChallengeWire>(JsonOptions, ct)
            ?? throw new KsefApiException("Pusta odpowiedź z /auth/challenge.");

        if (string.IsNullOrWhiteSpace(wire.Challenge) || wire.TimestampMs <= 0)
        {
            throw new KsefApiException("Nieprawidłowa odpowiedź wyzwania /auth/challenge z bramki KSeF.");
        }

        return new KsefChallengeResult(wire.Challenge, wire.Timestamp, wire.TimestampMs, wire.ClientIp);
    }

    public async Task<KsefAccessTokenResult> AuthenticateWithKsefTokenAsync(
        KsefEnvironment environment,
        string sellerNip,
        string ksefToken,
        bool bypassCache = false,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sellerNip);
        ArgumentException.ThrowIfNullOrWhiteSpace(ksefToken);

        var baseUrl = ResolveBaseUrl(environment);
        var cacheKey = ComputeAccessTokenCacheKey(baseUrl, sellerNip, ksefToken);
        if (!bypassCache
            && _accessTokenCache.TryGetValue(cacheKey, out var cachedToken)
            && cachedToken.ValidUntilUtc > DateTimeOffset.UtcNow.AddSeconds(60))
        {
            return cachedToken;
        }

        var certs = await GetPublicKeyCertificatesAsync(environment, ct);
        var tokenCertInfo = SelectActiveCertificate(certs, "KsefTokenEncryption");

        var challenge = await RequestChallengeAsync(environment, ct);
        string encryptedToken;
        using (var cert = KsefV2Crypto.LoadCertificateFromBase64Der(tokenCertInfo.CertificateBase64))
        {
            encryptedToken = KsefV2Crypto.EncryptTokenForChallenge(ksefToken, challenge.TimestampMs, cert);
        }

        using var client = CreateClient();

        // 1. Inicjalizacja uwierzytelniania tokenem KSeF
        var initBody = new InitTokenAuthWire
        {
            Challenge = challenge.Challenge,
            ContextIdentifier = new ContextIdentifierWire { Type = "Nip", Value = sellerNip },
            EncryptedToken = encryptedToken,
            PublicKeyId = string.IsNullOrWhiteSpace(tokenCertInfo.PublicKeyId) ? null : tokenCertInfo.PublicKeyId
        };

        using var initReq = CreateJsonRequest(HttpMethod.Post, $"{baseUrl}/auth/ksef-token", initBody);
        using var initResp = await client.SendAsync(initReq, ct);
        if (initResp.StatusCode == HttpStatusCode.BadRequest)
        {
            // Rotacja certyfikatów MF może spowodować HTTP 400 na kluczu publicznym — unieważnij cache certyfikatów.
            _certCache.TryRemove(baseUrl, out _);
        }
        await EnsureSuccessAsync(initResp, "uwierzytelnienie tokenem KSeF (/auth/ksef-token)", ct);

        var initResult = await initResp.Content.ReadFromJsonAsync<AuthInitResponseWire>(JsonOptions, ct)
            ?? throw new KsefApiException("Pusta odpowiedź inicjalizacji uwierzytelniania KSeF.");

        var authRef = initResult.ReferenceNumber;
        var operationToken = initResult.AuthenticationToken?.Token;
        if (string.IsNullOrWhiteSpace(authRef) || string.IsNullOrWhiteSpace(operationToken))
        {
            throw new KsefApiException("Bramka KSeF nie zwróciła numeru referencyjnego lub tokenu operacji uwierzytelniania.");
        }

        // 2. Oczekiwanie na zakończenie operacji uwierzytelniania (GET /auth/rev2/{referenceNumber})
        var pollDelayMs = 200;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (true)
        {
            using var statusReq = CreateRequest(HttpMethod.Get, $"{baseUrl}/auth/rev2/{Uri.EscapeDataString(authRef)}", operationToken);
            using var statusResp = await client.SendAsync(statusReq, ct);
            await EnsureSuccessAsync(statusResp, "sprawdzanie statusu uwierzytelniania KSeF", ct);

            var statusWire = await statusResp.Content.ReadFromJsonAsync<AuthStatusResponseWire>(JsonOptions, ct)
                ?? throw new KsefApiException("Pusta odpowiedź statusu uwierzytelniania KSeF.");

            var code = statusWire.Status?.Code ?? 0;
            if (code == 200)
            {
                break;
            }

            if (code >= 400)
            {
                if (code == 450)
                {
                    _certCache.TryRemove(baseUrl, out _);
                }

                var details = statusWire.Status?.Details ?? [];
                var desc = FormatStatusMessage(statusWire.Status?.Description, details);
                throw new KsefApiException(
                    $"Uwierzytelnianie KSeF odrzucone (kod {code}): {desc}",
                    statusResp.StatusCode,
                    code,
                    details);
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new KsefApiException(
                    $"Przekroczono czas oczekiwania na potwierdzenie uwierzytelniania KSeF (ostatni kod: {code}).",
                    ksefStatusCode: code);
            }

            await Task.Delay(pollDelayMs, ct);
            pollDelayMs = Math.Min(pollDelayMs * 2, 1500);
        }

        // 3. Pobranie docelowego accessToken (POST /auth/token/redeem)
        using var redeemReq = CreateRequest(HttpMethod.Post, $"{baseUrl}/auth/token/redeem", operationToken);
        using var redeemResp = await client.SendAsync(redeemReq, ct);
        await EnsureSuccessAsync(redeemResp, "wymiana tokenu operacyjnego na accessToken (/auth/token/redeem)", ct);

        var redeemWire = await redeemResp.Content.ReadFromJsonAsync<RedeemTokenResponseWire>(JsonOptions, ct)
            ?? throw new KsefApiException("Pusta odpowiedź z /auth/token/redeem.");

        if (string.IsNullOrWhiteSpace(redeemWire.AccessToken?.Token))
        {
            throw new KsefApiException("Bramka KSeF nie zwróciła tokenu dostępowego (accessToken).");
        }

        var tokenResult = new KsefAccessTokenResult(
            AccessToken: redeemWire.AccessToken.Token,
            ValidUntilUtc: redeemWire.AccessToken.ValidUntil,
            RefreshToken: redeemWire.RefreshToken?.Token);

        _accessTokenCache[cacheKey] = tokenResult;
        return tokenResult;
    }

    public async Task<KsefOnlineSubmitResult> SubmitInvoiceOnlineAsync(
        KsefEnvironment environment,
        string accessToken,
        byte[] fa3XmlBytes,
        Func<string, Task>? onSessionOpened = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        if (fa3XmlBytes is null || fa3XmlBytes.Length == 0)
            throw new ArgumentException("Brak treści faktury FA(3) XML.", nameof(fa3XmlBytes));

        var baseUrl = ResolveBaseUrl(environment);
        var certs = await GetPublicKeyCertificatesAsync(environment, ct);
        var symCertInfo = SelectActiveCertificate(certs, "SymmetricKeyEncryption");

        var (key32, iv16) = KsefV2Crypto.GenerateSymmetricKeyAndIv();
        string encryptedSymKey;
        using (var cert = KsefV2Crypto.LoadCertificateFromBase64Der(symCertInfo.CertificateBase64))
        {
            encryptedSymKey = KsefV2Crypto.EncryptSymmetricKey(key32, cert);
        }

        var encryptedPkg = KsefV2Crypto.EncryptInvoiceAes256Cbc(fa3XmlBytes, key32, iv16);
        using var client = CreateClient();

        // 1. Otwarcie sesji interaktywnej online (FA (3), 1-0E)
        var openBody = new OpenOnlineSessionWire
        {
            FormCode = new FormCodeWire
            {
                SystemCode = "FA (3)",
                SchemaVersion = "1-0E",
                Value = "FA"
            },
            Encryption = new EncryptionInfoWire
            {
                EncryptedSymmetricKey = encryptedSymKey,
                InitializationVector = Convert.ToBase64String(iv16),
                PublicKeyId = string.IsNullOrWhiteSpace(symCertInfo.PublicKeyId) ? null : symCertInfo.PublicKeyId
            }
        };

        using var openReq = CreateJsonRequest(HttpMethod.Post, $"{baseUrl}/sessions/online", openBody, accessToken);
        using var openResp = await client.SendAsync(openReq, ct);
        if (openResp.StatusCode == HttpStatusCode.BadRequest)
        {
            _certCache.TryRemove(baseUrl, out _);
        }
        await EnsureSuccessAsync(openResp, "otwarcie sesji interaktywnej KSeF (/sessions/online)", ct);

        var openWire = await openResp.Content.ReadFromJsonAsync<OpenOnlineSessionResponseWire>(JsonOptions, ct)
            ?? throw new KsefApiException("Pusta odpowiedź otwarcia sesji online KSeF.");

        var sessionRef = openWire.ReferenceNumber;
        if (string.IsNullOrWhiteSpace(sessionRef))
        {
            throw new KsefApiException("Bramka KSeF nie zwróciła numeru referencyjnego sesji online.");
        }

        if (onSessionOpened is not null)
        {
            await onSessionOpened(sessionRef);
        }

        try
        {
            // 2. Wysłanie zaszyfrowanej faktury FA(3)
            var sendBody = new SendInvoiceWire
            {
                InvoiceHash = encryptedPkg.PlainSha256Base64,
                InvoiceSize = encryptedPkg.PlainSize,
                EncryptedInvoiceHash = encryptedPkg.EncryptedSha256Base64,
                EncryptedInvoiceSize = encryptedPkg.EncryptedSize,
                EncryptedInvoiceContent = Convert.ToBase64String(encryptedPkg.EncryptedBytes)
            };

            using var sendReq = CreateJsonRequest(
                HttpMethod.Post,
                $"{baseUrl}/sessions/online/{Uri.EscapeDataString(sessionRef)}/invoices",
                sendBody,
                accessToken);
            using var sendResp = await client.SendAsync(sendReq, ct);
            await EnsureSuccessAsync(sendResp, "wysłanie faktury FA(3) w sesji online KSeF", ct);

            var sendWire = await sendResp.Content.ReadFromJsonAsync<SendInvoiceResponseWire>(JsonOptions, ct)
                ?? throw new KsefApiException("Pusta odpowiedź wysyłki faktury w sesji KSeF.");

            if (string.IsNullOrWhiteSpace(sendWire.ReferenceNumber))
            {
                throw new KsefApiException("Bramka KSeF nie zwróciła numeru referencyjnego faktury.");
            }

            return new KsefOnlineSubmitResult(sessionRef, sendWire.ReferenceNumber);
        }
        finally
        {
            // 3. Zawsze zamykamy sesję interaktywną (MF generuje UPO dopiero po zamknięciu / przetworzeniu).
            try
            {
                using var closeReq = CreateRequest(
                    HttpMethod.Post,
                    $"{baseUrl}/sessions/online/{Uri.EscapeDataString(sessionRef)}/close",
                    accessToken);
                using var closeResp = await client.SendAsync(closeReq, CancellationToken.None);
                if (!closeResp.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "KSeF close session {SessionRef} returned HTTP {StatusCode}",
                        sessionRef,
                        (int)closeResp.StatusCode);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Nie udało się zamknąć sesji online KSeF {SessionRef}", sessionRef);
            }
        }
    }

    public async Task<KsefInvoiceStatusResult> GetInvoiceStatusAsync(
        KsefEnvironment environment,
        string accessToken,
        string sessionReferenceNumber,
        string invoiceReferenceNumber,
        CancellationToken ct = default)
    {
        var baseUrl = ResolveBaseUrl(environment);
        using var client = CreateClient();
        using var req = CreateRequest(
            HttpMethod.Get,
            $"{baseUrl}/sessions/{Uri.EscapeDataString(sessionReferenceNumber)}/invoices/{Uri.EscapeDataString(invoiceReferenceNumber)}",
            accessToken);
        using var resp = await client.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, "pobieranie statusu faktury w KSeF", ct);

        var wire = await resp.Content.ReadFromJsonAsync<SessionInvoiceStatusResponseWire>(JsonOptions, ct)
            ?? throw new KsefApiException("Pusta odpowiedź statusu faktury KSeF.");

        var mergedDetails = new List<string>();
        if (wire.Status?.Details is { Count: > 0 })
        {
            mergedDetails.AddRange(wire.Status.Details.Where(d => !string.IsNullOrWhiteSpace(d)));
        }

        var extensions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (wire.Status?.Extensions is { Count: > 0 })
        {
            foreach (var (key, value) in wire.Status.Extensions)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    extensions[key] = value.Trim();
                    mergedDetails.Add($"{key}={value.Trim()}");
                }
            }
        }

        return new KsefInvoiceStatusResult(
            StatusCode: wire.Status?.Code ?? 0,
            Description: wire.Status?.Description ?? "Brak opisu statusu",
            Details: mergedDetails,
            KsefNumber: wire.KsefNumber,
            AcquisitionDateUtc: wire.AcquisitionDate,
            UpoDownloadUrl: wire.UpoDownloadUrl,
            Extensions: extensions);
    }

    public Task<byte[]> DownloadInvoiceUpoAsync(
        KsefEnvironment environment,
        string accessToken,
        string sessionReferenceNumber,
        string invoiceReferenceNumber,
        CancellationToken ct = default)
    {
        var baseUrl = ResolveBaseUrl(environment);
        var url = $"{baseUrl}/sessions/{Uri.EscapeDataString(sessionReferenceNumber)}/invoices/{Uri.EscapeDataString(invoiceReferenceNumber)}/upo";
        return DownloadUpoFromUrlAsync(url, accessToken, ct);
    }

    public Task<byte[]> DownloadInvoiceUpoByKsefNumberAsync(
        KsefEnvironment environment,
        string accessToken,
        string sessionReferenceNumber,
        string ksefNumber,
        CancellationToken ct = default)
    {
        var baseUrl = ResolveBaseUrl(environment);
        var url = $"{baseUrl}/sessions/{Uri.EscapeDataString(sessionReferenceNumber)}/invoices/ksef/{Uri.EscapeDataString(ksefNumber)}/upo";
        return DownloadUpoFromUrlAsync(url, accessToken, ct);
    }

    private async Task<byte[]> DownloadUpoFromUrlAsync(string url, string accessToken, CancellationToken ct)
    {
        using var client = CreateClient();
        using var req = CreateRequest(HttpMethod.Get, url, accessToken);
        req.Headers.Accept.Clear();
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xml"));

        using var resp = await client.SendAsync(req, ct);
        await EnsureSuccessAsync(resp, "pobieranie dokumentu UPO XML z KSeF", ct);

        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length == 0)
        {
            throw new KsefApiException("Bramka KSeF zwróciła pusty dokument UPO XML.");
        }

        return bytes;
    }

    private static KsefPublicKeyCertificateInfo SelectActiveCertificate(
        IReadOnlyList<KsefPublicKeyCertificateInfo> certs,
        string usage)
    {
        var now = DateTimeOffset.UtcNow;
        var matching = certs
            .Where(c => c.Usage.Any(u => string.Equals(u, usage, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (matching.Count == 0)
        {
            throw new KsefApiException($"Brak certyfikatu publicznego KSeF dla przeznaczenia '{usage}'.");
        }

        var active = matching
            .Where(c => c.ValidFrom <= now && c.ValidTo > now)
            .OrderByDescending(c => c.ValidTo)
            .FirstOrDefault();

        if (active is null)
        {
            throw new KsefApiException($"Wszystkie certyfikaty publiczne KSeF dla przeznaczenia '{usage}' wygasły lub nie są jeszcze aktywne.");
        }

        return active;
    }

    private static string ComputeAccessTokenCacheKey(string baseUrl, string sellerNip, string ksefToken)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{baseUrl}|{sellerNip}|{ksefToken.Trim()}"));
        return Convert.ToHexString(hash);
    }

    private HttpClient CreateClient() => _httpClientFactory.CreateClient(HttpClientName);

    private static HttpRequestMessage CreateRequest(HttpMethod method, string url, string? bearerToken = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("X-Error-Format", "problem-details");
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }
        return req;
    }

    private static HttpRequestMessage CreateJsonRequest<T>(HttpMethod method, string url, T body, string? bearerToken = null)
    {
        var req = CreateRequest(method, url, bearerToken);
        var json = JsonSerializer.Serialize(body, JsonOptions);
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return req;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage resp, string operation, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode)
        {
            return;
        }

        if (resp.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAfterText = resp.Headers.RetryAfter?.Delta is { } delta
                ? $" Ponów za {Math.Ceiling(delta.TotalSeconds)} s."
                : resp.Headers.RetryAfter?.Date is { } date
                    ? $" Ponów po {date:HH:mm:ss} UTC."
                    : " Spróbuj ponownie za chwilę.";
            throw new KsefApiException(
                $"Bramka KSeF ograniczyła liczbę zapytań (HTTP 429) podczas '{operation}'.{retryAfterText}",
                resp.StatusCode);
        }

        var rawBody = await resp.Content.ReadAsStringAsync(ct);
        var detail = ExtractProblemMessage(rawBody);
        var message = string.IsNullOrWhiteSpace(detail)
            ? $"Błąd KSeF podczas '{operation}' (HTTP {(int)resp.StatusCode})."
            : $"Błąd KSeF podczas '{operation}' (HTTP {(int)resp.StatusCode}): {detail}";
        throw new KsefApiException(message, resp.StatusCode);
    }

    private static string ExtractProblemMessage(string rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            var parts = new List<string>();
            if (root.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String)
                parts.Add(titleEl.GetString()!);
            if (root.TryGetProperty("detail", out var detailEl) && detailEl.ValueKind == JsonValueKind.String)
                parts.Add(detailEl.GetString()!);
            if (root.TryGetProperty("errors", out var errorsEl) && errorsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var err in errorsEl.EnumerateArray().Take(3))
                {
                    if (err.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String)
                        parts.Add(d.GetString()!);
                }
            }

            if (parts.Count > 0)
            {
                return string.Join(" — ", parts.Distinct(StringComparer.Ordinal));
            }
        }
        catch (JsonException)
        {
            // Plain text lub XML błędu
        }

        return rawBody.Length <= 300 ? rawBody.Trim() : rawBody[..300].Trim() + "...";
    }

    private static string FormatStatusMessage(string? description, IReadOnlyList<string> details)
    {
        var baseText = string.IsNullOrWhiteSpace(description) ? "Odrzucono przez KSeF" : description.Trim();
        return details.Count == 0 ? baseText : $"{baseText} ({string.Join("; ", details)})";
    }

    private sealed class PublicKeyCertificateWire
    {
        public string? Certificate { get; set; }
        public string? CertificateId { get; set; }
        public string? PublicKeyId { get; set; }
        public DateTimeOffset ValidFrom { get; set; }
        public DateTimeOffset ValidTo { get; set; }
        public List<string>? Usage { get; set; }
    }

    private sealed class ChallengeWire
    {
        public string? Challenge { get; set; }
        public DateTimeOffset Timestamp { get; set; }
        public long TimestampMs { get; set; }
        public string? ClientIp { get; set; }
    }

    private sealed class InitTokenAuthWire
    {
        public required string Challenge { get; set; }
        public required ContextIdentifierWire ContextIdentifier { get; set; }
        public required string EncryptedToken { get; set; }
        public string? PublicKeyId { get; set; }
    }

    private sealed class ContextIdentifierWire
    {
        public required string Type { get; set; }
        public required string Value { get; set; }
    }

    private sealed class AuthInitResponseWire
    {
        public string? ReferenceNumber { get; set; }
        public TokenInfoWire? AuthenticationToken { get; set; }
    }

    private sealed class TokenInfoWire
    {
        public string? Token { get; set; }
        public DateTimeOffset ValidUntil { get; set; }
    }

    private sealed class AuthStatusResponseWire
    {
        public StatusInfoWire? Status { get; set; }
    }

    private sealed class RedeemTokenResponseWire
    {
        public TokenInfoWire? AccessToken { get; set; }
        public TokenInfoWire? RefreshToken { get; set; }
    }

    private sealed class OpenOnlineSessionWire
    {
        public required FormCodeWire FormCode { get; set; }
        public required EncryptionInfoWire Encryption { get; set; }
    }

    private sealed class FormCodeWire
    {
        public required string SystemCode { get; set; }
        public required string SchemaVersion { get; set; }
        public required string Value { get; set; }
    }

    private sealed class EncryptionInfoWire
    {
        public required string EncryptedSymmetricKey { get; set; }
        public required string InitializationVector { get; set; }
        public string? PublicKeyId { get; set; }
    }

    private sealed class OpenOnlineSessionResponseWire
    {
        public string? ReferenceNumber { get; set; }
    }

    private sealed class SendInvoiceWire
    {
        public required string InvoiceHash { get; set; }
        public required long InvoiceSize { get; set; }
        public required string EncryptedInvoiceHash { get; set; }
        public required long EncryptedInvoiceSize { get; set; }
        public required string EncryptedInvoiceContent { get; set; }
    }

    private sealed class SendInvoiceResponseWire
    {
        public string? ReferenceNumber { get; set; }
    }

    private sealed class SessionInvoiceStatusResponseWire
    {
        public string? KsefNumber { get; set; }
        public DateTimeOffset? AcquisitionDate { get; set; }
        public string? UpoDownloadUrl { get; set; }
        public StatusInfoWire? Status { get; set; }
    }

    private sealed class StatusInfoWire
    {
        public int Code { get; set; }
        public string? Description { get; set; }
        public List<string>? Details { get; set; }
        public Dictionary<string, string?>? Extensions { get; set; }
    }
}
