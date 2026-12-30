using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;

namespace SportRental.Admin.Services;

/// <summary>
/// Synchronizacja wynajmów do Google Calendar partnera.
/// RefreshToken w spoczynku jest szyfrowany per-tenant przez ASP.NET Core DataProtection
/// (z kompatybilnością wsteczną dla niezaszyfrowanych rekordów historycznych).
/// </summary>
public interface IGoogleCalendarService
{
    Task ConnectTenantAsync(Guid tenantId, string authorizationCode, string redirectUri, CancellationToken ct = default);
    Task<GoogleCalendarConfig?> GetConfigAsync(Guid tenantId, CancellationToken ct = default);
    Task DisconnectTenantAsync(Guid tenantId, CancellationToken ct = default);
    Task SyncRentalAsync(Guid rentalId, CancellationToken ct = default);
    Task DeleteRentalEventAsync(Guid tenantId, Guid rentalId, CancellationToken ct = default);
    string BuildAuthorizationUrl(string redirectUri, Guid tenantId, string? protectedState = null);
}

public sealed class GoogleCalendarService : IGoogleCalendarService
{
    private const string CalendarScope = "https://www.googleapis.com/auth/calendar.events";
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private const string RevokeUrl = "https://oauth2.googleapis.com/revoke";
    private const string EncryptedPrefix = "enc:v1:";
    private const string ProtectorPurposePrefix = "SportRental.GoogleCalendar.RefreshToken.v1:";

    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<GoogleCalendarService> _logger;
    private readonly IDataProtectionProvider _dataProtection;

    public GoogleCalendarService(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        IHttpClientFactory httpFactory,
        IConfiguration config,
        ILogger<GoogleCalendarService> logger,
        IDataProtectionProvider? dataProtection = null)
    {
        _dbFactory = dbFactory;
        _httpFactory = httpFactory;
        _config = config;
        _logger = logger;
        _dataProtection = dataProtection ?? DataProtectionProvider.Create("SportRental.GoogleCalendar");
    }

    private (string clientId, string clientSecret) GetClientCreds()
    {
        var id = _config["GoogleOAuth:ClientId"] ?? _config["Google:ClientId"];
        var secret = _config["GoogleOAuth:ClientSecret"] ?? _config["Google:ClientSecret"];
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret))
            throw new InvalidOperationException("Brak GoogleOAuth credentials w konfiguracji.");
        return (id, secret);
    }

    public string BuildAuthorizationUrl(string redirectUri, Guid tenantId, string? protectedState = null)
    {
        var (clientId, _) = GetClientCreds();
        var scope = Uri.EscapeDataString($"openid email {CalendarScope}");
        var redir = Uri.EscapeDataString(redirectUri);
        var state = Uri.EscapeDataString(string.IsNullOrWhiteSpace(protectedState) ? tenantId.ToString("N") : protectedState);
        return "https://accounts.google.com/o/oauth2/v2/auth"
            + $"?client_id={clientId}"
            + $"&redirect_uri={redir}"
            + "&response_type=code"
            + $"&scope={scope}"
            + "&access_type=offline"
            + "&prompt=consent"
            + $"&state={state}";
    }

    public async Task ConnectTenantAsync(Guid tenantId, string authorizationCode, string redirectUri, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Wymagany niepusty identyfikator tenanta.", nameof(tenantId));

        await using (var precheckDb = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct))
        {
            var isDemo = await precheckDb.Tenants
                .IgnoreQueryFilters()
                .Where(t => t.Id == tenantId)
                .Select(t => (bool?)t.IsDemo)
                .FirstOrDefaultAsync(ct) ?? true;
            if (isDemo)
                throw new InvalidOperationException("Integracja OAuth Google Calendar jest wyłączona w trybie demo.");
        }

        var (clientId, clientSecret) = GetClientCreds();
        var http = _httpFactory.CreateClient();
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = authorizationCode,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code"
        });

        var resp = await http.PostAsync(TokenUrl, form, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Token exchange failed: {(int)resp.StatusCode} {json}");

        var token = JsonSerializer.Deserialize<TokenResponse>(json)
            ?? throw new InvalidOperationException("Token response empty.");
        if (string.IsNullOrWhiteSpace(token.RefreshToken))
            throw new InvalidOperationException("Brak refresh_token w odpowiedzi — prawdopodobnie konto już zatwierdziło scope (potrzebny prompt=consent).");

        var email = await FetchUserEmail(http, token.AccessToken ?? string.Empty, ct);
        var encryptedToken = ProtectRefreshToken(tenantId, token.RefreshToken);

        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var existing = await db.GoogleCalendarConfigs.FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
        if (existing != null)
        {
            existing.RefreshToken = encryptedToken;
            existing.ConnectedEmail = email;
            existing.IsActive = true;
        }
        else
        {
            db.GoogleCalendarConfigs.Add(new GoogleCalendarConfig
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                RefreshToken = encryptedToken,
                ConnectedEmail = email,
                CalendarId = "primary",
                IsActive = true,
                CreatedAtUtc = DateTime.UtcNow
            });
        }

        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Google Calendar connected for tenant {TenantId} (email {Email})", tenantId, email);
    }

    public async Task<GoogleCalendarConfig?> GetConfigAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            return null;

        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var cfg = await db.GoogleCalendarConfigs
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
        if (cfg != null)
        {
            // Nie zwracamy surowego ani zaszyfrowanego sekretu do warstwy UI
            cfg.RefreshToken = string.Empty;
        }
        return cfg;
    }

    public async Task DisconnectTenantAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            return;

        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var cfg = await db.GoogleCalendarConfigs.FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
        if (cfg == null) return;

        var isDemo = await db.Tenants
            .IgnoreQueryFilters()
            .Where(t => t.Id == tenantId)
            .Select(t => (bool?)t.IsDemo)
            .FirstOrDefaultAsync(ct) ?? true;

        if (!isDemo)
        {
            try
            {
                var rawRefreshToken = UnprotectRefreshToken(tenantId, cfg.RefreshToken);
                if (!string.IsNullOrWhiteSpace(rawRefreshToken))
                {
                    var http = _httpFactory.CreateClient();
                    await http.PostAsync(RevokeUrl + "?token=" + Uri.EscapeDataString(rawRefreshToken), null, ct);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Revoke token failed (continuing)");
            }
        }

        db.GoogleCalendarConfigs.Remove(cfg);
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Google Calendar disconnected for tenant {TenantId}", tenantId);
    }

    public async Task SyncRentalAsync(Guid rentalId, CancellationToken ct = default)
    {
        if (rentalId == Guid.Empty) return;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rental = await db.Rentals
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Include(r => r.Customer)
            .Include(r => r.Items)
                .ThenInclude(i => i.Product)
            .FirstOrDefaultAsync(r => r.Id == rentalId, ct);
        if (rental == null || rental.TenantId == Guid.Empty) return;

        // Hard rule (AGENTS.md): demo tenants nigdy nie wykonują wychodzącego ruchu (SMS/e-mail/kalendarz)
        var isDemoTenant = await db.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(t => t.Id == rental.TenantId)
            .Select(t => (bool?)t.IsDemo)
            .FirstOrDefaultAsync(ct) ?? true;
        if (isDemoTenant) return;

        db.RequireTenant(rental.TenantId);

        var cfg = await db.GoogleCalendarConfigs.FirstOrDefaultAsync(c => c.TenantId == rental.TenantId, ct);
        if (cfg == null || !cfg.IsActive) return;

        var existing = await db.GoogleCalendarEvents
            .FirstOrDefaultAsync(e => e.TenantId == rental.TenantId && e.RentalId == rentalId, ct);

        if (rental.Status == RentalStatus.Cancelled && existing == null)
            return;

        string rawRefreshToken;
        try
        {
            rawRefreshToken = UnprotectRefreshToken(rental.TenantId, cfg.RefreshToken);
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "Nie udało się odszyfrować refresh_token dla tenanta {TenantId}", rental.TenantId);
            return;
        }

        // Automatyczna migracja w locie dla historycznego rekordu plaintext
        if (!cfg.RefreshToken.StartsWith(EncryptedPrefix, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(rawRefreshToken))
        {
            cfg.RefreshToken = ProtectRefreshToken(rental.TenantId, rawRefreshToken);
        }

        var accessToken = await GetAccessTokenAsync(rawRefreshToken, ct);
        if (accessToken == null)
        {
            _logger.LogWarning("Nie udało się pobrać access_token dla tenant {TenantId}", rental.TenantId);
            return;
        }

        var http = _httpFactory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        var url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(cfg.CalendarId)}/events";

        if (rental.Status == RentalStatus.Cancelled)
        {
            var deleteResp = await http.DeleteAsync($"{url}/{Uri.EscapeDataString(existing!.EventId)}", ct);
            if (!deleteResp.IsSuccessStatusCode &&
                deleteResp.StatusCode != System.Net.HttpStatusCode.NotFound &&
                deleteResp.StatusCode != System.Net.HttpStatusCode.Gone)
            {
                var err = await deleteResp.Content.ReadAsStringAsync(ct);
                _logger.LogWarning(
                    "Google Calendar delete failed for cancelled rental {RentalId}: {Code} {Err}",
                    rentalId,
                    (int)deleteResp.StatusCode,
                    err);
                return;
            }

            db.GoogleCalendarEvents.Remove(existing);
            cfg.LastSyncAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            _logger.LogInformation("Google Calendar event {EventId} deleted for cancelled rental {RentalId}", existing.EventId, rentalId);
            return;
        }

        var eventBody = new
        {
            summary = $"Wynajem · {rental.Customer?.FullName ?? "Klient"}",
            description = BuildDescription(rental),
            start = new { dateTime = rental.StartDateUtc.ToString("yyyy-MM-ddTHH:mm:ssZ") },
            end = new { dateTime = rental.EndDateUtc.ToString("yyyy-MM-ddTHH:mm:ssZ") },
            colorId = "9"
        };

        HttpResponseMessage resp = existing == null
            ? await http.PostAsJsonAsync(url, eventBody, ct)
            : await http.PutAsJsonAsync($"{url}/{Uri.EscapeDataString(existing.EventId)}", eventBody, ct);

        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync(ct);
            _logger.LogWarning("Google Calendar sync failed for rental {RentalId}: {Code} {Err}", rentalId, (int)resp.StatusCode, err);
            return;
        }

        var resultJson = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(resultJson);
        var eventId = doc.RootElement.GetProperty("id").GetString() ?? string.Empty;

        if (existing == null)
        {
            db.GoogleCalendarEvents.Add(new GoogleCalendarEvent
            {
                Id = Guid.NewGuid(),
                TenantId = rental.TenantId,
                RentalId = rentalId,
                EventId = eventId,
                CreatedAtUtc = DateTime.UtcNow
            });
        }
        else
        {
            existing.UpdatedAtUtc = DateTime.UtcNow;
        }

        cfg.LastSyncAtUtc = DateTime.UtcNow;
        cfg.SyncedCount++;
        await db.SaveChangesAsync(ct);

        _logger.LogInformation("Google Calendar event {EventId} synced for rental {RentalId}", eventId, rentalId);
    }

    public async Task DeleteRentalEventAsync(Guid tenantId, Guid rentalId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || rentalId == Guid.Empty) return;

        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var isDemoTenant = await db.Tenants
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => (bool?)t.IsDemo)
            .FirstOrDefaultAsync(ct) ?? true;
        if (isDemoTenant) return;

        var cfg = await db.GoogleCalendarConfigs.FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
        var existing = await db.GoogleCalendarEvents
            .FirstOrDefaultAsync(e => e.TenantId == tenantId && e.RentalId == rentalId, ct);
        if (cfg == null || !cfg.IsActive || existing == null || string.IsNullOrWhiteSpace(existing.EventId))
            return;

        string rawRefreshToken;
        try
        {
            rawRefreshToken = UnprotectRefreshToken(tenantId, cfg.RefreshToken);
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "Nie udało się odszyfrować refresh_token dla tenanta {TenantId}", tenantId);
            return;
        }

        var accessToken = await GetAccessTokenAsync(rawRefreshToken, ct);
        if (accessToken == null)
        {
            _logger.LogWarning("Nie udało się pobrać access_token przy usuwaniu eventu Google Calendar dla tenant {TenantId}", tenantId);
            return;
        }

        var http = _httpFactory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        var url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(cfg.CalendarId)}/events/{Uri.EscapeDataString(existing.EventId)}";

        var deleteResp = await http.DeleteAsync(url, ct);
        if (!deleteResp.IsSuccessStatusCode &&
            deleteResp.StatusCode != System.Net.HttpStatusCode.NotFound &&
            deleteResp.StatusCode != System.Net.HttpStatusCode.Gone)
        {
            var err = await deleteResp.Content.ReadAsStringAsync(ct);
            _logger.LogWarning(
                "Google Calendar delete failed before hard-deleting rental {RentalId}: {Code} {Err}",
                rentalId,
                (int)deleteResp.StatusCode,
                err);
            return;
        }

        db.GoogleCalendarEvents.Remove(existing);
        cfg.LastSyncAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Google Calendar event {EventId} deleted before removing rental {RentalId}", existing.EventId, rentalId);
    }

    internal string ProtectRefreshToken(Guid tenantId, string rawRefreshToken)
    {
        var protector = _dataProtection.CreateProtector($"{ProtectorPurposePrefix}{tenantId:N}");
        return EncryptedPrefix + protector.Protect(rawRefreshToken);
    }

    internal string UnprotectRefreshToken(Guid tenantId, string storedRefreshToken)
    {
        if (string.IsNullOrWhiteSpace(storedRefreshToken))
            return string.Empty;

        if (!storedRefreshToken.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
            return storedRefreshToken;

        var protector = _dataProtection.CreateProtector($"{ProtectorPurposePrefix}{tenantId:N}");
        return protector.Unprotect(storedRefreshToken[EncryptedPrefix.Length..]);
    }

    private static string BuildDescription(Rental rental)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(rental.Customer?.PhoneNumber))
            lines.Add($"Tel.: {rental.Customer.PhoneNumber}");
        if (!string.IsNullOrWhiteSpace(rental.Customer?.Email))
            lines.Add($"Email: {rental.Customer.Email}");
        lines.Add($"Status: {rental.Status}");
        lines.Add($"Kwota: {rental.TotalAmount:N2} zł");
        if (rental.Items?.Any() == true)
        {
            lines.Add("");
            lines.Add("Sprzęt:");
            foreach (var it in rental.Items)
            {
                var productLabel = !string.IsNullOrWhiteSpace(it.Product?.Name)
                    ? it.Product.Name
                    : $"Produkt {it.ProductId.ToString()[..8]}";
                lines.Add($"• {it.Quantity}× {productLabel}");
            }
        }
        if (!string.IsNullOrWhiteSpace(rental.Notes))
        {
            lines.Add("");
            lines.Add($"Notatki: {rental.Notes}");
        }
        return string.Join("\n", lines);
    }

    private async Task<string?> GetAccessTokenAsync(string refreshToken, CancellationToken ct)
    {
        var (clientId, clientSecret) = GetClientCreds();
        var http = _httpFactory.CreateClient();
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["refresh_token"] = refreshToken,
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["grant_type"] = "refresh_token"
        });
        var resp = await http.PostAsync(TokenUrl, form, ct);
        if (!resp.IsSuccessStatusCode) return null;
        var json = await resp.Content.ReadAsStringAsync(ct);
        var token = JsonSerializer.Deserialize<TokenResponse>(json);
        return token?.AccessToken;
    }

    private static async Task<string?> FetchUserEmail(HttpClient http, string accessToken, CancellationToken ct)
    {
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "https://www.googleapis.com/oauth2/v2/userinfo");
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
            var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("email", out var e) ? e.GetString() : null;
        }
        catch
        {
            return null;
        }
    }

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
        [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
        [JsonPropertyName("token_type")] public string? TokenType { get; set; }
    }
}
