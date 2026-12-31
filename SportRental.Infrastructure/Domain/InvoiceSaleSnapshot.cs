using System.Collections.Immutable;

namespace SportRental.Infrastructure.Domain;

/// <summary>Towary z faktury w brzmieniu z chwili jej wystawienia.</summary>
public sealed record InvoiceSaleSnapshot(
    string OrderNumber,
    DateTime SoldAtUtc,
    DateTime? PaidAtUtc,
    string? PaymentMethod,
    ImmutableArray<InvoiceSaleLine> Lines)
{
    public const string ShippingName = "Wysyłka";

    public static InvoiceSaleSnapshot Capture(SaleOrder order)
    {
        var lines = order.Lines.OrderBy(line => line.Id)
            .Select(line => new InvoiceSaleLine(line.Name, line.Quantity, line.Subtotal, Service: false));
        if (order.ShippingAmount > 0m)
            lines = lines.Append(new(ShippingName, 1, order.ShippingAmount, Service: true));
        return new(order.Number, order.CreatedAtUtc, order.PaidAtUtc, order.PaymentMethod, [.. lines]);
    }
}

public sealed record InvoiceSaleLine(string Name, int Quantity, decimal Subtotal, bool Service);
