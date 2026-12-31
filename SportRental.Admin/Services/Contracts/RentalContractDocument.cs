using System.Globalization;
using System.Text.RegularExpressions;
using Druk;
using SportRental.Admin.Services.Documents;
using SportRental.Admin.Services.Time;
using static Druk.Units;

namespace SportRental.Admin.Services.Contracts;

internal sealed record RentalContractLine(
    string Name,
    int Quantity,
    decimal UnitPrice,
    decimal Total);

internal sealed record RentalContractRegulations(
    string Text,
    string? Version,
    string? Hash,
    string? Source);

internal sealed record RentalContractBranding(
    string PrimaryColor,
    string SecondaryColor,
    string PrimaryTextColor,
    string PrimaryInkColor,
    string SecondaryInkColor,
    Picture? Logo = null);

internal sealed record RentalContractDocumentModel(
    string Reference,
    DateTime IssuedAt,
    DateTime StartsAt,
    DateTime EndsAt,
    string DurationText,
    string PriceUnitLabel,
    string CompanyName,
    IReadOnlyList<string> CompanyDetails,
    string CustomerName,
    IReadOnlyList<string> CustomerDetails,
    IReadOnlyList<RentalContractLine> Items,
    decimal TotalAmount,
    decimal DepositAmount,
    IReadOnlyList<string> Terms,
    string? Notes,
    RentalContractRegulations? Regulations,
    RentalContractBranding Branding,
    IReadOnlyList<RentalContractLine>? Purchases = null);

/// <summary>Umowa wypożyczenia jako dokument Druku. Te same dane dają ten sam plik.</summary>
internal static partial class RentalContractDocument
{
    private static readonly Colour Ink = Colour.Hex("#182230");
    private static readonly Colour Muted = Colour.Hex("#667085");
    private static readonly Colour Surface = Colour.Hex("#F7F9FC");
    private static readonly Colour Discount = Colour.Hex("#047857");
    private static readonly Line Border = new(1, Colour.Hex("#D9E0EA"));
    private static readonly Line ThinBorder = Border with { Width = 0.5 };
    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");

    public static Document Compose(RentalContractDocumentModel model)
    {
        var colours = new Palette(model.Branding);
        return new()
        {
            Font = PdfFonts.Outfit,
            Fallback = PdfFonts.Fallback,
            Title = $"Umowa wypożyczenia {model.Reference}",
            Author = model.CompanyName,
            Creator = "RentSpot",
            Language = "pl-PL",
            Created = new(DateTime.SpecifyKind(model.IssuedAt, DateTimeKind.Unspecified), PolishTimeZone.Instance.GetUtcOffset(model.IssuedAt)),
            Style = new() { Size = 9, Colour = Ink, LineHeight = 1 },
            Gap = 0,
            Page = new()
            {
                Margins = new(Cm(1.45), Cm(1.2)),
                Gap = 10,
                Header = Header(model, colours),
                Footer = Footer(model),
            },
            Body = [.. Body(model, colours)],
        };
    }

    private static Column Header(RentalContractDocumentModel model, Palette colours)
    {
        var company = model.Branding.Logo is { } logo
            ? new Column(
                new Image(logo) { Width = 130, Height = 34, Description = model.CompanyName },
                new Paragraph(model.CompanyName) { SpaceBefore = 3, Style = new() { Size = 9, Bold = true, Colour = colours.PrimaryInk } })
            : new Column(
                new Paragraph(model.CompanyName) { Style = new() { Size = 16, Bold = true, Colour = colours.PrimaryInk } },
                new Paragraph("Wypożyczalnia sprzętu sportowego") { Style = new() { Size = 8, Colour = Muted } });

        return new(
            new Rule(new(5, colours.Secondary)),
            new Row(
                company,
                new RowItem(
                    new Column(
                        new Paragraph("UMOWA WYPOŻYCZENIA") { Align = Align.Right, Style = new() { Size = 17, Bold = true, Colour = colours.PrimaryInk } },
                        new Paragraph($"NR {model.Reference}") { Align = Align.Right, Style = new() { Size = 10, Bold = true, Colour = colours.SecondaryInk } },
                        new Paragraph($"Zawarta {model.IssuedAt:dd.MM.yyyy}") { Align = Align.Right, Style = new() { Size = 8, Colour = Muted } }),
                    235))
            {
                Gap = 18,
                SpaceBefore = 9,
                SpaceAfter = 9,
            },
            new Rule(new(1, colours.Primary)));
    }

    private static Column Footer(RentalContractDocumentModel model) => new(
        new Rule(new(0.6, Border.Colour)),
        new Row(
            new Paragraph(new Text(model.CompanyName, TextStyle.Strong)),
            new Paragraph("Strona ", new PageNumber(), " z ", new PageCount()) { Align = Align.Centre },
            new Paragraph("Dokument wygenerowany w RentSpot") { Align = Align.Right })
        {
            SpaceBefore = 5,
        })
    {
        Style = new() { Size = 7, Colour = Muted },
    };

    private static IEnumerable<Block> Body(RentalContractDocumentModel model, Palette colours)
    {
        yield return Section("STRONY UMOWY", colours);
        yield return Parties(model, colours);

        yield return Section("OKRES WYPOŻYCZENIA", colours, spaceBefore: 10);
        yield return new Row(
            Metric("ODBIÓR SPRZĘTU", model.StartsAt.ToString("dd.MM.yyyy, HH:mm", Pl), colours),
            Metric("PLANOWANY ZWROT", model.EndsAt.ToString("dd.MM.yyyy, HH:mm", Pl), colours),
            new RowItem(Metric("CZAS NAJMU", model.DurationText, colours), 112))
        {
            Gap = 8,
        };

        yield return Section("WYPOŻYCZONY SPRZĘT", colours, spaceBefore: 10);
        yield return Items(model, colours);
        yield return Summary(model, colours);
        if (model.Purchases is { Count: > 0 } purchases)
            yield return Purchased(purchases, colours);

        yield return Section("WARUNKI UMOWY", colours, spaceBefore: 10);
        yield return new Frame(new Column([.. model.Terms.Select((term, index) => (Block)new Row(
            new RowItem(new Paragraph(new Text($"{index + 1}.", new() { Bold = true, Colour = colours.PrimaryInk })), 22),
            new Paragraph(term)))])
        {
            Gap = 4,
            Style = new() { Size = 8.5 },
        })
        {
            Border = Border,
            Padding = 9,
        };

        if (model.Regulations is { } accepted)
        {
            yield return new Frame(new Paragraph(
                new Text("ZAAKCEPTOWANY REGULAMIN  ", new() { Bold = true, Colour = colours.PrimaryInk }),
                new Text(
                    $"Regulamin w wersji {OrDefault(accepted.Version, "bez oznaczenia wersji")} stanowi integralną część umowy i znajduje się w załączniku.",
                    new() { Size = 8.5 })))
            {
                SpaceBefore = 8,
                Background = Colour.Hex("#EEF6FF"),
                LeftBar = new(3, colours.Primary),
                Padding = 8,
                KeepTogether = true,
            };
        }

        if (!string.IsNullOrWhiteSpace(model.Notes))
        {
            yield return new Frame(new Column(
                new Paragraph("UWAGI DO WYDANIA") { Style = new() { Size = 8, Bold = true, Colour = colours.PrimaryInk }, KeepWithNext = true },
                new Paragraph(model.Notes) { SpaceBefore = 2, Style = new() { Size = 8.5 } }))
            {
                SpaceBefore = 8,
                Background = Colour.Hex("#FFF8E7"),
                LeftBar = new(3, colours.Secondary),
                Padding = 8,
            };
        }

        yield return new Row(Signature("Wypożyczający", model.CompanyName), Signature("Najemca", model.CustomerName))
        {
            Gap = 36,
            SpaceBefore = 4,
            KeepTogether = true,
        };

        if (model.Regulations is not { } regulations)
            yield break;

        yield return new PageBreak();
        yield return Section("ZAŁĄCZNIK 1 — ZAAKCEPTOWANY REGULAMIN", colours);
        yield return new Frame(new Column([.. RegulationsMetadata(regulations)]) { Gap = 2 }) { Border = Border, Background = Surface, Padding = 9, SpaceAfter = 10 };
        foreach (var block in RegulationsText(regulations.Text, colours))
            yield return block;
    }

    private static Frame Section(string title, Palette colours, double spaceBefore = 0) =>
        new(new Heading(1, title) { Style = new() { Size = 10, Bold = true, Colour = colours.PrimaryInk } })
        {
            LeftBar = new(5, colours.Secondary),
            Padding = new(8, 1),
            SpaceBefore = spaceBefore,
            SpaceAfter = 5,
            KeepWithNext = true,
        };

    private static Frame Parties(RentalContractDocumentModel model, Palette colours) =>
        new(new Row(
            Party("WYPOŻYCZAJĄCY", model.CompanyName, model.CompanyDetails, colours),
            Party("NAJEMCA", model.CustomerName, model.CustomerDetails, colours))
        {
            Gap = 20,
        })
        {
            Border = Border,
            Background = Surface,
            Padding = 10,
        };

    private static Column Party(string role, string name, IReadOnlyList<string> details, Palette colours) => new(
    [
        new Paragraph(role) { Style = new() { Size = 7.5, Bold = true, Colour = colours.SecondaryInk } },
        new Paragraph(name) { SpaceBefore = 2, Style = new() { Size = 10, Bold = true, Colour = colours.PrimaryInk } },
        .. details.Where(detail => !string.IsNullOrWhiteSpace(detail))
            .Select(detail => (Block)new Paragraph(detail) { SpaceBefore = 1, Style = new() { Size = 8, Colour = Muted } }),
    ]);

    private static Frame Metric(string label, string value, Palette colours) =>
        new(new Column(
            new Paragraph(label) { Style = new() { Size = 7, Bold = true, Colour = Muted } },
            new Paragraph(value) { SpaceBefore = 3, Style = new() { Size = 9.5, Bold = true, Colour = colours.PrimaryInk } }))
        {
            Border = Border,
            Padding = 8,
        };

    private static Table Items(RentalContractDocumentModel model, Palette colours) => new(
        28,
        Width.Share(),
        new(48, Align.Centre),
        new(Width.Auto.AtLeast(82), Align.Right),
        new(Width.Auto.AtLeast(82), Align.Right))
    {
        Padding = new(5, 6),
        HeaderBackground = colours.Primary,
        HeaderStyle = new() { Size = 7, Bold = true, Colour = colours.PrimaryText },
        Header = [new("LP.", "SPRZĘT", "ILOŚĆ", model.PriceUnitLabel, "WARTOŚĆ")],
        Style = new() { Size = 8.5 },
        Stripe = Surface,
        RowLine = ThinBorder,
        BottomLine = ThinBorder,
        Rows =
        [
            .. model.Items.Select((item, index) => new TableRow(
                (index + 1).ToString(Pl),
                new Cell(item.Name) { Style = PdfFonts.SemiBold },
                item.Quantity.ToString(Pl),
                Money(item.UnitPrice),
                new Cell(Money(item.Total)) { Style = PdfFonts.SemiBold })),
        ],
    };

    private static Frame Summary(RentalContractDocumentModel model, Palette colours)
    {
        var itemsTotal = model.Items.Sum(item => item.Total);
        var discount = Math.Max(0m, Math.Round(itemsTotal - model.TotalAmount, 2, MidpointRounding.AwayFromZero));
        var muted = new TextStyle { Colour = Muted };

        List<Block> lines = [];
        if (discount > 0m)
        {
            var green = new TextStyle { Colour = Discount };
            lines.Add(SummaryLine("Wartość pozycji", Money(itemsTotal), muted, PdfFonts.SemiBold));
            lines.Add(SummaryLine("Rabat promocyjny", $"−{Money(discount)}", green, PdfFonts.SemiBold with { Colour = Discount }));
        }

        lines.Add(SummaryLine("Wartość wypożyczenia", Money(model.TotalAmount), muted, PdfFonts.SemiBold));
        lines.Add(SummaryLine("Kaucja zwrotna", model.DepositAmount > 0 ? Money(model.DepositAmount) : "brak", muted, PdfFonts.SemiBold));
        lines.Add(new Rule(Border) { SpaceBefore = 3, SpaceAfter = 3 });
        lines.Add(SummaryLine(
            "WARTOŚĆ UMOWY",
            Money(model.TotalAmount),
            new() { Size = 10, Bold = true },
            new() { Size = 12, Bold = true, Colour = colours.PrimaryInk }));

        return new(new Column(lines) { Gap = 3 })
        {
            Width = 250,
            Align = Align.Right,
            SpaceBefore = 7,
            Border = Border,
            Background = Surface,
            Padding = 9,
            KeepTogether = true,
        };
    }

    /// <summary>Kupione towary są tylko informacją: nie zmieniają wartości najmu ani kaucji.</summary>
    private static Frame Purchased(IReadOnlyList<RentalContractLine> purchases, Palette colours) => new(new Column(
    [
        new Paragraph("KUPIONE RAZEM Z WYPOŻYCZENIEM") { Style = new() { Size = 8, Bold = true, Colour = colours.PrimaryInk }, KeepWithNext = true },
        .. purchases.Select(line => SummaryLine($"{line.Name} × {line.Quantity.ToString(Pl)}", Money(line.Total), new(), PdfFonts.SemiBold)),
        new Paragraph("Towary są własnością klienta i nie oddaje się ich ze sprzętem. Nie wchodzą do wartości najmu ani kaucji.")
            { SpaceBefore = 2, Style = new() { Size = 7.5, Colour = Muted } },
    ])
    {
        Gap = 2,
        Style = new() { Size = 8.5 },
    })
    {
        SpaceBefore = 8,
        Border = Border,
        Padding = 8,
        KeepTogether = true,
    };

    private static Row SummaryLine(string label, string amount, TextStyle labelStyle, TextStyle amountStyle) => new(
        new Paragraph(label) { Align = Align.Left, Style = labelStyle },
        new RowItem(new Paragraph(amount) { Align = Align.Right, Style = amountStyle }, Width.Auto))
    {
        Gap = 8,
        Align = VerticalAlign.Middle,
    };

    private static Column Signature(string role, string name) => new(
        new Spacer(32), // miejsce na podpis; odstęp przed blokiem znika na początku strony, a to nie
        new Rule(new(0.7, Muted)),
        new Paragraph(role) { SpaceBefore = 4, Align = Align.Centre, Style = new() { Size = 8, Bold = true } },
        new Paragraph(name) { Align = Align.Centre, Style = new() { Size = 7.5, Colour = Muted } });

    private static IEnumerable<Block> RegulationsMetadata(RentalContractRegulations regulations)
    {
        yield return MetadataLine("Wersja", OrDefault(regulations.Version, "brak oznaczenia"));
        yield return MetadataLine("Źródło", FormatRegulationsSource(regulations.Source));
        if (!string.IsNullOrWhiteSpace(regulations.Hash))
            yield return MetadataLine("SHA-256", FormatHash(regulations.Hash));
    }

    private static Paragraph MetadataLine(string label, string value) =>
        new(new Text($"{label}: ", PdfFonts.SemiBold with { Colour = Muted }), new Text(value, new() { Size = 8 }));

    private static IEnumerable<Block> RegulationsText(string text, Palette colours)
    {
        var paragraphs = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var body = new TextStyle { Size = 8.2 };

        foreach (var paragraph in paragraphs)
        {
            var lines = paragraph.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines is not [var first, .. var rest])
                continue;

            var isDocumentTitle = first.All(character => !char.IsLetter(character) || char.IsUpper(character));
            if (!isDocumentTitle && !NumberedHeading().IsMatch(first))
            {
                yield return new Paragraph(string.Join('\n', lines)) { SpaceAfter = 5, Style = body };
                continue;
            }

            yield return new Paragraph(first)
            {
                SpaceBefore = 4,
                SpaceAfter = 2,
                KeepWithNext = true,
                Style = new() { Size = isDocumentTitle ? 11 : 9, Bold = true, Colour = colours.PrimaryInk },
            };
            if (rest.Length > 0)
                yield return new Paragraph(string.Join('\n', rest)) { SpaceAfter = 4, Style = body };
        }
    }

    [GeneratedRegex(@"^\d+[.)]\s+\S", RegexOptions.CultureInvariant)]
    private static partial Regex NumberedHeading();

    private static string Money(decimal amount) => $"{amount.ToString("N2", Pl)} zł";

    private static string OrDefault(string? value, string otherwise) => string.IsNullOrWhiteSpace(value) ? otherwise : value;

    private sealed class Palette(RentalContractBranding branding)
    {
        public Colour Primary { get; } = Colour.Hex(branding.PrimaryColor);
        public Colour Secondary { get; } = Colour.Hex(branding.SecondaryColor);
        public Colour PrimaryText { get; } = Colour.Hex(branding.PrimaryTextColor);
        public Colour PrimaryInk { get; } = Colour.Hex(branding.PrimaryInkColor);
        public Colour SecondaryInk { get; } = Colour.Hex(branding.SecondaryInkColor);
    }

    private static string FormatHash(string hash)
    {
        var compact = new string(hash.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
        return compact.Length == 0
            ? hash
            : string.Join(" ", Enumerable.Range(0, (compact.Length + 7) / 8)
                .Select(index => compact.Substring(index * 8, Math.Min(8, compact.Length - index * 8))));
    }

    private static string FormatRegulationsSource(string? source)
        => source?.Trim().ToLowerInvariant() switch
        {
            "tenant" or "tenantcustom" or "tenant-custom" => "regulamin wypożyczalni",
            "platformdefault" or "platform-default" or "default" => "standard RentSpot",
            { Length: > 0 } value => value,
            _ => "nieoznaczone"
        };
}
