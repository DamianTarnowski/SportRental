using Microsoft.Extensions.Configuration;
using SkiaSharp;

namespace SportRental.Admin.Services.Storage;

public sealed class ImageVariantService
{
    private readonly IFileStorage _storage;
    private readonly ILogger<ImageVariantService> _logger;

    private static readonly int[] ImageWidths = [400, 800, 1280];
    private const int MaxImageDimension = 8192;
    private const long MaxImagePixels = 40_000_000L;

    public ImageVariantService(IFileStorage storage, IConfiguration config, ILogger<ImageVariantService> logger)
    {
        _storage = storage;
        _logger = logger;
    }

    public async Task<(string basePath, string defaultUrl, Dictionary<int, string> variants)> SaveProductImageAsync(
        Guid tenantId,
        Guid productId,
        string fileName,
        Stream content,
        CancellationToken ct = default)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        const int version = 1;
        var basePath = $"images/products/{tenantId}/{productId}/v{version}";

        await using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        var rawBytes = buffer.ToArray();
        if (rawBytes.Length == 0)
        {
            throw new InvalidDataException("Image stream is empty.");
        }

        using var skData = SKData.CreateCopy(rawBytes);
        using var codec = SKCodec.Create(skData)
            ?? throw new InvalidDataException("Unsupported or corrupted image format.");
        var codecInfo = codec.Info;
        if (codecInfo.Width <= 0 || codecInfo.Height <= 0 ||
            codecInfo.Width > MaxImageDimension || codecInfo.Height > MaxImageDimension ||
            (long)codecInfo.Width * codecInfo.Height > MaxImagePixels)
        {
            throw new InvalidDataException(
                $"Image dimensions {codecInfo.Width}x{codecInfo.Height} exceed safe processing bounds.");
        }

        using var decoded = SKBitmap.Decode(codec)
            ?? throw new InvalidDataException("Failed to decode image bitmap.");
        using var image = ApplyExifOrientation(decoded, codec.EncodedOrigin, out var ownsOriented);

        try
        {
            var originalWidth = image.Width;
            var originalHeight = image.Height;
            if (originalWidth <= 0 || originalHeight <= 0)
            {
                throw new InvalidDataException("Image dimensions must be positive.");
            }

            _logger.LogInformation("Loaded image: {Width}x{Height}", originalWidth, originalHeight);

            var originalPath = $"{basePath}/original{ext}";
            var originalBytes = EncodeBitmap(image, ext);
            await _storage.SaveAsync(originalPath, originalBytes, ct);
            _logger.LogInformation("Saved original: {Path}, Size: {Size}KB", originalPath, originalBytes.Length / 1024);

            var variants = new Dictionary<int, string>();
            var defaultUrl = string.Empty;

            foreach (var width in ImageWidths)
            {
                if (originalWidth <= width && width != 800)
                {
                    _logger.LogInformation("Skipping variant w{Width} (original is {OriginalWidth}px)", width, originalWidth);
                    continue;
                }

                var variantPath = $"{basePath}/w{width}{ext}";
                var targetHeight = Math.Max(1, (int)Math.Round(originalHeight * ((double)width / originalWidth)));
                var targetInfo = new SKImageInfo(width, targetHeight, image.ColorType, image.AlphaType);

                using var resized = image.Resize(targetInfo, SKFilterQuality.High)
                    ?? throw new InvalidOperationException($"Failed to resize image to {width}x{targetHeight}.");

                var variantBytes = EncodeBitmap(resized, ext);
                var variantUrl = await _storage.SaveAsync(variantPath, variantBytes, ct);
                variants[width] = variantUrl;

                _logger.LogInformation(
                    "Saved variant w{Width}: {Path}, Size: {Size}KB",
                    width,
                    variantPath,
                    variantBytes.Length / 1024);

                if (width == 800)
                {
                    defaultUrl = variantUrl;
                }
            }

            if (string.IsNullOrEmpty(defaultUrl) && variants.Count > 0)
            {
                defaultUrl = variants.Values.First();
            }

            return (basePath, defaultUrl, variants);
        }
        finally
        {
            if (ownsOriented && !ReferenceEquals(image, decoded))
            {
                image.Dispose();
            }
        }
    }

    private static byte[] EncodeBitmap(SKBitmap bitmap, string extension)
    {
        var (format, quality) = extension switch
        {
            ".jpg" or ".jpeg" => (SKEncodedImageFormat.Jpeg, 85),
            ".webp" => (SKEncodedImageFormat.Webp, 85),
            ".png" => (SKEncodedImageFormat.Png, 100),
            _ => (SKEncodedImageFormat.Jpeg, 85)
        };

        using var skImage = SKImage.FromBitmap(bitmap);
        using var encoded = skImage.Encode(format, quality)
            ?? throw new InvalidOperationException($"Failed to encode image as {format}.");
        return encoded.ToArray();
    }

    private static SKBitmap ApplyExifOrientation(SKBitmap source, SKEncodedOrigin origin, out bool ownsResult)
    {
        if (origin is SKEncodedOrigin.TopLeft or (SKEncodedOrigin)0)
        {
            ownsResult = false;
            return source;
        }

        var swapDimensions = origin is SKEncodedOrigin.LeftTop
            or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom
            or SKEncodedOrigin.LeftBottom;

        var targetWidth = swapDimensions ? source.Height : source.Width;
        var targetHeight = swapDimensions ? source.Width : source.Height;
        var oriented = new SKBitmap(targetWidth, targetHeight, source.ColorType, source.AlphaType);

        using var canvas = new SKCanvas(oriented);
        canvas.Clear(SKColors.Transparent);

        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Scale(-1, 1, targetWidth / 2f, 0);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.RotateDegrees(180, targetWidth / 2f, targetHeight / 2f);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Scale(1, -1, 0, targetHeight / 2f);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Translate(0, targetHeight);
                canvas.RotateDegrees(270);
                canvas.Scale(-1, 1, source.Width / 2f, 0);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(targetWidth, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(targetWidth, 0);
                canvas.RotateDegrees(90);
                canvas.Scale(-1, 1, source.Width / 2f, 0);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, targetHeight);
                canvas.RotateDegrees(270);
                break;
        }

        canvas.DrawBitmap(source, 0, 0);
        canvas.Flush();
        ownsResult = true;
        return oriented;
    }
}
