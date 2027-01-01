namespace SportRental.Infrastructure.Domain
{
    public enum RentalStatus
    {
        Draft = 0,
        Pending = 1,
        Confirmed = 2,
        Active = 3,
        Completed = 4,
        Cancelled = 5
    }

    /// <summary>
    /// Źródło wypożyczenia - online (WASM klient) lub fizyczne (w wypożyczalni)
    /// </summary>
    public enum RentalSource
    {
        Online = 0,     // Wypożyczenie przez klienta WASM
        InStore = 1     // Wypożyczenie fizyczne w wypożyczalni
    }

    /// <summary>
    /// Typ wynajmu - godzinowy lub dzienny
    /// </summary>
    public enum RentalType
    {
        Daily = 0,      // Wynajem na dni
        Hourly = 1      // Wynajem na godziny
    }

    public class Rental
    {
        public Guid Id { get; set; }
        public Guid TenantId { get; set; }

        public Guid CustomerId { get; set; }
        public Customer? Customer { get; set; }

        public Guid? MarketplaceOrderId { get; set; }
        public MarketplaceOrder? MarketplaceOrder { get; set; }
        public int? OrderSequence { get; set; }

        public DateTime StartDateUtc { get; set; }
        public DateTime EndDateUtc { get; set; }

        public RentalStatus Status { get; set; } = RentalStatus.Draft;

        public decimal TotalAmount { get; set; }
        public decimal DepositAmount { get; set; }
        /// <summary>
        /// Kwota opłaty za wynajem faktycznie otrzymana od klienta. Nie obejmuje
        /// zwrotnego depozytu/kaucji przechowywanego osobno w DepositAmount.
        /// </summary>
        public decimal PaidAmount { get; set; }
        public string? PaymentIntentId { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public PendingRentalRefund? PendingRefund { get; set; }
        public string PaymentStatus { get; set; } = string.Empty;
        /// Cash / Card / Transfer / BLIK / Online — używane gdy płatność oznaczona ręcznie przez właściciela.
        public string? PaymentMethod { get; set; }
        /// Czas zatwierdzenia płatności (manualnej lub po Stripe webhook).
        public DateTime? PaidAtUtc { get; set; }
        /// Czas pobrania zwrotnego depozytu/kaucji; pozostaje zachowany po opłaceniu najmu.
        public DateTime? DepositPaidAtUtc { get; set; }
        public string? ContractUrl { get; set; }
        public string? Notes { get; set; }
        public string? IdempotencyKey { get; set; }

        // Regulamin właściwy dla tej wypożyczalni w chwili checkoutu.
        public string? RegulationsTextSnapshot { get; set; }
        public string? RegulationsHash { get; set; }
        public string? RegulationsVersion { get; set; }
        public string? RegulationsSource { get; set; }

        // SMS and Email tracking
        public bool IsSmsConfirmationSent { get; set; } = false;  // Czy wysłano SMS z prośbą o potwierdzenie
        public bool IsSmsConfirmed { get; set; } = false;          // Czy klient potwierdził SMS-em
        public bool IsEmailSent { get; set; } = false;
        /// <summary>Kiedy sklep dostał mail o tej rezerwacji. Null oznacza, że jeszcze go nie wysłaliśmy.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public DateTime? ShopNotifiedAtUtc { get; set; }
        public bool IsReminderSmsSent { get; set; } = false;
        public DateTime? ReminderSmsSentAtUtc { get; set; }
        public bool IsReminderEmailSent { get; set; } = false;
        public DateTime? ReminderEmailSentAtUtc { get; set; }

        // Dodatkowy "final" reminder 30 min przed końcem — niezależnie od RentalType.
        // Daily rental: primary (24h) + final (30min). Hourly: primary IS 30min — final pomijany.
        public bool IsFinalReminderSent { get; set; } = false;
        public DateTime? FinalReminderSentAtUtc { get; set; }

        // Prośby o wystawienie opinii po zakończeniu wynajmu — do 3 prób (+24h, +3d, +7d).
        public int ReviewRequestCount { get; set; } = 0;
        public DateTime? LastReviewRequestSentAtUtc { get; set; }

        // Źródło wypożyczenia
        public RentalSource Source { get; set; } = RentalSource.Online;

        // Typ wynajmu (godzinowy/dzienny)
        public RentalType RentalType { get; set; } = RentalType.Daily;
        public int? HoursRented { get; set; }  // Liczba godzin (tylko dla RentalType.Hourly)

        // Wydanie sprzętu
        public DateTime? IssuedAtUtc { get; set; }
        public Guid? IssuedByEmployeeId { get; set; }
        public Employee? IssuedByEmployee { get; set; }
        public string? IssueNotes { get; set; }

        // Zwrot sprzętu
        public DateTime? ReturnedAtUtc { get; set; }
        public Guid? ReturnedByEmployeeId { get; set; }
        public Employee? ReturnedByEmployee { get; set; }
        public string? ReturnNotes { get; set; }
        public decimal? ReturnDepositRefund { get; set; }  // Ile z depozytu zwrócono
        public decimal? DamageCharge { get; set; }         // Opłata za uszkodzenia
        public decimal? DepositAppliedToDamage { get; set; }
        // Keep the receipt as one domain value. Scalar storage also supports
        // providers that cannot materialize nullable EF complex properties.
        [System.Text.Json.Serialization.JsonIgnore]
        public Guid? DamageReceiptId { get; private set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public string? DamagePaymentMethod { get; private set; }
        public decimal? DamagePaidAmount { get; set; }
        public DateTime? DamagePaidAtUtc { get; set; }

        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        [System.Text.Json.Serialization.JsonIgnore]
        public DamageReceipt? DamagePayment
        {
            get => (DamageReceiptId, DamagePaidAmount, DamagePaymentMethod, DamagePaidAtUtc) switch
            {
                (Guid id, decimal amount, string method, DateTime at) =>
                    new DamageReceipt { Id = id, Amount = amount, Method = method, PaidAtUtc = at },
                _ => null
            };
            set
            {
                DamageReceiptId = value?.Id;
                DamagePaidAmount = value?.Amount;
                DamagePaymentMethod = value?.Method;
                DamagePaidAtUtc = value?.PaidAtUtc;
            }
        }

        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

        public List<RentalItem> Items { get; set; } = new();

        /// <summary>Towary kupione razem z wynajmem. Ich kwoty nie wchodzą do <see cref="TotalAmount"/> ani do kaucji.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public List<SaleOrder> SaleOrders { get; set; } = new();
    }
}
