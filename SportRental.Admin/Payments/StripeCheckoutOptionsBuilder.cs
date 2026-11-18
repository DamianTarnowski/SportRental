using System.Globalization;
using System.Text.RegularExpressions;
using Stripe;
using Stripe.Checkout;

namespace SportRental.Admin.Payments;

/// <summary>
/// Dane routingu Stripe Connect Express pojedynczej wypożyczalni.
/// </summary>
public sealed record TenantStripeConnectRouting(
    Guid TenantId,
    bool IsDemo,
    string? ConnectedAccountId,
    decimal? PlatformFeePercent);

/// <summary>
/// Buduje deterministyczne opcje sesji Stripe Checkout oraz PaymentIntent z obsługą polskich metod płatności
/// (<c>card</c>, <c>blik</c>, <c>p24</c> dla <c>PLN</c>) i opcjonalnym routingiem Stripe Connect Express
/// (<c>TransferData.Destination</c> + <c>ApplicationFeeAmount</c>) dla pojedynczej wypożyczalni niebędącej kontem Demo.
/// </summary>
public static partial class StripeCheckoutOptionsBuilder
{
    public const decimal MaxPlatformFeePercent = 50.00m;

    [GeneratedRegex("^acct_[A-Za-z0-9]{8,48}$", RegexOptions.CultureInvariant)]
    private static partial Regex ConnectedAccountRegex();

    public static bool IsValidConnectedAccountId(string? accountId) =>
        !string.IsNullOrWhiteSpace(accountId) && ConnectedAccountRegex().IsMatch(accountId.Trim());

    public static List<string> ResolveCheckoutPaymentMethods(string currency, bool enablePolishPaymentMethods)
    {
        if (enablePolishPaymentMethods &&
            string.Equals(currency?.Trim(), "pln", StringComparison.OrdinalIgnoreCase))
        {
            return ["card", "blik", "p24"];
        }

        return ["card"];
    }

    public static bool ShouldRetryCheckoutWithCardOnly(
        StripeException exception,
        IReadOnlyCollection<string>? paymentMethodTypes)
    {
        if (exception is null || paymentMethodTypes is not { Count: > 1 })
            return false;

        if (exception.HttpStatusCode != System.Net.HttpStatusCode.BadRequest)
            return false;

        return exception.StripeError?.Param?.Contains("payment_method_types", StringComparison.OrdinalIgnoreCase) == true ||
               exception.Message.Contains("payment method", StringComparison.OrdinalIgnoreCase) ||
               exception.Message.Contains("blik", StringComparison.OrdinalIgnoreCase) ||
               exception.Message.Contains("p24", StringComparison.OrdinalIgnoreCase);
    }

    public static long ComputePlatformFeeMinorUnits(long amountMinorUnits, decimal? platformFeePercent)
    {
        if (amountMinorUnits <= 1 || platformFeePercent is null or <= 0m)
        {
            return 0L;
        }

        var clamped = Math.Clamp(platformFeePercent.Value, 0m, MaxPlatformFeePercent);
        var fee = (long)Math.Round(amountMinorUnits * (clamped / 100m), MidpointRounding.AwayFromZero);
        return Math.Clamp(fee, 0L, amountMinorUnits - 1L);
    }

    public static SessionCreateOptions BuildSessionCreateOptions(
        string successUrl,
        string cancelUrl,
        string customerEmail,
        string currency,
        bool enablePolishPaymentMethods,
        List<SessionLineItemOptions> lineItems,
        Dictionary<string, string> metadata,
        long totalMinorUnits,
        IReadOnlyList<TenantStripeConnectRouting> tenantRoutings,
        DateTime expiresAtUtc)
    {
        var normalizedCurrency = string.IsNullOrWhiteSpace(currency) ? "pln" : currency.Trim().ToLowerInvariant();
        var paymentIntentData = new SessionPaymentIntentDataOptions
        {
            Metadata = metadata,
            CaptureMethod = "automatic"
        };

        // Destination charge (Stripe Connect Express) jest aktywny dla koszyka pojedynczej realnej wypożyczalni
        // z poprawnym identyfikatorem konta połączonego acct_... (nigdy dla tenantów Demo ani koszyków wielotenantowych).
        if (tenantRoutings.Count == 1)
        {
            var single = tenantRoutings[0];
            var acct = single.ConnectedAccountId?.Trim();
            if (!single.IsDemo && IsValidConnectedAccountId(acct))
            {
                paymentIntentData.TransferData = new SessionPaymentIntentDataTransferDataOptions
                {
                    Destination = acct
                };
                metadata["connected_account_id"] = acct!;

                var feeMinor = ComputePlatformFeeMinorUnits(totalMinorUnits, single.PlatformFeePercent);
                if (feeMinor > 0)
                {
                    paymentIntentData.ApplicationFeeAmount = feeMinor;
                    metadata["platform_fee_grosze"] = feeMinor.ToString(CultureInfo.InvariantCulture);
                }
            }
        }

        return new SessionCreateOptions
        {
            SuccessUrl = successUrl + (successUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "session_id={CHECKOUT_SESSION_ID}",
            CancelUrl = cancelUrl,
            Mode = "payment",
            CustomerEmail = customerEmail,
            ExpiresAt = expiresAtUtc,
            PaymentMethodTypes = ResolveCheckoutPaymentMethods(normalizedCurrency, enablePolishPaymentMethods),
            PaymentIntentData = paymentIntentData,
            LineItems = lineItems,
            Metadata = metadata
        };
    }

    public static void ApplyConnectRoutingToPaymentIntent(
        PaymentIntentCreateOptions createOptions,
        long amountMinorUnits,
        TenantStripeConnectRouting? routing)
    {
        if (routing is null || routing.IsDemo)
        {
            return;
        }

        var acct = routing.ConnectedAccountId?.Trim();
        if (!IsValidConnectedAccountId(acct))
        {
            return;
        }

        createOptions.TransferData = new PaymentIntentTransferDataOptions
        {
            Destination = acct
        };
        createOptions.Metadata["connected_account_id"] = acct!;

        var feeMinor = ComputePlatformFeeMinorUnits(amountMinorUnits, routing.PlatformFeePercent);
        if (feeMinor > 0)
        {
            createOptions.ApplicationFeeAmount = feeMinor;
            createOptions.Metadata["platform_fee_grosze"] = feeMinor.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Buduje opcje zwrotu (<see cref="RefundCreateOptions"/>) dla opłaconego <see cref="PaymentIntent"/>.
    /// Gdy płatność była rozliczona w modelu Destination Charge Stripe Connect (<c>TransferData.Destination</c>),
    /// automatycznie ustawia <c>ReverseTransfer = true</c>, aby zwrot obciążył proporcjonalnie konto połączonej
    /// wypożyczalni zamiast salda platformy.
    /// </summary>
    public static RefundCreateOptions BuildRefundCreateOptions(
        PaymentIntent paymentIntent,
        decimal? amount = null,
        string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(paymentIntent);

        var options = new RefundCreateOptions
        {
            PaymentIntent = paymentIntent.Id,
            Reason = reason switch
            {
                "duplicate" => "duplicate",
                "fraudulent" => "fraudulent",
                _ => "requested_by_customer"
            }
        };

        if (amount.HasValue)
        {
            options.Amount = (long)Math.Round(amount.Value * 100m, MidpointRounding.AwayFromZero);
        }

        if (!string.IsNullOrWhiteSpace(paymentIntent.TransferData?.DestinationId) ||
            !string.IsNullOrWhiteSpace(paymentIntent.TransferData?.Destination?.Id))
        {
            options.ReverseTransfer = true;
        }

        return options;
    }
}
