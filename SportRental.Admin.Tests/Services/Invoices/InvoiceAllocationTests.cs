using System.Globalization;
using System.Xml.Linq;
using AwesomeAssertions;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Invoices;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Services.Invoices;

public sealed class InvoiceAllocationTests
{
    private static readonly XNamespace Ns = KsefInvoiceExportService.KsefFa3Namespace;

    [Fact]
    public void HeavyDiscountCannotTurnTheSmallLastItemIntoANegativeCharge()
    {
        Verify([300m, 300m, 300m, 1m], 1.01m, 0.23m);
        Verify([1m, 1m, 1m, 1m], 0.02m, 0.23m);
        Verify([15m, 15m, 0m], 0.01m, 0.08m);
        Verify([0m, 0m], 10.01m, 0.23m);
        Verify([10m, 3m, 7m], 0m, 0.23m);
        Verify([123.55m, 12m, 2.45m], 138m, 0m);
        Verify([9_999_999_999_999_999.99m, 9_999_999_999_999_999.99m], 9_999_999_999_999_999.99m, 0.23m);
    }

    [Fact]
    public void LineTotalsReconcileToThePennyAcrossRatesQuantitiesAndUnevenWeights()
    {
        foreach (var size in new[] { 3, 5, 10, 50 })
        {
            var weights = Enumerable.Range(1, size).Select(i => (i * 13 % 19) + i * .01m).ToArray();
            foreach (var rate in new[] { 0m, 0.08m, 0.23m })
            {
                for (var cents = 1; cents <= 200; cents += 3)
                    Verify(weights, cents / 100m, rate);
                Verify(weights, weights.Sum(), rate);
            }
        }
    }

    [Fact]
    public void HistoricalInvoiceFallsBackToItsRentalAndMissingNavigationHasAnExplicitDescription()
    {
        var invoice = new Invoice { RentalId = Guid.NewGuid(), GrossAmount = 123m, NetAmount = 100m, VatAmount = 23m };
        InvoiceService.BuildLineItemDescription(invoice).Should().Contain(invoice.RentalId!.Value.ToString("N")[..8].ToUpperInvariant());
        var generic = KsefInvoiceExportService.BuildLineElements(Ns, invoice, null, "23");
        generic.Should().ContainSingle().Which.Element(Ns + "P_7")!.Value.Should().Contain("sprzętu sportowego");
        invoice.Rental = new Rental
        {
            StartDateUtc = DateTime.UnixEpoch, EndDateUtc = DateTime.UnixEpoch.AddDays(1),
            Items = [new RentalItem { Product = new Product { Name = "Narty z archiwum" }, Subtotal = 123m, Quantity = 1 }]
        };
        InvoiceService.BuildLineItemDescription(invoice).Should().Contain("Narty z archiwum");
        invoice.RentalSnapshot.Should().BeNull();
    }

    private static void Verify(decimal[] weights, decimal gross, decimal rate)
    {
        var net = Math.Round(gross / (1m + rate), 2, MidpointRounding.AwayFromZero);
        var invoice = new Invoice { GrossAmount = gross, NetAmount = net, VatAmount = gross - net };
        var snapshot = new InvoiceRentalSnapshot(DateTime.UnixEpoch, DateTime.UnixEpoch.AddDays(1), null, null,
            [.. weights.Select((value, i) => new InvoiceEquipmentLine($"Sprzęt {i}", 1 + i % 4, value))]);
        var rows = KsefInvoiceExportService.BuildLineElements(Ns, invoice, snapshot, rate switch
        {
            0m => "zw", 0.08m => "8", _ => "23"
        });
        Assert.Equal(weights.Sum() == 0 ? 1 : weights.Length, rows.Count);
        decimal sumNet = 0m, sumVat = 0m, sumGross = 0m;
        foreach (var row in rows)
        {
            var lineNet = (decimal)row.Element(Ns + "P_11")!;
            var lineVat = (decimal)row.Element(Ns + "P_11Vat")!;
            var lineGross = (decimal)row.Element(Ns + "P_9B")! * (decimal)row.Element(Ns + "P_8B")!;
            Assert.True(lineNet >= 0m && lineVat >= 0m && lineGross >= 0m,
                $"Negative amount for a {gross.ToString(CultureInfo.InvariantCulture)} PLN invoice.");
            Assert.Equal(lineGross, lineNet + lineVat);
            sumNet += lineNet;
            sumVat += lineVat;
            sumGross += lineGross;
        }
        Assert.Equal(invoice.NetAmount, sumNet);
        Assert.Equal(invoice.VatAmount, sumVat);
        Assert.Equal(invoice.GrossAmount, sumGross);
    }
}
