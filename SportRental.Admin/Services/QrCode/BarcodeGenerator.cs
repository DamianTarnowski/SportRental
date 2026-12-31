using System.Diagnostics;
using Druk;
using SportRental.Admin.Services.Documents;

namespace SportRental.Admin.Services.QrCode;

public interface IBarcodeGenerator
{
    /// <summary>
    /// Generates a Code 128 barcode as a base64 data URL
    /// </summary>
    Task<string> GenerateBarcodeAsync(string data, int width = 300, int height = 80, CancellationToken ct = default);

    /// <summary>
    /// Generates a Code 128 barcode as PNG bytes
    /// </summary>
    Task<byte[]> GenerateBarcodeBytesAsync(string data, int width = 300, int height = 80, CancellationToken ct = default);

    /// <summary>
    /// Generates barcode data for a product (based on SKU or short ID)
    /// </summary>
    string GenerateProductBarcodeData(Guid productId, string? sku);
}

public class BarcodeGenerator : IBarcodeGenerator
{
    private readonly ILogger<BarcodeGenerator> _logger;

    public BarcodeGenerator(ILogger<BarcodeGenerator> logger)
    {
        _logger = logger;
    }

    public Task<string> GenerateBarcodeAsync(string data, int width = 300, int height = 80, CancellationToken ct = default)
    {
        try
        {
            var pngBytes = GenerateBarcodePng(data, width, height);
            var base64 = Convert.ToBase64String(pngBytes);
            _logger.LogDebug("Generated barcode for data: {Data}", data);
            return Task.FromResult($"data:image/png;base64,{base64}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to generate barcode for data: {Data}", data);
            throw;
        }
    }

    public Task<byte[]> GenerateBarcodeBytesAsync(string data, int width = 300, int height = 80, CancellationToken ct = default)
    {
        try
        {
            var pngBytes = GenerateBarcodePng(data, width, height);
            _logger.LogDebug("Generated barcode bytes for data: {Data}", data);
            return Task.FromResult(pngBytes);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to generate barcode bytes for data: {Data}", data);
            throw;
        }
    }

    public string GenerateProductBarcodeData(Guid productId, string? sku)
    {
        // Code 128 koduje tylko ASCII, więc SKU z polską literą dostaje kod z numeru produktu, tak jak brak SKU albo SKU za długie.
        if (!string.IsNullOrWhiteSpace(sku) && sku.Length <= 20 && sku.All(character => character is >= ' ' and <= '~'))
            return sku;

        // Otherwise use short product ID (first 8 chars of GUID)
        return $"SR{productId.ToString("N")[..8].ToUpper()}";
    }

    /// <summary>
    /// Kreska ma całą liczbę pikseli szerokości, więc krawędzie są ostre i skaner czyta kod z ekranu.
    /// Kod za długi na podaną szerokość dostaje szerszy obraz zamiast nieczytelnie cienkich kresek.
    /// </summary>
    private static byte[] GenerateBarcodePng(string data, int width, int height)
    {
        ArgumentException.ThrowIfNullOrEmpty(data);
        // Znak Code 128 ma 11 modułów. Do treści dochodzą start, suma, dłuższy stop i po 10 pustych modułów z obu stron.
        var modules = 11 * (data.Length + 3) + 22;
        var module = Math.Max(1, width / modules);
        width = Math.Max(width, modules);
        var label = height * 0.28;

        // Jeden punkt dokumentu to jeden piksel obrazka.
        var document = new Document
        {
            Font = PdfFonts.Outfit,
            Fallback = PdfFonts.Fallback,
            Page = new() { Width = width, Height = height, Margins = 0 },
            Style = new() { Size = label, LineHeight = 1 },
            Gap = 0,
            Body = [new Barcode(data) { ModuleWidth = module, Height = Math.Floor(height - label * 1.3), Align = Align.Centre }],
        };
        return document.ToImages(new() { Width = width, Pages = ..1 }) switch
        {
            ImageResult.Done done => done.Pages[0].Png,
            ImageResult.Rejected rejected => throw new InvalidOperationException($"Kod kreskowy nie powstał: {rejected.Message}"),
            _ => throw new UnreachableException()
        };
    }
}
