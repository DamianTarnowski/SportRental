using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using SportRental.Admin.Services.Storage;

namespace SportRental.Admin.Tests.Services.Storage;

public sealed class ImageVariantServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly LocalFileStorage _storage;
    private readonly ImageVariantService _service;
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _productId = Guid.NewGuid();

    public ImageVariantServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"sr-img-variants-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);

        _storage = new LocalFileStorage(new TempWebHostEnvironment(_tempRoot));
        _service = new ImageVariantService(_storage, NullLogger<ImageVariantService>.Instance);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of test temp folder.
        }
    }

    [Fact]
    public async Task SaveProductImageAsync_WithLargeImage_CreatesAllVariantsOnDisk()
    {
        using var stream = CreateEncodedImageStream(2000, 1500, SKEncodedImageFormat.Jpeg);

        var (basePath, defaultUrl, variants) = await _service.SaveProductImageAsync(
            _tenantId, _productId, "test.jpg", stream);

        basePath.Should().Contain(_tenantId.ToString());
        basePath.Should().Contain(_productId.ToString());
        defaultUrl.Should().Contain("w800.jpg");

        variants.Should().ContainKeys(400, 800, 1280);

        (await _storage.ExistsAsync($"{basePath}/original.jpg")).Should().BeTrue();
        (await _storage.ExistsAsync($"{basePath}/w400.jpg")).Should().BeTrue();
        (await _storage.ExistsAsync($"{basePath}/w800.jpg")).Should().BeTrue();
        (await _storage.ExistsAsync($"{basePath}/w1280.jpg")).Should().BeTrue();
    }

    [Fact]
    public async Task SaveProductImageAsync_WithSmallImage_SkipsBiggerVariants()
    {
        using var stream = CreateEncodedImageStream(300, 200, SKEncodedImageFormat.Jpeg);

        var (basePath, _, variants) = await _service.SaveProductImageAsync(
            _tenantId, _productId, "small.jpg", stream);

        basePath.Should().NotBeNullOrEmpty();
        variants.Should().ContainKey(800);
        variants.Should().NotContainKey(400);
        variants.Should().NotContainKey(1280);
    }

    [Fact]
    public async Task SaveProductImageAsync_WithPngFile_PreservesPngFormat()
    {
        using var stream = CreateEncodedImageStream(1000, 800, SKEncodedImageFormat.Png);

        var (basePath, defaultUrl, _) = await _service.SaveProductImageAsync(
            _tenantId, _productId, "test.png", stream);

        defaultUrl.Should().EndWith(".png");
        var bytes = await _storage.ReadAsync($"{basePath}/w800.png");
        using var codec = SKCodec.Create(SKData.CreateCopy(bytes));
        codec.Should().NotBeNull();
        codec!.EncodedFormat.Should().Be(SKEncodedImageFormat.Png);
    }

    [Fact]
    public async Task SaveProductImageAsync_WithWebpFile_PreservesWebpFormat()
    {
        using var stream = CreateEncodedImageStream(1000, 800, SKEncodedImageFormat.Webp);

        var (basePath, defaultUrl, _) = await _service.SaveProductImageAsync(
            _tenantId, _productId, "test.webp", stream);

        defaultUrl.Should().EndWith(".webp");
        var bytes = await _storage.ReadAsync($"{basePath}/w800.webp");
        using var codec = SKCodec.Create(SKData.CreateCopy(bytes));
        codec.Should().NotBeNull();
        codec!.EncodedFormat.Should().Be(SKEncodedImageFormat.Webp);
    }

    [Fact]
    public async Task SaveProductImageAsync_ReturnsCorrectBasePath()
    {
        using var stream = CreateEncodedImageStream(800, 600, SKEncodedImageFormat.Jpeg);

        var (basePath, _, _) = await _service.SaveProductImageAsync(
            _tenantId, _productId, "test.jpg", stream);

        basePath.Should().Be($"images/products/{_tenantId}/{_productId}/v1");
    }

    [Fact]
    public async Task SaveProductImageAsync_VariantUrlsAreValid()
    {
        using var stream = CreateEncodedImageStream(1500, 1000, SKEncodedImageFormat.Jpeg);

        var (_, defaultUrl, variants) = await _service.SaveProductImageAsync(
            _tenantId, _productId, "test.jpg", stream);

        defaultUrl.Should().StartWith("/images/products/");

        foreach (var (width, url) in variants)
        {
            url.Should().StartWith("/images/products/");
            url.Should().Contain($"w{width}");
        }
    }

    [Fact]
    public async Task SaveProductImageAsync_MaintainsAspectRatio()
    {
        using var stream = CreateEncodedImageStream(1600, 800, SKEncodedImageFormat.Jpeg);

        var (basePath, _, _) = await _service.SaveProductImageAsync(
            _tenantId, _productId, "wide.jpg", stream);

        var savedBytes800 = await _storage.ReadAsync($"{basePath}/w800.jpg");
        using var resizedBitmap = SKBitmap.Decode(savedBytes800);

        resizedBitmap.Should().NotBeNull();
        resizedBitmap.Width.Should().Be(800);
        resizedBitmap.Height.Should().BeInRange(395, 405);
    }

    [Fact]
    public async Task SaveProductImageAsync_WithSmallImage_DoesNotEnlargeIt()
    {
        using var stream = CreateEncodedImageStream(300, 200, SKEncodedImageFormat.Jpeg);

        var (basePath, _, _) = await _service.SaveProductImageAsync(_tenantId, _productId, "small.jpg", stream);

        using var saved = SKBitmap.Decode(await _storage.ReadAsync($"{basePath}/w800.jpg"));
        (saved.Width, saved.Height).Should().Be((300, 200));
    }

    [Fact]
    public async Task SaveProductImageAsync_WithSidewaysPhonePhoto_TurnsItAndRemovesMetadata()
    {
        // Telefon zapisuje obraz leżący na boku i dopisuje w EXIF, że trzeba go obrócić o 90 stopni.
        using var stream = new MemoryStream(WithExifOrientation(CreateEncodedImageStream(1600, 800, SKEncodedImageFormat.Jpeg).ToArray(), 6));

        var (basePath, _, _) = await _service.SaveProductImageAsync(_tenantId, _productId, "phone.jpg", stream);

        var bytes = await _storage.ReadAsync($"{basePath}/original.jpg");
        using var saved = SKBitmap.Decode(bytes);
        (saved.Width, saved.Height).Should().Be((800, 1600));
        bytes.AsSpan().IndexOf("Exif"u8).Should().Be(-1, "metadane zdjęcia, np. położenie, nie mogą trafić do publicznego katalogu");
    }

    [Fact]
    public async Task SaveTenantLogoAsync_LargeLogo_IsMadeSmallerAndNonImageIsRefused()
    {
        using var logo = CreateEncodedImageStream(3000, 1500, SKEncodedImageFormat.Png);
        var url = await _service.SaveTenantLogoAsync(_tenantId, "logo.png", logo);

        using var saved = SKBitmap.Decode(await _storage.ReadAsync(url.TrimStart('/')));
        (saved.Width, saved.Height).Should().Be((1024, 512));

        await using var svg = new MemoryStream("<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray());
        var act = () => _service.SaveTenantLogoAsync(_tenantId, "logo.png", svg);
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task SaveProductImageAsync_WithInvalidBytes_FailsClosed()
    {
        await using var invalidStream = new MemoryStream("not-an-image"u8.ToArray());

        var act = () => _service.SaveProductImageAsync(_tenantId, _productId, "bad.jpg", invalidStream);

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task SaveProductImageAsync_WithIphonePhotoNamedJpg_SaysWhichFormatsWork()
    {
        // iPhone zapisuje HEIC. Po zmianie samej nazwy na .jpg plik nie jest uszkodzony, tylko w formacie, którego nie czytamy.
        byte[] heic = [0, 0, 0, 24, .. "ftypheic"u8, 0, 0, 0, 0, .. "mif1heic"u8, .. new byte[64]];

        var act = () => _service.SaveProductImageAsync(_tenantId, _productId, "IMG_0001.jpg", new MemoryStream(heic));

        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("Nieobsługiwany format obrazu. Wgraj plik JPG, PNG lub WebP.");
    }

    [Fact]
    public async Task SaveProductImageAsync_WithOversizedDimensionsHeader_RejectsBeforeBitmapAllocation()
    {
        await using var oversizedPng = CreateOversizedHeaderPngStream(width: 16384, height: 16384);

        var act = () => _service.SaveProductImageAsync(_tenantId, _productId, "bomb.png", oversizedPng);

        await act.Should().ThrowAsync<InvalidDataException>()
            .WithMessage("*16384x16384*");
    }

    private static MemoryStream CreateOversizedHeaderPngStream(int width, int height)
    {
        using var tiny = CreateEncodedImageStream(1, 1, SKEncodedImageFormat.Png);
        var bytes = tiny.ToArray();

        // PNG layout: 8-byte signature, then IHDR chunk: [4B length=13][4B 'IHDR'][4B width BE][4B height BE][5B rest][4B CRC32]
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16, 4), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20, 4), height);
        var crc = ComputePngCrc32(bytes.AsSpan(12, 17)); // 'IHDR' (4B) + IHDR data (13B)
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(29, 4), crc);

        return new MemoryStream(bytes);
    }

    private static uint ComputePngCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return ~crc;
    }

    /// <summary>Wstawia zaraz po początku pliku JPEG segment APP1 z jednym wpisem EXIF: orientacją.</summary>
    private static byte[] WithExifOrientation(byte[] jpeg, byte orientation)
    {
        byte[] segment =
        [
            0xFF, 0xE1, 0x00, 0x22, .. "Exif\0\0"u8,
            .. "MM"u8, 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08, // TIFF, katalog od bajtu 8
            0x00, 0x01, 0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01, 0x00, orientation, 0x00, 0x00, // jeden wpis: 0x0112, SHORT
            0x00, 0x00, 0x00, 0x00,
        ];
        return [.. jpeg[..2], .. segment, .. jpeg[2..]];
    }

    private static MemoryStream CreateEncodedImageStream(int width, int height, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(28, 110, 242));
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(format, 85);
        return new MemoryStream(encoded.ToArray());
    }

    private sealed class TempWebHostEnvironment(string webRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "SportRental.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = webRootPath;
        public string EnvironmentName { get; set; } = "Development";
        public string WebRootPath { get; set; } = webRootPath;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
