using System.ComponentModel.DataAnnotations;

namespace SportRental.Infrastructure.Domain;

/// <summary>
/// Docelowe środowisko API KSeF 2.0 Ministerstwa Finansów per wypożyczalnia.
/// </summary>
public enum KsefEnvironment
{
    /// <summary>Wyłącznie ręczny eksport plików KSeF FA(3) XML (bez wysyłki sieciowej).</summary>
    Disabled = 0,

    /// <summary>Oficjalny sandbox testowy MF: https://api-test.ksef.mf.gov.pl/v2</summary>
    Test = 1,

    /// <summary>Środowisko przedprodukcyjne Demo MF: https://api-demo.ksef.mf.gov.pl/v2</summary>
    Demo = 2,

    /// <summary>Środowisko produkcyjne MF: https://api.ksef.mf.gov.pl/v2</summary>
    Production = 3
}

/// <summary>
/// Stan przetwarzania faktury VAT w Krajowym Systemie e-Faktur (KSeF 2.0).
/// </summary>
public enum KsefSubmissionStatus
{
    NotSent = 0,
    Pending = 1,
    Accepted = 2,
    Rejected = 3,
    Error = 4,
    Submitting = 5
}

/// <summary>
/// Per-tenant konfiguracja bezpośredniej integracji z API KSeF 2.0 (v2).
/// Token KSeF jest szyfrowany w spoczynku przez ASP.NET Core DataProtection (<c>enc:v1:...</c>)
/// z izolacją per-tenant i nigdy nie jest zwracany w postaci jawnej przez API ani UI.
/// </summary>
public sealed class KsefConfig
{
    [Key]
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public KsefEnvironment Environment { get; set; } = KsefEnvironment.Disabled;

    /// <summary>
    /// Zaszyfrowany token autoryzacyjny KSeF (<c>enc:v1:...</c>).
    /// </summary>
    [MaxLength(4096)]
    public string? EncryptedToken { get; set; }

    /// <summary>
    /// Bezpieczny, zamaskowany podgląd tokenu (np. <c>2026...8f2a</c>) wyłącznie do informacji w UI.
    /// </summary>
    [MaxLength(64)]
    public string? TokenMaskedPreview { get; set; }

    /// <summary>
    /// Opcjonalna automatyczna wysyłka faktury do KSeF zaraz po wystawieniu (wyłączona domyślnie).
    /// </summary>
    public bool AutoSendOnIssue { get; set; }

    public DateTime? LastConnectionCheckUtc { get; set; }

    public bool? LastConnectionOk { get; set; }

    [MaxLength(500)]
    public string? LastConnectionMessage { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public Tenant? Tenant { get; set; }
}
