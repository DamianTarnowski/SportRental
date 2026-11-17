namespace SportRental.Admin.Payments;

public sealed class StripeOptions
{
    public string SecretKey { get; set; } = string.Empty;
    public string PublishableKey { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = string.Empty;
    public string Currency { get; set; } = "pln";
    public string? SuccessUrl { get; set; }
    public string? CancelUrl { get; set; }

    /// <summary>
    /// Włącza polskie metody płatności natychmiastowych (<c>blik</c> oraz <c>p24</c> — Przelewy24)
    /// obok kart (<c>card</c>) w sesjach Stripe Checkout rozliczanych w walucie <c>PLN</c>.
    /// </summary>
    public bool EnablePolishPaymentMethods { get; set; } = true;
}
