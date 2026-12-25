using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Rentals;

/// <summary>The amount and booking version shown to the employee before accepting a payment.</summary>
public sealed record FeeToCollect(
    Guid TenantId, Guid RentalId, Guid CustomerId, RentalStatus Status, string PaymentStatus,
    decimal TotalAmount, decimal RecordedAmount, decimal Due, DateTime? PaidAtUtc)
{
    internal static FeeToCollect Capture(Rental rental) => new(
        rental.TenantId, rental.Id, rental.CustomerId, rental.Status, rental.PaymentStatus,
        rental.TotalAmount, rental.PaidAmount,
        Math.Max(0m, rental.TotalAmount - RentalGuards.GetPaidAmount(rental)), rental.PaidAtUtc);
}

internal sealed record PaymentRecorded(DateTime AtUtc);
internal sealed record PaymentNotRecorded(string Reason);
internal union CounterPaymentResult(PaymentRecorded, PaymentNotRecorded);

internal static class CounterPayment
{
    internal static async Task<CounterPaymentResult> RecordAsync(
        ApplicationDbContext db, FeeToCollect fee, string method, DateTime nowUtc, CancellationToken ct = default)
    {
        if (db.TenantId != fee.TenantId || fee.TenantId == Guid.Empty || fee.Due <= 0m
            || fee.Status is RentalStatus.Cancelled or RentalStatus.Draft)
            return new PaymentNotRecorded("Ten wynajem nie wymaga dopłaty.");

        // One statement compares and records the payment. A simultaneous click,
        // price change or return must not silently replace the terms shown in the dialog.
        var changed = await db.Rentals
            .Where(r => r.Id == fee.RentalId && r.TenantId == fee.TenantId && r.CustomerId == fee.CustomerId
                && r.Status == fee.Status && r.PaymentStatus == fee.PaymentStatus && r.PendingRefund == null
                && r.TotalAmount == fee.TotalAmount && r.PaidAmount == fee.RecordedAmount && r.PaidAtUtc == fee.PaidAtUtc)
            .ExecuteUpdateAsync(set => set
                .SetProperty(r => r.PaymentStatus, "Paid")
                .SetProperty(r => r.PaidAmount, r => r.TotalAmount)
                .SetProperty(r => r.PaymentMethod, method)
                .SetProperty(r => r.PaidAtUtc, nowUtc)
                .SetProperty(r => r.Status, r => r.Status == RentalStatus.Pending ? RentalStatus.Confirmed : r.Status), ct);

        if (changed == 0)
            return new PaymentNotRecorded("Dane wynajmu zmieniły się. Sprawdź aktualne saldo przed ponownym rozliczeniem.");
        return new PaymentRecorded(nowUtc);
    }
}
