using System.ComponentModel.DataAnnotations;

namespace SportRental.Infrastructure.Domain;

/// <summary>
/// Faza 8c (Bookero parity #3): faktura VAT generowana z wynajmu.
/// Numer: FV/{YYYY}/{NNNN} per tenant per rok (atomic counter w InvoiceCounter).
/// </summary>
public class Invoice
{
    [Key]
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    /// <summary>Faktura dotyczy albo wynajmu, albo zamówienia towarów, nigdy obu naraz.</summary>
    public Guid? RentalId { get; set; }
    public Guid? SaleOrderId { get; set; }
    public Guid CustomerId { get; set; }

    /// <summary>Format FV/{YYYY}/{NNNN} np. FV/2026/0042. Unique per tenant.</summary>
    [Required, MaxLength(40)]
    public string Number { get; set; } = string.Empty;

    public DateTime IssuedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime DueAtUtc { get; set; } = DateTime.UtcNow.AddDays(14);

    public decimal NetAmount { get; set; }
    public decimal VatAmount { get; set; }
    public decimal GrossAmount { get; set; }

    /// <summary>"23%", "8%", "zw." — bez znaku.</summary>
    [Required, MaxLength(10)]
    public string VatRate { get; set; } = "23%";

    public InvoiceStatus Status { get; set; } = InvoiceStatus.Issued;

    [System.Text.Json.Serialization.JsonIgnore]
    public InvoiceRentalSnapshot? RentalSnapshot { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public InvoiceSaleSnapshot? SaleSnapshot { get; set; }

    /// <summary>Blob storage path do PDF, jeśli wygenerowany.</summary>
    [MaxLength(512)]
    public string? PdfUrl { get; set; }

    /// <summary>
    /// Niezmienny snapshot nabywcy zamrożony w chwili wystawienia faktury VAT (art. 106e ustawy o VAT).
    /// Gdy <c>BuyerFullName</c> jest niepuste, eksport KSeF FA(3), CSV i PDF korzystają wyłącznie z pól <c>Buyer*</c>,
    /// dzięki czemu późniejsze edycje profilu klienta lub kolejne zamówienia B2C/B2B nie modyfikują wystawionych faktur.
    /// </summary>
    [MaxLength(200)]
    public string? BuyerFullName { get; set; }

    [MaxLength(256)]
    public string? BuyerCompanyName { get; set; }

    [MaxLength(16)]
    public string? BuyerNip { get; set; }

    [MaxLength(512)]
    public string? BuyerAddress { get; set; }

    [MaxLength(256)]
    public string? BuyerEmail { get; set; }

    [MaxLength(64)]
    public string? BuyerPhoneNumber { get; set; }

    /// <summary>
    /// Niezmienny snapshot sprzedawcy zamrożony w chwili wystawienia faktury VAT (art. 106e ustawy o VAT).
    /// Dla historycznych rekordów sprzed migracji (gdy pola <c>Seller*</c> są null) kod czyta bieżące <c>CompanyInfo</c>.
    /// </summary>
    [MaxLength(200)]
    public string? SellerName { get; set; }

    [MaxLength(20)]
    public string? SellerNip { get; set; }

    [MaxLength(300)]
    public string? SellerAddress { get; set; }

    [MaxLength(16)]
    public string? SellerPostalCode { get; set; }

    [MaxLength(100)]
    public string? SellerCity { get; set; }

    [MaxLength(200)]
    public string? SellerEmail { get; set; }

    [MaxLength(32)]
    public string? SellerPhoneNumber { get; set; }

    // Integracja KSeF 2.0 (API v2 — sesja interaktywna online + numer KSeF + UPO)
    public KsefSubmissionStatus KsefStatus { get; set; } = KsefSubmissionStatus.NotSent;

    public KsefEnvironment? KsefEnvironment { get; set; }

    [MaxLength(128)]
    public string? KsefSessionReferenceNumber { get; set; }

    [MaxLength(128)]
    public string? KsefInvoiceReferenceNumber { get; set; }

    [MaxLength(64)]
    public string? KsefNumber { get; set; }

    public DateTime? KsefSubmittedAtUtc { get; set; }

    public DateTime? KsefAcceptedAtUtc { get; set; }

    /// <summary>Prywatna ścieżka w IFileStorage (kontener prywatny / _private) z oficjalnym XML UPO.</summary>
    [MaxLength(512)]
    public string? KsefUpoStoragePath { get; set; }

    public int? KsefLastStatusCode { get; set; }

    [MaxLength(1000)]
    public string? KsefLastError { get; set; }

    public Rental? Rental { get; set; }
    public SaleOrder? SaleOrder { get; set; }
    public Customer? Customer { get; set; }
    public Tenant? Tenant { get; set; }
}

public enum InvoiceStatus
{
    Draft = 0,
    Issued = 1,
    Paid = 2,
    Cancelled = 3
}

/// <summary>
/// Atomic counter per tenant per rok dla numerów faktur (FV/{YYYY}/{NNNN}).
/// PostgreSQL: UPDATE ... RETURNING NextNumber atomic.
/// </summary>
public class InvoiceCounter
{
    [Key]
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public int Year { get; set; }

    /// <summary>Następna do użycia liczba — incrementowana atomic per wystawienie.</summary>
    public long NextNumber { get; set; } = 1;
}
