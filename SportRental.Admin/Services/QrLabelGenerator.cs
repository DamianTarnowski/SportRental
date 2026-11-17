using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SportRental.Admin.Services.Documents;
using SportRental.Admin.Services.QrCode;
using SportRental.Infrastructure.Domain;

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

public class QrLabelGenerator : IQrLabelGenerator
{
    private readonly IQrCodeGenerator _qrCodeGenerator;
    private readonly IBarcodeGenerator _barcodeGenerator;
    
    public QrLabelGenerator(IQrCodeGenerator qrCodeGenerator, IBarcodeGenerator barcodeGenerator)
    {
        _qrCodeGenerator = qrCodeGenerator;
        _barcodeGenerator = barcodeGenerator;
    }
    
    public async Task<byte[]> GenerateLabelsAsync(IEnumerable<(Product Product, int Quantity)> products, LabelSize labelSize = LabelSize.Medium)
    {
        QuestPDF.Settings.License = LicenseType.Community;
        QuestPdfFontRegistrar.EnsureRegistered();

        var (labelWidth, labelHeight, columns, rows, qrSize, fontSize) = GetLabelDimensions(labelSize);
        
        // Flatten products into individual labels
        var labels = products
            .SelectMany(p => Enumerable.Range(0, p.Quantity).Select(_ => p.Product))
            .ToList();
        
        if (!labels.Any())
        {
            // Return empty PDF
            return Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.DefaultTextStyle(t => t.FontFamily(QuestPdfFontRegistrar.FontFamilyName));
                    page.Content().AlignCenter().AlignMiddle().Text("Brak etykiet do wygenerowania").FontSize(14);
                });
            }).GeneratePdf();
        }
        
        // Pre-generate all QR codes
        var qrCodes = new Dictionary<Guid, byte[]>();
        foreach (var product in labels.DistinctBy(p => p.Id))
        {
            var qrData = _qrCodeGenerator.GenerateProductQrCodeData(product.Id, product.Name, product.Sku ?? "");
            var qrBytes = await _qrCodeGenerator.GenerateQrCodeBytesAsync(qrData, 400);
            qrCodes[product.Id] = qrBytes;
        }
        
        var labelsPerPage = columns * rows;
        var pageCount = (int)Math.Ceiling((double)labels.Count / labelsPerPage);
        
        return Document.Create(container =>
        {
            for (int pageIndex = 0; pageIndex < pageCount; pageIndex++)
            {
                var pageLabels = labels.Skip(pageIndex * labelsPerPage).Take(labelsPerPage).ToList();
                
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.DefaultTextStyle(t => t.FontFamily(QuestPdfFontRegistrar.FontFamilyName));
                    page.Margin(8, Unit.Millimetre);
                    
                    page.Content().Table(table =>
                    {
                        table.ColumnsDefinition(cols =>
                        {
                            for (int i = 0; i < columns; i++)
                            {
                                cols.RelativeColumn();
                            }
                        });
                        
                        int labelIndex = 0;
                        for (int row = 0; row < rows && labelIndex < pageLabels.Count; row++)
                        {
                            for (int col = 0; col < columns && labelIndex < pageLabels.Count; col++)
                            {
                                var product = pageLabels[labelIndex];
                                var qrBytes = qrCodes[product.Id];
                                
                                table.Cell()
                                    .Row((uint)(row + 1))
                                    .Column((uint)(col + 1))
                                    .Height(labelHeight, Unit.Millimetre)
                                    .Border(0.5f)
                                    .BorderColor(Colors.Grey.Lighten2)
                                    .Padding(1.5f, Unit.Millimetre)
                                    .Column(column =>
                                    {
                                        column.Item()
                                            .AlignCenter()
                                            .Height(qrSize, Unit.Millimetre)
                                            .Image(qrBytes)
                                            .FitArea();
                                        
                                        column.Item()
                                            .AlignCenter()
                                            .Text(text =>
                                            {
                                                text.ClampLines(1);
                                                text.Line(TruncateName(product.Name, labelSize))
                                                    .FontSize(fontSize)
                                                    .Bold();
                                            });
                                        
                                        column.Item()
                                            .AlignCenter()
                                            .Text(text =>
                                            {
                                                text.ClampLines(1);
                                                text.Line(TruncateName(product.Sku ?? "", labelSize))
                                                    .FontSize(Math.Max(5f, fontSize - 1))
                                                    .FontColor(Colors.Grey.Darken1);
                                            });
                                    });
                                
                                labelIndex++;
                            }
                        }
                    });
                });
            }
        }).GeneratePdf();
    }
    
    public async Task<byte[]> GenerateBarcodeLabelAsync(IEnumerable<(Product Product, int Quantity)> products, LabelSize labelSize = LabelSize.Medium)
    {
        QuestPDF.Settings.License = LicenseType.Community;
        QuestPdfFontRegistrar.EnsureRegistered();

        var (_, labelHeight, columns, rows, _, fontSize) = GetLabelDimensions(labelSize);
        var barcodeHeight = labelSize switch { LabelSize.Small => 11f, LabelSize.Medium => 18f, LabelSize.Large => 26f, _ => 18f };
        
        var labels = products
            .SelectMany(p => Enumerable.Range(0, p.Quantity).Select(_ => p.Product))
            .ToList();
        
        if (!labels.Any())
        {
            return Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.DefaultTextStyle(t => t.FontFamily(QuestPdfFontRegistrar.FontFamilyName));
                    page.Content().AlignCenter().AlignMiddle().Text("Brak etykiet do wygenerowania").FontSize(14);
                });
            }).GeneratePdf();
        }
        
        // Pre-generate all barcodes
        var barcodes = new Dictionary<Guid, (byte[] Bytes, string Data)>();
        foreach (var product in labels.DistinctBy(p => p.Id))
        {
            var barcodeData = _barcodeGenerator.GenerateProductBarcodeData(product.Id, product.Sku);
            var barcodeBytes = await _barcodeGenerator.GenerateBarcodeBytesAsync(barcodeData, 300, 80);
            barcodes[product.Id] = (barcodeBytes, barcodeData);
        }
        
        var labelsPerPage = columns * rows;
        var pageCount = (int)Math.Ceiling((double)labels.Count / labelsPerPage);
        
        return Document.Create(container =>
        {
            for (int pageIndex = 0; pageIndex < pageCount; pageIndex++)
            {
                var pageLabels = labels.Skip(pageIndex * labelsPerPage).Take(labelsPerPage).ToList();
                
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.DefaultTextStyle(t => t.FontFamily(QuestPdfFontRegistrar.FontFamilyName));
                    page.Margin(8, Unit.Millimetre);
                    
                    page.Content().Table(table =>
                    {
                        table.ColumnsDefinition(cols =>
                        {
                            for (int i = 0; i < columns; i++)
                                cols.RelativeColumn();
                        });
                        
                        int labelIndex = 0;
                        for (int row = 0; row < rows && labelIndex < pageLabels.Count; row++)
                        {
                            for (int col = 0; col < columns && labelIndex < pageLabels.Count; col++)
                            {
                                var product = pageLabels[labelIndex];
                                var (barcodeBytes, barcodeData) = barcodes[product.Id];
                                var showExtraSkuLine = !string.IsNullOrWhiteSpace(product.Sku) &&
                                                       !string.Equals(product.Sku.Trim(), barcodeData, StringComparison.OrdinalIgnoreCase);
                                var cellBarcodeHeight = showExtraSkuLine
                                    ? barcodeHeight
                                    : labelSize switch { LabelSize.Small => 14f, LabelSize.Medium => 22f, LabelSize.Large => 32f, _ => 22f };
                                
                                table.Cell()
                                    .Row((uint)(row + 1))
                                    .Column((uint)(col + 1))
                                    .Height(labelHeight, Unit.Millimetre)
                                    .Border(0.5f)
                                    .BorderColor(Colors.Grey.Lighten2)
                                    .Padding(1.5f, Unit.Millimetre)
                                    .Column(column =>
                                    {
                                        column.Item()
                                            .AlignCenter()
                                            .Text(text =>
                                            {
                                                text.ClampLines(1);
                                                text.Line(TruncateName(product.Name, labelSize))
                                                    .FontSize(fontSize)
                                                    .Bold();
                                            });
                                        
                                        column.Item()
                                            .AlignCenter()
                                            .Height(cellBarcodeHeight, Unit.Millimetre)
                                            .Image(barcodeBytes)
                                            .FitArea();
                                        
                                        if (showExtraSkuLine)
                                        {
                                            column.Item()
                                                .AlignCenter()
                                                .Text(text =>
                                                {
                                                    text.ClampLines(1);
                                                    text.Line(TruncateName(product.Sku ?? "", labelSize))
                                                        .FontSize(Math.Max(5f, fontSize - 1))
                                                        .FontColor(Colors.Grey.Darken1);
                                                });
                                        }
                                    });
                                
                                labelIndex++;
                            }
                        }
                    });
                });
            }
        }).GeneratePdf();
    }

    private static (float LabelWidth, float LabelHeight, int Columns, int Rows, float QrSize, float FontSize) GetLabelDimensions(LabelSize size)
    {
        return size switch
        {
            LabelSize.Small => (38f, 30f, 5, 9, 16f, 6f),
            LabelSize.Medium => (62f, 50f, 3, 5, 28f, 8f),
            LabelSize.Large => (92f, 68f, 2, 4, 42f, 10f),
            _ => (62f, 50f, 3, 5, 28f, 8f)
        };
    }
    
    private static string TruncateName(string name, LabelSize size)
    {
        var maxLength = size switch
        {
            LabelSize.Small => 12,
            LabelSize.Medium => 20,
            LabelSize.Large => 30,
            _ => 20
        };
        
        if (string.IsNullOrEmpty(name)) return "";
        return name.Length <= maxLength ? name : name.Substring(0, maxLength - 2) + "..";
    }
}
