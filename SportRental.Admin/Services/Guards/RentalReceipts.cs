using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Guards;

internal readonly record struct VoucherCredit(decimal Amount, DateTime AtUtc);
internal readonly record struct RentalReceipts(decimal Amount, int Count)
{
    internal static RentalReceipts InWindow(
        Rental booking, DateTime fromUtc, DateTime toUtc, IEnumerable<VoucherCredit>? vouchers = null)
    {
        if (booking.Status is RentalStatus.Cancelled or RentalStatus.Draft)
            return default;

        var remaining = RentalGuards.GetPaidAmount(booking);
        if (remaining <= 0m)
            return default;

        // Historical counter bookings use DepositPaidAtUtc for an advance
        // included in PaidAmount. Checkout stores a separate, refundable security
        // deposit, and a redeemed voucher is the first actual credit toward rent.
        if (booking.MarketplaceOrderId is null)
        {
            return new RentalReceipts(
                RentalGuards.GetCollectedInUtcWindow(booking.Status, remaining, booking.DepositAmount,
                    booking.DepositPaidAtUtc, booking.PaidAtUtc, fromUtc, toUtc),
                RentalGuards.GetReceiptCountInUtcWindow(booking.Status, remaining, booking.DepositAmount,
                    booking.DepositPaidAtUtc, booking.PaidAtUtc, fromUtc, toUtc));
        }

        decimal amount = 0m;
        int count = 0;
        if (vouchers is not null)
        {
            foreach (var credit in vouchers)
            {
                if (remaining <= 0m) break;
                if (credit.Amount <= 0m) continue;
                var applied = Math.Min(remaining, credit.Amount);
                remaining -= applied;
                if (credit.AtUtc < fromUtc || credit.AtUtc >= toUtc) continue;
                amount += applied;
                count++;
            }
        }

        if (remaining > 0m && booking.PaidAtUtc >= fromUtc && booking.PaidAtUtc < toUtc)
        {
            amount += remaining;
            count++;
        }
        return new RentalReceipts(amount, count);
    }
}
