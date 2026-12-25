using System.Linq.Expressions;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Guards;

/// <summary>
/// One fee calculation for EF queries and individual rentals. Older rows may
/// have a payment marker without an amount. A positive explicit amount wins,
/// including a partial payment and the balance after a deposit refund.
/// </summary>
internal readonly record struct RentalCredit
{
    internal required Rental Booking { get; init; }
    internal decimal Amount { get; init; }
    internal decimal UncoveredDamage { get; init; }

    internal static readonly Expression<Func<Rental, RentalCredit>> Projection = rental => new RentalCredit
    {
        Booking = rental,
        Amount = rental.TotalAmount <= 0m
            || (rental.PaymentStatus ?? "").Trim() == "Refunded"
            || (rental.PaymentStatus ?? "").Trim() == "refunded"
            || (((rental.PaymentStatus ?? "").Trim() == "DepositRefunded"
                || (rental.PaymentStatus ?? "").Trim() == "depositrefunded")
                && !rental.ReturnDepositRefund.HasValue && !rental.PaidAtUtc.HasValue)
            ? 0m
            : rental.PaidAmount > 0m
                ? Math.Min(rental.TotalAmount, rental.PaidAmount)
                : (rental.PaymentStatus ?? "").Trim() == "paid"
                    || (rental.PaymentStatus ?? "").Trim() == "Paid"
                    || (rental.PaymentStatus ?? "").Trim() == "succeeded"
                    || (rental.PaymentStatus ?? "").Trim() == "Succeeded"
                    ? rental.TotalAmount : 0m,
        // New returns persist the amount applied at handover. Older bookings
        // need evidence of a collected deposit before inferring a deduction.
        UncoveredDamage = Math.Max(0m, (rental.DamageCharge ?? 0m)
            - (rental.DepositAppliedToDamage ??
                (rental.ReturnDepositRefund.HasValue &&
                    (rental.DepositPaidAtUtc.HasValue || rental.ReturnDepositRefund > 0m
                        || (rental.PaymentStatus ?? "").Trim().ToLower() == "depositpaid"
                        || (rental.PaymentStatus ?? "").Trim().ToLower() == "depositretained")
                    ? Math.Max(0m, rental.DepositAmount - Math.Max(0m, rental.ReturnDepositRefund ?? 0m))
                    : 0m))
            - (rental.DamagePaidAmount ?? 0m))
    };

    private static readonly Func<Rental, RentalCredit> Calculate = Projection.Compile();

    internal static decimal Credited(Rental rental) => Calculate(rental).Amount;
    internal static decimal DamageDue(Rental rental) => Calculate(rental).UncoveredDamage;
    internal static decimal DamageCoveredByDeposit(Rental rental) =>
        Math.Max(0m, (rental.DamageCharge ?? 0m) - DamageDue(rental) - (rental.DamagePaidAmount ?? 0m));
    internal static decimal Outstanding(Rental rental)
    {
        var credit = Calculate(rental);
        return Math.Max(0m, rental.TotalAmount - credit.Amount) + credit.UncoveredDamage;
    }

    internal static IQueryable<Rental> Unpaid(IQueryable<Rental> rentals) =>
        rentals.Select(Projection)
            .Where(s => s.Booking.Status == RentalStatus.Cancelled || s.Amount < s.Booking.TotalAmount)
            .Select(s => s.Booking);
}
