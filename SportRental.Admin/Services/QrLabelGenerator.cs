using Druk;
using SportRental.Admin.Services.Documents;
using SportRental.Admin.Services.QrCode;
using SportRental.Infrastructure.Domain;
using static Druk.Units;

namespace SportRental.Admin.Services;

/// <summary>
/// Generates printable PDF labels with codes for products.
/// BEZPIECZEŃSTWO: Metoda GenerateLabelsAsync (QR) jest zachowana w kodzie, ale wyłączona z UI.
/// Kody QR mogą być łatwo podmienione — stosujemy kody kreskowe Code 128 (GenerateBarcodeLabelAsync).
/// </summary>
public interface IQrLabelGenerator
{
    /// <summary>
    /// [WYŁĄCZONE Z UI] Generates PDF with QR code labels for products.
    /// Zachowane na wypadek przyszłej potrzeby — aktualnie używamy GenerateBarcodeLabelAsync.
    /// </summary>
    Task<byte[]> GenerateLabelsAsync(IEnumerable<(Product Product, int Quantity)> products, LabelSize labelSize = LabelSize.Medium);

    /// <summary>
    /// Generates PDF with barcode (Code 128) labels for products — aktualnie jedyna metoda używana w UI
    /// </summary>
    Task<byte[]> GenerateBarcodeLabelAsync(IEnumerable<(Product Product, int Quantity)> products, LabelSize labelSize = LabelSize.Medium);
}

public enum LabelSize
{
    Small,   // 30x30mm - 5 columns x 9 rows = 45 labels per page
    Medium,  // 50x50mm - 3 columns x 5 rows = 15 labels per page
    Large    // 70x70mm - 2 columns x 4 rows = 8 labels per page
}

public class QrLabelGenerator(IQrCodeGenerator qrCodeGenerator, IBarcodeGenerator barcodeGenerator, ILogger<QrLabelGenerator> logger) : IQrLabelGenerator
{
    private static readonly Line Border = new(0.5, Colour.Grey(224));
    private static readonly Colour Muted = Colour.Grey(117);

    public Task<byte[]> GenerateLabelsAsync(IEnumerable<(Product Product, int Quantity)> products, LabelSize labelSize = LabelSize.Medium)
    {
        var sheet = SheetOf(labelSize);
        var labels = LabelsOf(products, product => new Column(
            new Druk.QrCode(qrCodeGenerator.GenerateProductQrCodeData(product.Id, product.Name, product.Sku ?? "")) { Size = Mm(sheet.QrSize), Align = Align.Centre },
            Name(product, sheet),
            Sku(product, sheet)));
        return Task.FromResult(Print(labels, sheet));
    }

    public async Task<byte[]> GenerateBarcodeLabelAsync(IEnumerable<(Product Product, int Quantity)> products, LabelSize labelSize = LabelSize.Medium)
    {
        var sheet = SheetOf(labelSize);
        var ordered = products.Where(entry => entry.Quantity > 0).ToList();
        var barcodes = new Dictionary<Guid, (Picture Picture, string Data)>();
        foreach (var (product, _) in ordered.DistinctBy(entry => entry.Product.Id))
        {
            var data = barcodeGenerator.GenerateProductBarcodeData(product.Id, product.Sku);
            barcodes[product.Id] = (Picture.Load(await barcodeGenerator.GenerateBarcodeBytesAsync(data, 900, 240)), data);
        }

        var labels = LabelsOf(ordered, product =>
        {
            var (picture, data) = barcodes[product.Id];
            // Pod kreskami jest już ich treść, więc SKU drukujemy osobno tylko wtedy, gdy się od niej różni.
            var showSku = !string.IsNullOrWhiteSpace(product.Sku) && !string.Equals(product.Sku.Trim(), data, StringComparison.OrdinalIgnoreCase);
            var barcode = new Image(picture)
            {
                Width = Mm(sheet.InnerWidth),
                Height = Mm(showSku ? sheet.BarcodeHeight : sheet.TallBarcodeHeight),
                Align = Align.Centre,
                Description = data,
            };
            return showSku ? new Column(Name(product, sheet), barcode, Sku(product, sheet)) : new Column(Name(product, sheet), barcode);
        });
        return Print(labels, sheet);
    }

    private byte[] Print(IReadOnlyList<Block> labels, Sheet sheet) =>
        PdfPrinter.Print(
            new()
            {
                Font = PdfFonts.Outfit,
                Fallback = PdfFonts.Fallback,
                Title = "Etykiety produktów",
                Creator = "RentSpot",
                Language = "pl-PL",
                Style = new() { LineHeight = 1 },
                Gap = 0,
                Page = new() { Margins = Mm(Sheet.Margin) },
                Body = labels.Count == 0
                    ? [new Paragraph("Brak etykiet do wygenerowania") { Align = Align.Centre, Style = new() { Size = 14 } }]
                    : [.. Pages(labels, sheet)],
            },
            "arkusza etykiet",
            logger);

    private static IEnumerable<Block> Pages(IReadOnlyList<Block> labels, Sheet sheet)
    {
        var first = true;
        foreach (var page in labels.Chunk(sheet.Columns * sheet.Rows))
        {
            if (!first)
                yield return new PageBreak();
            first = false;

            foreach (var row in page.Chunk(sheet.Columns))
            {
                yield return new Row(
                [
                    .. row.Select(label => (RowItem)new Frame(label) { Border = Border, Padding = Mm(Sheet.LabelPadding), MinHeight = Mm(sheet.Height) }),
                    .. Enumerable.Repeat((RowItem)new Column(), sheet.Columns - row.Length),
                ]);
            }
        }
    }

    private static List<Block> LabelsOf(IEnumerable<(Product Product, int Quantity)> products, Func<Product, Block> label) =>
        [.. products.Where(entry => entry.Quantity > 0).SelectMany(entry => Enumerable.Repeat(label(entry.Product), entry.Quantity))];

    private static Paragraph Name(Product product, Sheet sheet) =>
        new(Shorten(product.Name, sheet.MaxCharacters)) { Align = Align.Centre, Style = new() { Size = sheet.FontSize, Bold = true } };

    private static Paragraph Sku(Product product, Sheet sheet) =>
        new(Shorten(product.Sku, sheet.MaxCharacters)) { Align = Align.Centre, Style = new() { Size = Math.Max(5, sheet.FontSize - 1), Colour = Muted } };

    private static string Shorten(string? text, int length)
    {
        var line = (text ?? "").ReplaceLineEndings(" ").Trim();
        return line.Length <= length ? line : line[..(length - 2)] + "..";
    }

    /// <summary>Podział kartki A4 na etykiety. Wymiary w milimetrach.</summary>
    private sealed record Sheet(
        int Columns, int Rows, double Height, double QrSize, double BarcodeHeight, double TallBarcodeHeight, double FontSize, int MaxCharacters)
    {
        public const double Margin = 8;
        public const double LabelPadding = 1.5;

        /// <summary>Cała szerokość etykiety bez odstępów. Kreski kodu są tak cienkie, że każdy milimetr mniej utrudnia odczyt.</summary>
        public double InnerWidth => (210 - 2 * Margin) / Columns - 2 * LabelPadding;
    }

    private static Sheet SheetOf(LabelSize size) => size switch
    {
        LabelSize.Small => new(5, 9, Height: 30, QrSize: 16, BarcodeHeight: 11, TallBarcodeHeight: 14, FontSize: 6, MaxCharacters: 12),
        LabelSize.Large => new(2, 4, Height: 68, QrSize: 42, BarcodeHeight: 26, TallBarcodeHeight: 32, FontSize: 10, MaxCharacters: 30),
        _ => new(3, 5, Height: 50, QrSize: 28, BarcodeHeight: 18, TallBarcodeHeight: 22, FontSize: 8, MaxCharacters: 20),
    };
}
