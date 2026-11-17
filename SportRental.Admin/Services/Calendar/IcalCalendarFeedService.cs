using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;

namespace SportRental.Admin.Services.Calendar;

public interface IIcalCalendarFeedService
{
    Task<string> GetSubscriptionTokenAsync(Guid tenantId, CancellationToken ct = default);

    Task<string> RotateSubscriptionTokenAsync(
        Guid tenantId,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default);

    Task<(byte[] IcsBytes, string FileName)?> RenderFeedByTokenAsync(
        string token,
        CancellationToken ct = default);
}

/// <summary>
/// Podpisany, odwoływalny kanał kalendarza iCalendar (<c>.ics</c>, RFC 5545) per wypożyczalnia.
/// Token wiąże <c>TenantId</c> oraz <c>Tenant.IcalFeedVersion</c> za pomocą <see cref="IDataProtectionProvider"/>;
/// rotacja klucza inkrementuje wersję w bazie i natychmiast unieważnia wszystkie starsze linki subskrypcji.
/// </summary>
public sealed class IcalCalendarFeedService(
    IDbContextFactory<ApplicationDbContext> dbFactory,
    IDataProtectionProvider dataProtection,
    IAuditLogger auditLogger) : IIcalCalendarFeedService
{
    private const string ProtectorPurpose = "SportRental.Calendar.IcalFeed.v1";

    private readonly IDataProtector _protector = dataProtection.CreateProtector(ProtectorPurpose);

    private sealed record FeedTokenPayload(Guid TenantId, int Version);

    public async Task<string> GetSubscriptionTokenAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
        {
            throw new UnauthorizedAccessException("Wymagany kontekst wypożyczalni.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var version = await db.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => (int?)t.IcalFeedVersion)
            .FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("Nie znaleziono wypożyczalni.");

        var normalizedVersion = Math.Max(1, version);
        return EncodeToken(new FeedTokenPayload(tenantId, normalizedVersion));
    }

    public async Task<string> RotateSubscriptionTokenAsync(
        Guid tenantId,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
        {
            throw new UnauthorizedAccessException("Wymagany kontekst wypożyczalni.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            ?? throw new KeyNotFoundException("Nie znaleziono wypożyczalni.");

        tenant.IcalFeedVersion = Math.Max(1, tenant.IcalFeedVersion) + 1;
        await db.SaveChangesAsync(ct);

        await auditLogger.LogTenantActionAsync(
            tenantId: tenantId,
            action: "Calendar.IcalTokenRotated",
            entityType: "Tenant",
            entityId: tenantId,
            message: $"Unieważniono poprzednie linki iCal; aktywna wersja: {tenant.IcalFeedVersion}",
            actorUserId: actorUserId,
            actorName: actorName,
            cancellationToken: ct);

        return EncodeToken(new FeedTokenPayload(tenantId, tenant.IcalFeedVersion));
    }

    public async Task<(byte[] IcsBytes, string FileName)?> RenderFeedByTokenAsync(
        string token,
        CancellationToken ct = default)
    {
        var payload = TryDecodeToken(token);
        if (payload is null || payload.TenantId == Guid.Empty || payload.Version < 1)
        {
            return null;
        }

        await using var lookupDb = await dbFactory.CreateDbContextAsync(ct);
        var tenantInfo = await lookupDb.Tenants
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(t => t.Id == payload.TenantId)
            .Select(t => new { t.Id, t.Name, t.IcalFeedVersion })
            .FirstOrDefaultAsync(ct);

        if (tenantInfo is null || Math.Max(1, tenantInfo.IcalFeedVersion) != payload.Version)
        {
            return null;
        }

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantInfo.Id);

        var nowUtc = DateTime.UtcNow;
        var windowFromUtc = nowUtc.AddDays(-60);
        var windowToUtc = nowUtc.AddDays(365);

        var rentals = await db.Rentals
            .AsNoTracking()
            .Include(r => r.Customer)
            .Include(r => r.Items)
                .ThenInclude(i => i.Product)
            .Where(r => r.Status != RentalStatus.Cancelled &&
                        r.EndDateUtc >= windowFromUtc &&
                        r.StartDateUtc <= windowToUtc)
            .OrderBy(r => r.StartDateUtc)
            .Take(1000)
            .ToListAsync(ct);

        var lines = new List<string>(32 + rentals.Count * 12)
        {
            "BEGIN:VCALENDAR",
            "PRODID:-//RentSpot//Calendar Feed 1.0//PL",
            "VERSION:2.0",
            "CALSCALE:GREGORIAN",
            "METHOD:PUBLISH",
            $"X-WR-CALNAME:{EscapeIcsText($"RentSpot — {tenantInfo.Name}")}",
            "X-WR-TIMEZONE:Europe/Warsaw"
        };

        var dtStamp = FormatUtcTimestamp(nowUtc);
        foreach (var rental in rentals)
        {
            var shortCode = rental.Id.ToString("N")[..8].ToUpperInvariant();
            var customerLabel = MaskCustomerForCalendar(rental.Customer?.FullName);
            var itemsText = rental.Items.Count > 0
                ? string.Join(", ", rental.Items.Select(i => $"{i.Product?.Name ?? "Sprzęt"} x{i.Quantity}"))
                : "Sprzęt sportowy";

            var startLocal = PolishTimeZone.FromUtc(rental.StartDateUtc);
            var endLocal = PolishTimeZone.FromUtc(rental.EndDateUtc);
            var summary = $"[{shortCode}] {customerLabel} — {itemsText}";
            var description =
                $"Rezerwacja #{shortCode}\n" +
                $"Status: {FormatPolishStatus(rental.Status)}\n" +
                $"Wydanie (Warszawa): {startLocal:dd.MM.yyyy HH:mm}\n" +
                $"Zwrot (Warszawa): {endLocal:dd.MM.yyyy HH:mm}\n" +
                $"Pozycje: {itemsText}";

            var icsStatus = rental.Status == RentalStatus.Pending ? "TENTATIVE" : "CONFIRMED";
            var endUtc = rental.EndDateUtc > rental.StartDateUtc
                ? rental.EndDateUtc
                : rental.StartDateUtc.AddHours(1);

            lines.Add("BEGIN:VEVENT");
            lines.Add($"UID:rental-{rental.Id:D}@rentspot.pl");
            lines.Add($"DTSTAMP:{dtStamp}");
            lines.Add($"DTSTART:{FormatUtcTimestamp(rental.StartDateUtc)}");
            lines.Add($"DTEND:{FormatUtcTimestamp(endUtc)}");
            lines.Add($"STATUS:{icsStatus}");
            lines.Add($"SUMMARY:{EscapeIcsText(summary)}");
            lines.Add($"DESCRIPTION:{EscapeIcsText(description)}");
            lines.Add("END:VEVENT");
        }

        lines.Add("END:VCALENDAR");

        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            AppendFoldedLine(sb, line);
        }

        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(sb.ToString());
        return (bytes, $"rentspot-{tenantInfo.Id.ToString("N")[..8]}.ics");
    }

    private string EncodeToken(FeedTokenPayload payload)
    {
        var raw = JsonSerializer.SerializeToUtf8Bytes(payload);
        var protectedBytes = _protector.Protect(raw);
        return WebEncoders.Base64UrlEncode(protectedBytes);
    }

    private FeedTokenPayload? TryDecodeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var trimmed = token.Trim();
        if (trimmed.EndsWith(".ics", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        try
        {
            var protectedBytes = WebEncoders.Base64UrlDecode(trimmed);
            var raw = _protector.Unprotect(protectedBytes);
            return JsonSerializer.Deserialize<FeedTokenPayload>(raw);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Minimalizacja danych osobowych w kanale kalendarza (RODO): imię + inicjał nazwiska,
    /// bez numeru dokumentu, PESEL-u, telefonu ani adresu e-mail.
    /// </summary>
    public static string MaskCustomerForCalendar(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return "Klient";
        }

        var parts = fullName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1)
        {
            return parts[0];
        }

        var firstName = parts[0];
        var lastInitial = char.ToUpperInvariant(parts[^1][0]);
        return $"{firstName} {lastInitial}.";
    }

    private static string FormatUtcTimestamp(DateTime dt)
    {
        var utc = dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);
        return utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
    }

    private static string FormatPolishStatus(RentalStatus status) => status switch
    {
        RentalStatus.Pending => "Oczekująca",
        RentalStatus.Confirmed => "Potwierdzona",
        RentalStatus.Active => "Wydany sprzęt",
        RentalStatus.Completed => "Zakończona",
        _ => status.ToString()
    };

    private static string EscapeIcsText(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
             .Replace(";", "\\;", StringComparison.Ordinal)
             .Replace(",", "\\,", StringComparison.Ordinal)
             .Replace("\r\n", "\\n", StringComparison.Ordinal)
             .Replace("\r", "\\n", StringComparison.Ordinal)
             .Replace("\n", "\\n", StringComparison.Ordinal);

    /// <summary>
    /// Zawijanie wierszy zgodnie z RFC 5545 sekcja 3.1: maksymalnie 75 oktetów UTF-8 na linię
    /// bez rozcinania wielobajtowych znaków polskich w połowie sekwencji UTF-8, zakończone CRLF.
    /// </summary>
    public static void AppendFoldedLine(StringBuilder sb, string line)
    {
        const int maxOctetsFirst = 75;
        const int maxOctetsContinuation = 74; // po spacji kontynuacji zostaje 74 oktety

        var limit = maxOctetsFirst;
        var currentOctets = 0;
        var firstChunk = true;

        foreach (var rune in line.EnumerateRunes())
        {
            var runeText = rune.ToString();
            var runeBytes = Encoding.UTF8.GetByteCount(runeText);
            if (currentOctets + runeBytes > limit && currentOctets > 0)
            {
                sb.Append("\r\n ");
                firstChunk = false;
                limit = maxOctetsContinuation;
                currentOctets = 0;
            }

            sb.Append(runeText);
            currentOctets += runeBytes;
            _ = firstChunk;
        }

        sb.Append("\r\n");
    }
}
