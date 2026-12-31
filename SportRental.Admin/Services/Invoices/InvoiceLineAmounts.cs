using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Invoices;

/// <summary>Kwoty jednej pozycji faktury. Pozycje PDF i KSeF sumują się dokładnie do kwot faktury.</summary>
internal readonly record struct InvoiceLineAmounts(decimal Gross, decimal Net, decimal Vat)
{
    /// <summary>Pusta tablica, gdy pozycje nie mają żadnej wartości.</summary>
    public static InvoiceLineAmounts[] Split(Invoice invoice, ReadOnlySpan<decimal> subtotals)
    {
        var sum = 0m;
        foreach (var subtotal in subtotals)
            sum += Math.Max(0m, subtotal);
        if (sum <= 0m)
            return [];

        var lines = new InvoiceLineAmounts[subtotals.Length];
        decimal weight = 0m, grossBefore = 0m, netBefore = 0m;
        for (var i = 0; i < lines.Length; i++)
        {
            // Round cumulative shares and subtract the preceding boundary.
            // Independent rounding per item can overdraw the entire invoice
            // before a small final item, especially after an order discount.
            weight += Math.Max(0m, subtotals[i]);
            var gross = weight >= sum
                ? invoice.GrossAmount
                : Math.Round(invoice.GrossAmount * (weight / sum), 2, MidpointRounding.AwayFromZero);
            var net = gross == invoice.GrossAmount
                ? invoice.NetAmount
                : Math.Round(invoice.NetAmount * (gross / invoice.GrossAmount), 2, MidpointRounding.AwayFromZero);
            lines[i] = new(gross - grossBefore, net - netBefore, gross - grossBefore - (net - netBefore));
            (grossBefore, netBefore) = (gross, net);
        }
        return lines;
    }
}
