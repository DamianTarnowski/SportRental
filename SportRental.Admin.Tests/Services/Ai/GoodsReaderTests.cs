using System.Buffers.Binary;
using System.Text;
using AwesomeAssertions;
using Druk;
using Druk.Fonts;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.QrCode;
using SportRental.Admin.Services.Sales;

namespace SportRental.Admin.Tests.Services.Ai;

public sealed class GoodsReaderTests
{
    [Fact]
    public void PurchasePriceNeverBecomesTheSalePrice()
    {
        var found = GoodsReader.Map(new() { Name = " Wosk Swix PS7 60 g ", Quantity = 10, PurchaseNet = 28.50m, VatPercent = 23m });

        found.Name.Should().Be("Wosk Swix PS7 60 g");
        found.PurchasePrice.Should().Be(35.06m);
        (found.Price, found.PriceSource, found.Quantity).Should().Be((null, GoodsPriceSource.None, 10));
    }

    [Fact]
    public void GivenPriceWinsAndEstimateIsMarked()
    {
        var given = GoodsReader.Map(new() { Name = "Wosk", SalePrice = 45m, MarketPrice = 60m });
        var estimated = GoodsReader.Map(new() { Name = "Wosk", MarketPrice = 60m });

        (given.Price, given.PriceSource).Should().Be((45m, GoodsPriceSource.Given));
        (estimated.Price, estimated.PriceSource, estimated.Quantity).Should().Be((60m, GoodsPriceSource.Estimated, 1));
    }

    [Theory]
    [InlineData("77.00", "40", "108")]
    [InlineData("50.00", "100", "100")]
    [InlineData("18.33", "0", "19")]
    [InlineData("18.33", "-1", null)]
    [InlineData("18.33", "501", null)]
    [InlineData("0", "40", null)]
    [InlineData(null, "40", null)]
    public void MarkupGivesAFullZlotyPriceAboveTheCost(string? cost, string percent, string? price) =>
        new GoodsFound("Wosk", null, null, null, 1, null, GoodsPriceSource.None, Number(cost)).WithMarkup(Number(percent)!.Value).Should().Be(Number(price));

    private static decimal? Number(string? text) => text is null ? null : decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void BatchesOfTheSameGoodsBecomeOneLine()
    {
        var merged = GoodsReader.Merge(new[] { ("Wosk Swix PS7", 10m), ("Gogle", 1m), ("wosk swix ps7", 2m) }
            .Select(item => GoodsReader.Map(new() { Name = item.Item1, Quantity = item.Item2 })));

        merged.Select(item => (item.Name, item.Quantity)).Should().Equal(("Wosk Swix PS7", 12), ("Gogle", 1));
    }

    [Theory]
    [InlineData(-23)]
    [InlineData(1000)]
    public void AbsurdTaxDoesNotInventAPurchasePrice(int vat) =>
        GoodsReader.Map(new() { Name = "Wosk", PurchaseNet = 1e27m, VatPercent = vat, Quantity = 0.5m })
            .Should().Match<GoodsFound>(found => found.PurchasePrice == null && found.Quantity == 1);

    [Fact]
    public void MissingNameAndNegativeNumbersAreErrors()
    {
        GoodsReader.Check(new() { Items = [new() { Name = "Wosk", Quantity = 2 }] }).Should().BeEmpty();
        GoodsReader.Check(new() { Items = [new() { Name = " " }] }).Should().NotBeEmpty();
        GoodsReader.Check(new() { Items = [new() { Name = "Wosk", Quantity = -2 }] }).Should().NotBeEmpty();
    }

    [Fact]
    public void InvoiceInPdfIsReadAsText()
    {
        var invoice = new Document { Font = Liberation.Sans, Body = ["Faktura zakupu", "Wosk Swix PS7 60 g, 10 szt., 28,50 zł netto, VAT 23%, razem 285,00 zł"] };
        var pdf = invoice.ToPdf().Should().BeOfType<PdfResult.Done>().Subject.Bytes;

        Open(pdf, "faktura.pdf").Should().BeOfType<GoodsText>().Which.Text.Should().Contain("Wosk Swix PS7 60 g, 10 szt.");
    }

    [Fact]
    public void KsefInvoiceIsReadAsRowsWithoutTags()
    {
        const string invoice = """
            <?xml version="1.0" encoding="UTF-8"?>
            <Faktura xmlns="http://crd.gov.pl/wzor/2025/06/25/13775/">
              <Fa>
                <P_2>FV/12/2027</P_2>
                <FaWiersz><NrWierszaFa>1</NrWierszaFa><P_7>Wosk Swix PS7 60 g</P_7><P_8A>szt.</P_8A><P_8B>10</P_8B><P_9A>28.50</P_9A><P_11>285.00</P_11><P_12>23</P_12></FaWiersz>
                <FaWiersz><NrWierszaFa>2</NrWierszaFa><P_7>Gogle Uvex</P_7><P_8A>szt.</P_8A><P_8B>3</P_8B><P_9A>120.00</P_9A><P_11>360.00</P_11><P_12>23</P_12></FaWiersz>
              </Fa>
            </Faktura>
            """;

        var text = Open(Encoding.UTF8.GetBytes(invoice), "faktura.xml").Should().BeOfType<GoodsText>().Subject.Text;

        text.Should().ContainAll("Wosk Swix PS7 60 g", "28.50", "Gogle Uvex", "120.00", "P_9A").And.NotContain("</P_7>");
    }

    [Fact]
    public void ScannedInvoiceWithPrintedFooterIsShownToTheModelAsPicture()
    {
        // Portal dopisuje pod skanem stopkę. Jest w niej dość liter, żeby strona uchodziła za tekst, ale towary są tylko na obrazku.
        var paper = new Document
        {
            Font = Liberation.Sans,
            Body = [.. Enumerable.Range(1, 30).Select(row => (Block)$"{row}. Wosk Swix PS{row}, 10 szt., {row},50 zł netto")],
        };
        var scan = paper.ToImages(new() { Width = 1240, Pages = ..1 }).Should().BeOfType<ImageResult.Done>().Subject.Pages[0].Png;
        var invoice = new Document
        {
            Font = Liberation.Sans,
            Page = new() { Margins = 30 },
            Body =
            [
                new Image(Picture.Load(scan)) { Width = 520 },
                new Paragraph("Wydrukowano z portalu hurtowni przez Jana Testowego, 4 stycznia 2027, strona 1 z 1, zamówienie 1234/27") { Style = new() { Size = 8 } },
            ],
        };
        var pdf = invoice.ToPdf().Should().BeOfType<PdfResult.Done>().Subject.Bytes;

        Open(pdf, "faktura.pdf").Should().BeOfType<GoodsImage>().Which.ContentType.Should().Be("application/pdf");
    }

    [Fact]
    public void SpreadsheetTextIsRead() =>
        Open(Encoding.UTF8.GetBytes("nazwa;sztuk;cena\nWosk Swix PS7;10;45,00\n"), "cennik.csv").Should().BeOfType<GoodsText>().Which.Text.Should().Contain("Swix PS7");

    [Fact]
    public void PhotoIsMadeSmallerBeforeTheModelSeesIt()
    {
        using var bitmap = new SKBitmap(3000, 1000);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);

        var photo = Open(png.ToArray(), "polka.png").Should().BeOfType<GoodsImage>().Subject;

        photo.ContentType.Should().Be("image/jpeg");
        using var saved = SKBitmap.Decode(photo.Data);
        (saved.Width, saved.Height).Should().Be((2000, 667));
    }

    [Fact]
    public void SilentRecordingIsRefusedBeforeItCostsAnything() =>
        Open(Wav(TimeSpan.FromSeconds(2)), null).Should().BeOfType<SaleRefused>().Which.Message.Should().StartWith("Nie słychać w tym nagraniu słów");

    [Theory]
    [InlineData("")]
    [InlineData("%PDF-1.7 uszkodzony")]
    [InlineData("PK\u0003\u0004 uszkodzony")]
    public void BrokenFileIsRefused(string content) => Open(Encoding.UTF8.GetBytes(content), "plik.pdf").Should().BeOfType<SaleRefused>();

    [Theory]
    [InlineData("SKU-1", 300, 80, 300)]
    [InlineData("NARTY-SNIEZKA-ROZMIAR-170-CZERWONE", 300, 80, 429)]
    public async Task BarcodeHasSharpBarsAndRoomForLongCodes(string data, int width, int height, int expectedWidth)
    {
        var png = await new BarcodeGenerator(NullLogger<BarcodeGenerator>.Instance).GenerateBarcodeBytesAsync(data, width, height);

        using var picture = SKBitmap.Decode(png);
        (picture.Width, picture.Height).Should().Be((expectedWidth, height));
        var row = Enumerable.Range(0, picture.Width).Select(x => picture.GetPixel(x, height / 4).Red).ToArray();
        row.Should().OnlyContain(red => red == 0 || red == 255, "krawędzie kresek leżą na granicy pikseli");
        row.Zip(row.Skip(1)).Count(pair => pair.First != pair.Second).Should().BeGreaterThan(30);
    }

    private static object? Open(byte[] file, string? name) => GoodsFile.Open(file, name, CancellationToken.None).Value;

    private static byte[] Wav(TimeSpan length)
    {
        var samples = (int)(16_000 * length.TotalSeconds) * 2;
        var wav = new byte[44 + samples];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + samples);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), 16_000);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), 32_000);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), samples);
        return wav;
    }
}
