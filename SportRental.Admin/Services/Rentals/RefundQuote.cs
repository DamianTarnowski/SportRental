using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Rentals;

/// <summary>What the operator actually saw. A separate deposit is never a fallback for a stale fee refund.</summary>
public sealed record RefundQuote(
    FeeToCollect Fee, decimal VoucherAmount, decimal Deposit, DateTime? DepositPaidAtUtc,
    string? Method, bool FeeOnline, bool DepositOnline)
{
    internal const string Changed = "Rozliczenie zmieniło się. Sprawdź aktualne kwoty przed zwrotem.";
    internal const string NothingToReturn = "Brak wpłaty do zwrotu. Kwota pokryta voucherem pozostaje na wynajmie.";
    public decimal PaidWithMoney => Math.Max(0m, Fee.TotalAmount - Fee.Due - VoucherAmount);
    public bool CanRefund => Fee.Status is not (RentalStatus.Cancelled or RentalStatus.Draft) &&
        !string.Equals(Fee.PaymentStatus, "Refunded", StringComparison.OrdinalIgnoreCase) &&
        (PaidWithMoney > 0m || Deposit > 0m);

    internal RefundTarget Target => PaidWithMoney > 0m
        ? new RefundTarget.RentalFee(PaidWithMoney, FeeOnline)
        : DepositTarget;

    internal RefundTarget.SecurityDeposit DepositTarget => new(Deposit, DepositOnline);

    internal static string ProviderKey(Guid rentalId, RefundTarget target) => target switch
    {
        RefundTarget.RentalFee => FormattableString.Invariant($"admin-refund-payment:{rentalId:N}:{target.Amount:0.00}"),
        RefundTarget.SecurityDeposit => FormattableString.Invariant($"admin-refund-deposit:{rentalId:N}:{target.Amount:0.00}")
    };

    internal static RefundQuote Capture(Rental rental, decimal redeemed)
    {
        var credit = RentalGuards.GetPaidAmount(rental);
        var voucher = Math.Clamp(redeemed, 0m, credit);
        // Older voucher-only records may have no redemption history.
        if (voucher == 0m && (rental.PaymentStatus?.Trim().ToLowerInvariant() == "voucherpaid" ||
            rental.PaymentMethod?.Trim().ToLowerInvariant() is "voucher" or "voucherpaid" or "voucher+online"))
            voucher = credit;
        var provider = !string.IsNullOrWhiteSpace(rental.PaymentIntentId);
        var providerFee = provider && rental.MarketplaceOrderId is null &&
            (string.IsNullOrWhiteSpace(rental.PaymentMethod) ||
             rental.PaymentMethod.Trim().ToLowerInvariant() is "stripe" or "online" or "voucher+online");
        return new RefundQuote(FeeToCollect.Capture(rental), voucher,
            RentalGuards.IsDepositCollected(rental) ? rental.DepositAmount : 0m,
            rental.DepositPaidAtUtc, rental.PaymentMethod, providerFee, provider);
    }

    internal static async Task<RefundQuote> ReadAsync(ApplicationDbContext db, Rental rental, CancellationToken ct)
    {
        var redeemed = await db.VoucherRedemptions.AsNoTracking()
            .Where(redemption => redemption.TenantId == rental.TenantId && redemption.RentalId == rental.Id)
            .SumAsync(redemption => redemption.Amount, ct);
        return Capture(rental, redeemed);
    }
}

public closed record class RefundTarget(decimal Amount, bool Online)
{
    public sealed record RentalFee(decimal Amount, bool Online) : RefundTarget(Amount, Online);
    public sealed record SecurityDeposit(decimal Amount, bool Online) : RefundTarget(Amount, Online);
}
