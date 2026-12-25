using SportRental.Shared.Models;

namespace SportRental.Admin.Payments;

internal record PaymentComputationResult(
    decimal TotalAmount,
    decimal DepositAmount,
    int RentalDays,
    Dictionary<Guid, decimal> ProductPrices,
    Dictionary<Guid, Guid> ProductTenants,
    IReadOnlyList<TenantPaymentBreakdown> Tenants,
    decimal SubtotalBeforeDiscounts = 0m,
    decimal DiscountAmount = 0m,
    decimal VoucherAmount = 0m,
    decimal AmountDueAtPickup = 0m)
{
    public CheckoutPrice ToCheckoutPrice() => new()
    {
        Summary = new(SubtotalBeforeDiscounts, DiscountAmount, TotalAmount,
            VoucherAmount, AmountDueAtPickup, DepositAmount),
        Tenants = Tenants.ToDictionary(t => t.TenantId, t => new CheckoutAmounts(
            t.SubtotalBeforeDiscounts, t.DiscountAmount, t.TotalAmount,
            t.VoucherAmount, t.AmountDueAtPickup, t.DepositAmount)),
        Items = Tenants.SelectMany(t => t.Items).ToDictionary(i => i.ProductId, i => i.Subtotal)
    };
}

internal record TenantPaymentBreakdown(
    Guid TenantId,
    DateTime StartDateUtc,
    DateTime EndDateUtc,
    RentalTypeDto RentalType,
    int? HoursRented,
    int RentalDays,
    decimal TotalAmount,
    decimal DepositAmount,
    IReadOnlyList<ComputedRentalItem> Items,
    decimal SubtotalBeforeDiscounts = 0m,
    string? AppliedDiscountCode = null,
    decimal DiscountAmount = 0m,
    string? AppliedVoucherCode = null,
    decimal VoucherAmount = 0m,
    decimal AmountDueAtPickup = 0m);

internal record ComputedRentalItem(
    Guid ProductId,
    int Quantity,
    decimal PricePerDay,
    decimal? PricePerHour,
    decimal Subtotal);
