using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Payments;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Sales;

/// <summary>Zamienia towary z opłaconej sesji w zamówienia, w tej samej transakcji co wynajem.</summary>
internal static class SaleCheckout
{
    internal const string SoldOutReason = "Towar skończył się w trakcie płatności";

    /// <summary>Opis błędu w danych płatności albo null, gdy kwoty się zgadzają.</summary>
    internal static string? Verify(CheckoutRentalPayload payload)
    {
        if (payload.Sales is not { } sales)
            return null;
        if (sales.Count == 0 || sales.Select(s => s.TenantId).Distinct().Count() != sales.Count)
            return "Checkout payload contains duplicate goods sellers.";
        return sales.Any(s => s.Lines.Count == 0 || s.Lines.Any(l => l.Quantity <= 0 || l.UnitPrice <= 0m) ||
                s.Lines.Sum(l => l.Subtotal) != s.ItemsAmount || s.ShippingAmount < 0m ||
                (s.Delivery == SaleDelivery.Shipping) != (s.Address is not null) ||
                s.Delivery == SaleDelivery.Pickup && s.ShippingAmount != 0m)
            ? "Checkout goods totals do not match the paid quote."
            : null;
    }

    /// <summary>
    /// Dodaje jedno zamówienie na sklep. Gdy brakuje choć jednej sztuki, całe zamówienie sklepu jest anulowane i czeka na zwrot,
    /// a wynajem z tej samej płatności zostaje. Ponowne wywołanie oddaje istniejące zamówienia.
    /// </summary>
    internal static async Task<List<Guid>> AddAsync(
        ApplicationDbContext db, bool postgres, CheckoutSession session, CheckoutRentalPayload payload, string paymentIntentId,
        IReadOnlyDictionary<Guid, Guid> rentalsByTenant, DateTime now, CancellationToken ct)
    {
        if (payload.Sales is not { Count: > 0 } sales)
            return [];

        var existing = await db.SaleOrders.IgnoreQueryFilters().Where(o => o.CheckoutSessionId == session.Id)
            .ToDictionaryAsync(o => o.TenantId, o => o.Id, ct);
        var ids = new List<Guid>();
        foreach (var sale in sales.OrderBy(s => s.TenantId))
        {
            if (existing.TryGetValue(sale.TenantId, out var known))
            {
                ids.Add(known);
                continue;
            }

            var stock = await SaleOrders.LockStockAsync(db, postgres, sale.TenantId, [.. sale.Lines.Select(l => l.ProductId)], ct);
            var complete = sale.Lines.All(l => stock.TryGetValue(l.ProductId, out var product) && !product.IsDeleted && product.StockQuantity >= l.Quantity);
            var order = new SaleOrder
            {
                Id = Guid.NewGuid(),
                TenantId = sale.TenantId,
                Source = SaleOrderSource.Online,
                Status = complete ? SaleOrderStatus.Paid : SaleOrderStatus.Cancelled,
                ClosedReason = complete ? null : SoldOutReason,
                Delivery = sale.Delivery,
                CustomerId = payload.Customer.CustomerId,
                RentalId = rentalsByTenant.TryGetValue(sale.TenantId, out var rentalId) ? rentalId : null,
                CheckoutSessionId = session.Id,
                ShippingStreet = sale.Address?.Street,
                ShippingPostalCode = sale.Address?.PostalCode,
                ShippingCity = sale.Address?.City,
                ItemsAmount = sale.ItemsAmount,
                ShippingAmount = sale.ShippingAmount,
                TotalAmount = sale.TotalAmount,
                PaymentMethod = "Online",
                PaymentIntentId = paymentIntentId,
                PaidAtUtc = now,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            order.Number = SaleOrders.NumberFor(order.Id, now);
            var buyer = payload.Customer;
            SaleOrders.SetBuyer(order, buyer.FullName, buyer.Email, buyer.PhoneNumber, buyer.CompanyName, buyer.Nip, buyer.Address);
            foreach (var line in sale.Lines)
            {
                if (complete)
                {
                    order.Lines.Add(SaleOrders.Take(stock[line.ProductId], line.Quantity, line.UnitPrice, now));
                }
                else if (stock.TryGetValue(line.ProductId, out var product))
                {
                    order.Lines.Add(new()
                    {
                        Id = Guid.NewGuid(), SaleProductId = product.Id, Name = line.Name,
                        Quantity = line.Quantity, UnitPrice = line.UnitPrice, Subtotal = line.Subtotal
                    });
                }
            }

            db.SaleOrders.Add(order);
            ids.Add(order.Id);
        }

        return ids;
    }
}
