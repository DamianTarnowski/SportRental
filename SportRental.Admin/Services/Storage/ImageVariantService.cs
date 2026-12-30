using System.Diagnostics;
using Kadr;

namespace SportRental.Admin.Services.Storage;

/// <summary>
/// Zdjęcia produktów i loga wypożyczalni. Plik od użytkownika nigdy nie trafia do magazynu wprost: biblioteka Kadr sprawdza format i rozmiar,
/// obraca według EXIF, przelicza barwy na sRGB, usuwa metadane i zapisuje obraz od nowa.
/// </summary>
public sealed class ImageVariantService(IFileStorage storage, ILogger<ImageVariantService> logger)
{
    private const int DefaultWidth = 800;
    private const int MaxLogoEdge = 1024;
    private const int Quality = 85;

    private static readonly int[] ImageWidths = [400, DefaultWidth, 1280];

    private static readonly HashSet<PhotoFormat> AllowedFormats = [PhotoFormat.Jpeg, PhotoFormat.Png, PhotoFormat.WebP];

    private static readonly PhotoLimits ProductLimits = new() { MaxSide = 8192, MaxPixels = 40_000_000, Formats = AllowedFormats };

    private static readonly PhotoLimits LogoLimits = new()
    {
        MaxBytes = 10 * 1024 * 1024,
        MaxSide = 4096,
        MaxPixels = 4096 * 4096,
        Formats = AllowedFormats,
    };

    public async Task<(string basePath, string defaultUrl, Dictionary<int, string> variants)> SaveProductImageAsync(
        Guid tenantId,
        Guid productId,
        string fileName,
        Stream content,
        CancellationToken ct = default)
    {
        var (ext, output) = OutputFor(fileName);
        const int version = 1;
        var basePath = $"images/products/{tenantId}/{productId}/v{version}";
        var upload = await ReadAsync(content, ProductLimits, ct);

        var original = Process(upload, new() { Output = output, Quality = Quality }, ProductLimits, ct);
        await storage.SaveAsync($"{basePath}/original{ext}", original.Bytes, ct);
        logger.LogInformation("Zapisano oryginał zdjęcia {Path}: {Photo}", $"{basePath}/original{ext}", original);

        var variants = new Dictionary<int, string>();
        foreach (var width in ImageWidths)
        {
            // Wariant domyślny powstaje zawsze, bo na niego wskazuje adres zdjęcia. Mniejszego zdjęcia nie powiększamy.
            if (original.Width <= width && width != DefaultWidth)
                continue;

            var variant = original.Width <= width
                ? original
                : Process(upload, new() { Width = width, Output = output, Quality = Quality }, ProductLimits, ct);
            variants[width] = await storage.SaveAsync($"{basePath}/w{width}{ext}", variant.Bytes, ct);
            logger.LogInformation("Zapisano wariant zdjęcia {Path}: {Photo}", $"{basePath}/w{width}{ext}", variant);
        }

        return (basePath, variants[DefaultWidth], variants);
    }

    public async Task<string> SaveTenantLogoAsync(
        Guid tenantId,
        string fileName,
        Stream content,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("Identyfikator wypożyczalni jest wymagany.", nameof(tenantId));
        if (Path.GetExtension(fileName).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".webp"))
            throw new InvalidDataException("Logo musi być prawidłowym plikiem PNG, JPG lub WebP.");

        var (ext, output) = OutputFor(fileName);
        var upload = await ReadAsync(content, LogoLimits, ct);
        var logo = Process(upload, new() { Width = MaxLogoEdge, Height = MaxLogoEdge, Output = output, Quality = Quality }, LogoLimits, ct);

        var path = $"images/tenants/{tenantId}/{tenantId}{ext}";
        var url = await storage.SaveAsync(path, logo.Bytes, ct);
        logger.LogInformation("Zapisano logo wypożyczalni {Path}: {Photo}", path, logo);
        return url;
    }

    /// <summary>Format zapisu wynika z rozszerzenia nazwy. Każde inne niż PNG i WebP daje JPEG z rozszerzeniem, które do niego pasuje.</summary>
    private static (string Extension, PhotoOutput Output) OutputFor(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".png" => (".png", PhotoOutput.Png),
        ".webp" => (".webp", PhotoOutput.WebP),
        ".jpeg" => (".jpeg", PhotoOutput.Jpeg),
        _ => (".jpg", PhotoOutput.Jpeg),
    };

    /// <summary>Czyta plik do pamięci, ale najwyżej o jeden bajt ponad limit.</summary>
    private static async Task<byte[]> ReadAsync(Stream content, PhotoLimits limits, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        int read;
        while ((read = await content.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > limits.MaxBytes)
                throw new InvalidDataException($"Plik obrazu jest za duży. Limit to {limits.MaxBytes / (1024 * 1024)} MB.");
        }

        return buffer.ToArray();
    }

    private PhotoResult.Done Process(byte[] upload, PhotoRequest request, PhotoLimits limits, CancellationToken ct)
    {
        switch (Photo.Process(upload, request, limits, ct))
        {
            case PhotoResult.Done done:
                return done;
            case PhotoResult.Rejected rejected:
                logger.LogWarning("Odrzucono plik obrazu ({Reason}): {Message}", rejected.Reason, rejected.Message);
                throw new InvalidDataException(Explain(rejected.Reason, upload, limits));
            default:
                throw new UnreachableException();
        }
    }

    private static string Explain(PhotoRejection reason, byte[] upload, PhotoLimits limits) => reason switch
    {
        PhotoRejection.Empty => "Plik obrazu jest pusty.",
        PhotoRejection.TooManyBytes => $"Plik obrazu jest za duży. Limit to {limits.MaxBytes / (1024 * 1024)} MB.",
        PhotoRejection.TooLarge when PhotoHeader.TryRead(upload, out var header) =>
            $"Obraz ma {header.Width}x{header.Height} pikseli, a najdłuższy bok może mieć {limits.MaxSide}, przy najwyżej {limits.MaxPixels / 1_000_000} mln pikseli.",
        PhotoRejection.UnknownFormat or PhotoRejection.FormatNotAllowed => "Nieobsługiwany format obrazu. Wgraj plik JPG, PNG lub WebP.",
        _ => "Plik obrazu jest uszkodzony.",
    };
}
