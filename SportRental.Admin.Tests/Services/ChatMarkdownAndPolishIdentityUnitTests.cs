using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Chat;
using SportRental.Admin.Services.Identity;
using SportRental.Admin.Services.QrCode;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Tests.Services;

public sealed class ChatMarkdownAndPolishIdentityUnitTests
{
    [Fact]
    public void ChatMarkdownRenderer_BlocksRawHtmlScriptEventHandlers_AndDangerousUriSchemes_WhilePreservingSafeLinks()
    {
        const string untrustedMarkdown = """
            **Podsumowanie:** <script>window.__pwned = 1;</script>
            <img src="x" onerror="alert(1)">
            [Zły JS](javascript:alert(1))
            [Zły JS z apostrofem](javascript:alert('1'))
            [Zły JS z cudzysłowem](javascript:alert("1"))
            <javascript:alert('autolink')>
            [Zły tab JS](java	script:alert(2))
            [Zły VB](vbscript:msgbox(1))
            [Zły Data](data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==)
            [Protocol relative](//evil.example/phish)
            [Bezpieczny katalog](/products)
            [Bezpieczny HTTPS](https://rentspot.pl/regulamin)
            [Kontakt mail](mailto:kontakt@rentspot.pl)
            """;

        var html = ChatMarkdownRenderer.RenderSafeHtml(untrustedMarkdown);

        html.Should().Contain("<strong>Podsumowanie:</strong>");
        html.Should().NotContain("<script", "raw <script> tags must be escaped by DisableHtml()");
        html.Should().NotContain("<img", "raw <img> tags with onerror must not be emitted as HTML elements");
        html.Should().NotContain("href=\"javascript:", "double-quoted javascript: URIs (including single-quote payloads) must be neutralized");
        html.Should().NotContain("href='javascript:", "single-quoted javascript: URIs must be neutralized");
        html.Should().Contain("<a href=\"#\">Zły JS z apostrofem</a>");
        html.Should().Contain("<a href=\"#\">javascript:alert('autolink')</a>");
        html.Should().NotContain("vbscript:", "vbscript: URIs must be neutralized");
        html.Should().NotContain("data:text/html", "data: URIs must be neutralized");
        html.Should().NotContain("href=\"//evil.example/phish\"", "protocol-relative external URLs must be blocked");

        html.Should().Contain("href=\"/products\"");
        html.Should().Contain("href=\"https://rentspot.pl/regulamin\"");
        html.Should().Contain("href=\"mailto:kontakt@rentspot.pl\"");
    }

    [Fact]
    public void PolishIdentityErrorDescriber_ReturnsPolishMessagesForPasswordDuplicateEmailAnd2faErrors()
    {
        var describer = new PolishIdentityErrorDescriber();

        var samples = new[]
        {
            describer.PasswordTooShort(12).Description,
            describer.PasswordRequiresDigit().Description,
            describer.PasswordRequiresLower().Description,
            describer.PasswordRequiresUpper().Description,
            describer.PasswordRequiresNonAlphanumeric().Description,
            describer.DuplicateEmail("jan@rentspot.pl").Description,
            describer.DuplicateUserName("jan@rentspot.pl").Description,
            describer.PasswordMismatch().Description,
            describer.InvalidToken().Description,
            describer.RecoveryCodeRedemptionFailed().Description
        };

        samples.Should().OnlyContain(msg => !string.IsNullOrWhiteSpace(msg));
        samples[0].Should().Contain("12");

        foreach (var msg in samples)
        {
            msg.Should().NotContainEquivalentOf("Passwords must");
            msg.Should().NotContainEquivalentOf("is already taken");
            msg.Should().NotContainEquivalentOf("Incorrect password");
            msg.Should().NotContainEquivalentOf("Invalid token");
        }
    }

    [Fact]
    public async Task QrLabelGenerator_GeneratesCode128BarcodeSheetsWithEmbeddedOutfitFont_AcrossAllSizes()
    {
        var qrGenerator = new SimpleQrCodeGenerator(NullLogger<SimpleQrCodeGenerator>.Instance);
        var barcodeGenerator = new BarcodeGenerator(NullLogger<BarcodeGenerator>.Instance);
        var labelGenerator = new QrLabelGenerator(qrGenerator, barcodeGenerator, NullLogger<QrLabelGenerator>.Instance);

        var products = new (Product Product, int Quantity)[]
        {
            (new Product
            {
                Id = Guid.Parse("11111111-2222-3333-4444-555555555555"),
                Name = "Narty biegowe Śnieżka Żółte ĄĘĆŁŃÓŚŹŻ",
                Sku = "NARTY-SNIEZKA-01"
            }, 25),
            (new Product
            {
                Id = Guid.Parse("66666666-7777-8888-9999-aaaaaaaaaaaa"),
                Name = "Kajak górski Łosoś Dwuosobowy",
                Sku = "KAJAK-LOSOS-02"
            }, 25),
            (new Product
            {
                Id = Guid.Parse("77777777-8888-9999-aaaa-bbbbbbbbbbbb"),
                Name = "Łódź wiosłowa",
                Sku = "ŁÓDŹ-Ó" // Code 128 nie zna polskich liter; taki produkt nie może zatrzymać całego arkusza
            }, 1)
        };

        foreach (var size in new[] { LabelSize.Small, LabelSize.Medium, LabelSize.Large })
        {
            var pdfBytes = await labelGenerator.GenerateBarcodeLabelAsync(products, size);
            pdfBytes.Should().NotBeNull();
            pdfBytes.Length.Should().BeGreaterThan(2_000, $"size {size} should produce a valid multi-label PDF");

            var asciiHeader = Encoding.ASCII.GetString(pdfBytes, 0, Math.Min(pdfBytes.Length, 16));
            asciiHeader.Should().StartWith("%PDF-1.");

            UnpackStreams(pdfBytes).Should().Contain("Outfit", $"size {size} barcode label sheet must embed Outfit font for Linux Polish glyph support");
        }
    }

    /// <summary>Rozpakowuje strumienie PDF, bo opis krojów leży w skompresowanych obiektach.</summary>
    private static string UnpackStreams(byte[] pdf)
    {
        var text = Encoding.Latin1.GetString(pdf);
        var unpacked = new StringBuilder();
        foreach (Match match in Regex.Matches(text, @"/FlateDecode[^>]*>>\r?\nstream\r?\n"))
        {
            using var stream = new ZLibStream(new MemoryStream(pdf[(match.Index + match.Length)..]), CompressionMode.Decompress);
            using var reader = new StreamReader(stream, Encoding.Latin1);
            unpacked.Append(reader.ReadToEnd());
        }

        return unpacked.ToString();
    }
}
