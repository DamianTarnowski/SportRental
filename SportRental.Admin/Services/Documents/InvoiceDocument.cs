using System.Globalization;
using Druk;
using SportRental.Admin.Services.Invoices;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Domain;
using static Druk.Units;

namespace SportRental.Admin.Services.Documents;

/// <summary>Faktura VAT jako dokument Druku. Te same dane i ta sama chwila w stopce dają ten sam plik.</summary>
internal static class InvoiceDocument
{
    private static readonly Colour Ink = Colour.Hex("#0F172A");
    private static readonly Colour Navy = Colour.Hex("#1B2350");
    private static readonly Colour Coral = Colour.Hex("#C83645");
    private static readonly Colour Muted = Colour.Hex("#475569");
    private static readonly Colour Surface = Colour.Hex("#F8FAFC");
    private static readonly Colour Slate = Colour.Hex("#CBD5E1");
    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");

    /// <param name="invoice">Faktura z wczytanym klientem i wypożyczalnią.</param>
    /// <param name="company">Dane firmy, gdy faktura nie ma zamrożonych danych sprzedawcy.</param>
    /// <param name="itemDescription">Nazwa usługi.</param>
    /// <param name="generatedAt">Chwila w stopce, w czasie polskim.</param>
    public static Document Compose(Invoice invoice, CompanyInfo? company, string itemDescription, DateTime generatedAt)
    {
        var seller = Seller.Of(invoice, company);
        return new()
        {
            Font = PdfFonts.Outfit,
            Fallback = PdfFonts.Fallback,
            Title = $"Faktura VAT {invoice.Number}",
            Author = seller.Name,
            Creator = "RentSpot",
            Language = "pl-PL",
            Created = new(DateTime.SpecifyKind(invoice.IssuedAtUtc, DateTimeKind.Utc)),
            Style = new() { Size = 10, Colour = Ink, LineHeight = 1 },
            Gap = 0,
            Page = new()
            {
                Margins = Cm(2),
                Gap = 16,
                Header = Header(invoice, seller),
                Footer = new Column(
                    new Rule(new(0.5, Slate)),
                    new Paragraph(
                        $"{Or(invoice.SellerName, company?.Name, invoice.Tenant?.Name, "RentSpot")} · dokument wygenerowany w systemie RentSpot",
                        $"  ·  {generatedAt:dd.MM.yyyy HH:mm} (Europe/Warsaw)")
                    {
                        SpaceBefore = 5,
                        Align = Align.Centre,
                        Style = new() { Size = 7.5, Colour = Muted },
                    }),
            },
            Body = [.. Buyer(invoice), invoice.SaleSnapshot is { } sale ? Goods(invoice, sale) : Lines(invoice, itemDescription)],
        };
    }

    private static Column Header(Invoice invoice, Seller seller) => new(
        new Row(
            new Paragraph("FAKTURA VAT") { Style = new() { Size = 20, Bold = true, Colour = Navy } },
            new RowItem(
                new Column(
                    new Paragraph("RentSpot", new Text(".", new() { Colour = Coral })) { Align = Align.Right, Style = new() { Size = 14, Bold = true, Colour = Navy } },
                    new Paragraph("Platforma najmu sprzętu sportowego") { Align = Align.Right, Style = new() { Size = 8, Colour = Muted } }),
                Width.Auto))
        {
            Gap = 12,
            SpaceAfter = 6,
        },
        new Rule(new(1.2, Coral)),
        new Row(new Column([.. Facts(invoice)]), new Column([.. seller.Lines()])) { Gap = 18, SpaceBefore = 10, SpaceAfter = 10 },
        new Rule(new(0.75, Slate)));

    private static IEnumerable<Block> Facts(Invoice invoice)
    {
        var muted = PdfFonts.SemiBold with { Colour = Muted };
        yield return new Paragraph("Numer faktury:") { Style = muted };
        yield return new Paragraph(invoice.Number) { SpaceAfter = 4, Style = new() { Size = 14, Bold = true, Colour = Navy } };
        yield return Fact("Data wystawienia: ", $"{PolishTimeZone.FromUtc(invoice.IssuedAtUtc):dd.MM.yyyy}");
        yield return Fact("Termin płatności: ", $"{PolishTimeZone.FromUtc(invoice.DueAtUtc):dd.MM.yyyy}");
        yield return Fact("Status płatności: ", Status(invoice.Status));
        if (!string.IsNullOrWhiteSpace(invoice.KsefNumber))
        {
            yield return new Paragraph(new Text("Numer KSeF: ", PdfFonts.SemiBold), new Text(invoice.KsefNumber, TextStyle.Strong))
            {
                SpaceBefore = 3,
                Style = new() { Colour = Navy },
            };
        }
    }

    private static Paragraph Fact(string label, string value) => new(new Text(label, PdfFonts.SemiBold), value);

    private static IEnumerable<Block> Buyer(Invoice invoice)
    {
        var frozen = invoice.BuyerFullName is not null;
        var fullName = frozen ? invoice.BuyerFullName : invoice.Customer?.FullName;
        var companyName = frozen ? invoice.BuyerCompanyName : invoice.Customer?.CompanyName;
        var nip = frozen ? invoice.BuyerNip : invoice.Customer?.Nip;
        var address = frozen ? invoice.BuyerAddress : invoice.Customer?.Address;
        var email = frozen ? invoice.BuyerEmail : invoice.Customer?.Email;
        var phone = frozen ? invoice.BuyerPhoneNumber : invoice.Customer?.PhoneNumber;

        yield return new Paragraph("Nabywca:") { SpaceAfter = 6, Style = new() { Size = 11, Bold = true, Colour = Navy } };
        if (!string.IsNullOrWhiteSpace(companyName))
        {
            yield return new Paragraph(companyName) { Style = TextStyle.Strong };
            if (!string.IsNullOrWhiteSpace(fullName) && !string.Equals(companyName.Trim(), fullName.Trim(), StringComparison.OrdinalIgnoreCase))
                yield return new Paragraph($"Osoba kontaktowa: {fullName}") { Style = new() { Colour = Muted } };
        }
        else
        {
            yield return new Paragraph(fullName ?? "—") { Style = TextStyle.Strong };
        }

        if (!string.IsNullOrWhiteSpace(nip))
            yield return new Paragraph($"NIP: {nip}") { Style = PdfFonts.SemiBold };
        if (!string.IsNullOrWhiteSpace(address))
            yield return address;
        if (!string.IsNullOrWhiteSpace(email))
            yield return $"E-mail: {email}";
        if (!string.IsNullOrWhiteSpace(phone))
            yield return $"Tel.: {phone}";
    }

    /// <summary>Każdy towar i wysyłka w osobnym wierszu, z ilością i ceną sztuki.</summary>
    private static Table Goods(Invoice invoice, InvoiceSaleSnapshot sale)
    {
        var amounts = InvoiceLineAmounts.Split(invoice, [.. sale.Lines.Select(line => line.Subtotal)]);
        return new(
            Width.Share(),
            new(Width.Auto.AtLeast(45), Align.Right),
            new(Width.Auto.AtLeast(70), Align.Right),
            new(Width.Auto.AtLeast(65), Align.Right),
            new(Width.Auto.AtLeast(45), Align.Right),
            new(Width.Auto.AtLeast(60), Align.Right),
            new(Width.Auto.AtLeast(70), Align.Right))
        {
            SpaceBefore = 20,
            Padding = 6,
            HeaderBackground = Surface,
            HeaderStyle = PdfFonts.SemiBold with { Colour = Navy },
            HeaderLine = new(1, Slate),
            Header = [new("Nazwa towaru / usługi", "Ilość", "Cena brutto", "Netto", "Stawka", "VAT", "Brutto")],
            RowLine = new Line(0.5, Colour.Hex("#E2E8F0")),
            Rows =
            [
                .. sale.Lines.Select((line, i) => new TableRow(
                    line.Name, $"{line.Quantity} {(line.Service ? "usł." : "szt.")}", Money(line.Subtotal / Math.Max(1, line.Quantity)),
                    Money(amounts[i].Net), invoice.VatRate, Money(amounts[i].Vat), Money(amounts[i].Gross))),
                new(
                    new Cell($"Razem, zamówienie {sale.OrderNumber}") { Style = new() { Colour = Navy } }, "", "",
                    Money(invoice.NetAmount), invoice.VatRate, Money(invoice.VatAmount),
                    new Cell(Money(invoice.GrossAmount)) { Style = new() { Colour = Coral } })
                {
                    Background = Surface,
                    Style = TextStyle.Strong,
                    KeepWithPrevious = true,
                },
            ],
        };
    }

    private static Table Lines(Invoice invoice, string itemDescription)
    {
        var line = new Line(0.5, Colour.Hex("#E2E8F0"));
        return new(
            Width.Share(),
            new(Width.Auto.AtLeast(80), Align.Right),
            new(Width.Auto.AtLeast(55), Align.Right),
            new(Width.Auto.AtLeast(75), Align.Right),
            new(Width.Auto.AtLeast(85), Align.Right))
        {
            SpaceBefore = 20,
            Padding = 6,
            HeaderBackground = Surface,
            HeaderStyle = PdfFonts.SemiBold with { Colour = Navy },
            HeaderLine = new(1, Slate),
            Header = [new("Nazwa usługi / towaru", "Netto", "Stawka", "Kwota VAT", "Brutto")],
            RowLine = line,
            Rows =
            [
                new(itemDescription, Money(invoice.NetAmount), invoice.VatRate, Money(invoice.VatAmount), Money(invoice.GrossAmount)),
                new(
                    new Cell("Razem do zapłaty") { Style = new() { Colour = Navy } },
                    Money(invoice.NetAmount),
                    invoice.VatRate,
                    Money(invoice.VatAmount),
                    new Cell(Money(invoice.GrossAmount)) { Style = new() { Colour = Coral } })
                {
                    Background = Surface,
                    Style = TextStyle.Strong,
                    KeepWithPrevious = true,
                },
            ],
        };
    }

    private static string Money(decimal amount) => amount.ToString("N2", Pl) + " zł";

    private static string Or(params ReadOnlySpan<string?> names)
    {
        foreach (var name in names)
            if (!string.IsNullOrWhiteSpace(name))
                return name;
        return "";
    }

    private static string Status(InvoiceStatus status) => status switch
    {
        InvoiceStatus.Draft => "Szkic",
        InvoiceStatus.Paid => "Opłacona",
        InvoiceStatus.Cancelled => "Anulowana",
        _ => "Wystawiona",
    };

    private sealed record Seller(string Name, string? Address, string? PostalCode, string? City, string? Nip, string? Email, string? Phone)
    {
        /// <summary>Dane zamrożone przy wystawieniu, a na starszych fakturach bez nich bieżące dane firmy.</summary>
        public static Seller Of(Invoice invoice, CompanyInfo? company) =>
            !string.IsNullOrWhiteSpace(invoice.SellerName) || !string.IsNullOrWhiteSpace(invoice.SellerNip)
                ? new(Or(invoice.SellerName, invoice.Tenant?.Name, "Partner RentSpot"), invoice.SellerAddress, invoice.SellerPostalCode, invoice.SellerCity,
                    invoice.SellerNip, invoice.SellerEmail, invoice.SellerPhoneNumber)
                : new(Or(company?.Name, invoice.Tenant?.Name, "Partner RentSpot"), company?.Address, company?.PostalCode, company?.City,
                    company?.NIP, company?.Email, company?.PhoneNumber);

        public IEnumerable<Block> Lines()
        {
            yield return new Paragraph("Sprzedawca:") { Style = PdfFonts.SemiBold with { Colour = Muted } };
            yield return new Paragraph(Name) { Style = TextStyle.Strong };
            if (!string.IsNullOrWhiteSpace(Address))
                yield return Address;
            if ($"{PostalCode} {City}".Trim() is { Length: > 0 } place)
                yield return place;
            if (!string.IsNullOrWhiteSpace(Nip))
                yield return $"NIP: {Nip}";
            if (!string.IsNullOrWhiteSpace(Email))
                yield return Email;
            if (!string.IsNullOrWhiteSpace(Phone))
                yield return $"Tel.: {Phone}";
        }
    }
}
