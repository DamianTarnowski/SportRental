using System.ComponentModel.DataAnnotations;

namespace SportRental.Infrastructure.Domain;

/// <summary>
/// Faza 9c (Bookero parity): konfiguracja sync wynajmów do Google Calendar partnera.
/// Per tenant: refresh_token (OAuth) szyfrowany w spoczynku przez DataProtection (per-tenant purpose)
/// + ID kalendarza + flaga aktywności.
/// </summary>
public class GoogleCalendarConfig
{
    [Key]
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }

    /// <summary>OAuth refresh_token od Google (szyfrowany DataProtection z prefiksem enc:v1:).</summary>
    [Required, MaxLength(2048)]
    public string RefreshToken { get; set; } = string.Empty;

    /// <summary>ID kalendarza w Google ("primary" = główny kalendarz konta).</summary>
    [Required, MaxLength(256)]
    public string CalendarId { get; set; } = "primary";

    /// <summary>Email konta Google które autoryzowało (do informacji w UI).</summary>
    [MaxLength(256)]
    public string? ConnectedEmail { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastSyncAtUtc { get; set; }

    /// <summary>Ilość wynajmów ostatnio zsynchronizowanych (rolling counter).</summary>
    public int SyncedCount { get; set; }

    public Tenant? Tenant { get; set; }
}

/// <summary>
/// Per-rental mapping na Google event ID — żeby update modyfikował istniejący event.
/// </summary>
public class GoogleCalendarEvent
{
    [Key]
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid RentalId { get; set; }

    [Required, MaxLength(256)]
    public string EventId { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAtUtc { get; set; }
}
