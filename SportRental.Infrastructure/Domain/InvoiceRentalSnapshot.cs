using System.Collections.Immutable;

namespace SportRental.Infrastructure.Domain;

/// <summary>Service dates and the equipment as described when the invoice was issued.</summary>
public sealed record InvoiceRentalSnapshot(
    DateTime StartDateUtc,
    DateTime EndDateUtc,
    DateTime? PaidAtUtc,
    string? PaymentMethod,
    ImmutableArray<InvoiceEquipmentLine> Items)
{
    public static InvoiceRentalSnapshot Capture(Rental rental) => new(
        rental.StartDateUtc, rental.EndDateUtc, rental.PaidAtUtc, rental.PaymentMethod,
        [.. rental.Items.OrderBy(item => item.Id).Select(item => new InvoiceEquipmentLine(
            item.Product?.Name, item.Quantity, item.Subtotal))]);

    // Historical documents predate the snapshot. Do not invent missing data
    // or backfill current names as if they were the names on the issue date.
    public static InvoiceRentalSnapshot? Read(Invoice invoice) =>
        invoice.RentalSnapshot ?? (invoice.Rental is { } rental ? Capture(rental) : null);
}

public sealed record InvoiceEquipmentLine(string? Name, int Quantity, decimal Subtotal);
