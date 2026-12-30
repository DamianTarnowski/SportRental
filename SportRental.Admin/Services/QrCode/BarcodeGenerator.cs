using BarcodeStandard;
using SkiaSharp;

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

    private static byte[] GenerateBarcodePng(string data, int width, int height)
    {
        // Pismo rośnie razem z obrazkiem, a długi kod mieści się w jego szerokości.
        using var labelFont = new SKFont(SKTypeface.Default, Math.Min(height * 0.35f, width / (0.65f * data.Length)));
        var barcode = new Barcode
        {
            IncludeLabel = true,
            AlternateLabel = data,
            LabelFont = labelFont,
            Width = width,
            Height = height,
            BackColor = SKColors.White,
            ForeColor = SKColors.Black
        };

        using var image = barcode.Encode(BarcodeStandard.Type.Code128, data);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }
}
