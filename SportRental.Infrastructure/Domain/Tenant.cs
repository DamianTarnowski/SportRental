using System.ComponentModel.DataAnnotations;

namespace SportRental.Infrastructure.Domain
{
    public class Tenant
    {
        public Guid Id { get; set; }

        [Required]
        [MaxLength(200)]
        public string Name { get; set; } = string.Empty;

        public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

        [MaxLength(512)]
        public string? LogoUrl { get; set; }

        [MaxLength(16)]
        public string? PrimaryColorHex { get; set; }

        [MaxLength(16)]
        public string? SecondaryColorHex { get; set; }

        /// <summary>
        /// Tryb demo — tenant utworzony przez kliknięcie "Wypróbuj demo".
        /// Cleanup background service usuwa demo tenants po DemoExpiresAtUtc.
        /// </summary>
        public bool IsDemo { get; set; }

        /// <summary>Czas wygaśnięcia trybu demo (null dla zwykłych tenantów).</summary>
        public DateTime? DemoExpiresAtUtc { get; set; }

        /// <summary>
        /// Konfigurowalny per-tenant tryb akcji zapisujących asystenta AI:
        /// Suggest (domyślnie — wymaga potwierdzenia) lub AutoExecute (natychmiastowy zapis + audyt).
        /// </summary>
        public AiWriteMode AiWriteMode { get; set; } = AiWriteMode.Suggest;

        /// <summary>
        /// Opcjonalny dzienny limit wydatków AI wypożyczalni w USD (północ w strefie Europe/Warsaw).
        /// Gdy null — obowiązuje domyślny limit platformy z konfiguracji Ziarno.
        /// </summary>
        public decimal? AiDailyBudgetUsd { get; set; }

        /// <summary>
        /// Opcjonalny miesięczny limit wydatków AI wypożyczalni w USD (kalendarz Europe/Warsaw).
        /// Gdy null — obowiązuje domyślny limit platformy z konfiguracji Ziarno.
        /// </summary>
        public decimal? AiMonthlyBudgetUsd { get; set; }

        /// <summary>
        /// Opcjonalny identyfikator połączonego konta Stripe Connect Express (np. acct_1P...) dla wypłat bezpośrednich.
        /// </summary>
        [MaxLength(64)]
        public string? StripeConnectedAccountId { get; set; }

        /// <summary>
        /// Opcjonalna prowizja platformy (0–50 %) naliczana przy rozliczeniu przez Stripe Connect Express.
        /// </summary>
        public decimal? PlatformFeePercent { get; set; }

        /// <summary>
        /// Wersja klucza subskrypcji kalendarza iCal (.ics) — inkrementacja natychmiast unieważnia wcześniejsze linki.
        /// </summary>
        public int IcalFeedVersion { get; set; } = 1;

        /// <summary>Stała cena wysyłki kupionych towarów. Null oznacza, że sklep nie wysyła i zostaje odbiór na miejscu.</summary>
        public decimal? SaleShippingPrice { get; set; }

        /// <summary>
        /// Czy sklep chce być pokazywany w wyszukiwarkach i asystentach AI. Null oznacza, że właściciel jeszcze nie zdecydował:
        /// jego sprzęt jest w katalogu, ale strony sklepu nie zgłaszamy i nie opisujemy jako prawdziwej firmy.
        /// </summary>
        public bool? SearchVisible { get; set; }

        /// <summary>Kiedy właściciel schował „Pierwsze kroki” na pulpicie. Null oznacza, że lista nadal się pokazuje.</summary>
        public DateTime? SetupHiddenAtUtc { get; set; }
    }
}
