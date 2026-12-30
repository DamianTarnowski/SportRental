using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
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
        var config = new ConfigurationBuilder().Build();
        _service = new ImageVariantService(_storage, config, NullLogger<ImageVariantService>.Instance);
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
    public async Task SaveProductImageAsync_WithInvalidBytes_FailsClosed()
    {
        await using var invalidStream = new MemoryStream("not-an-image"u8.ToArray());

        var act = () => _service.SaveProductImageAsync(_tenantId, _productId, "bad.jpg", invalidStream);

        await act.Should().ThrowAsync<InvalidDataException>();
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
