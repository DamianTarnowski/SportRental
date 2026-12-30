using System.Text.RegularExpressions;
using AwesomeAssertions;

namespace SportRental.Client.Tests.Services;

public sealed class ProductCatalogSourceTests
{
    [Fact]
    public void ProductImages_ExposeKnownFallbackBeforeUsingPlaceholder()
    {
        var repoRoot = FindSolutionRoot();
        var clientRoot = Path.Combine(repoRoot, "SportRental.Client");
        var adminRoot = Path.Combine(repoRoot, "SportRental.Admin");
        var browserFetchJs = File.ReadAllText(Path.Combine(adminRoot, "wwwroot", "js", "browser-fetch.js"));
        var appShell = File.ReadAllText(Path.Combine(adminRoot, "Components", "App.razor"));

        appShell.Should().Contain("/js/browser-fetch.js");
        browserFetchJs.Should().Contain("img.dataset.fallbackSrc");
        browserFetchJs.Should().Contain("img.dataset.fallbackAttempted");
        browserFetchJs.Should().Contain("img.removeAttribute('srcset')");
        browserFetchJs.IndexOf("img.src = fallback", StringComparison.Ordinal).Should().BeLessThan(
            browserFetchJs.IndexOf("data:image/svg+xml", StringComparison.Ordinal));

        var presentationFiles = new[]
        {
            Path.Combine(clientRoot, "Pages", "Products.razor"),
            Path.Combine(clientRoot, "Pages", "ProductDetails.razor"),
            Path.Combine(clientRoot, "Components", "ProductDetailsDialog.razor"),
            Path.Combine(clientRoot, "Components", "ProductAlternatives.razor")
        };
        var productImages = presentationFiles
            .SelectMany(path => Regex.Matches(
                    File.ReadAllText(path),
                    "<img\\b[^>]*onerror=\"srImg\\(this\\)\"[^>]*>",
                    RegexOptions.Singleline | RegexOptions.CultureInvariant)
                .Select(match => $"{Path.GetFileName(path)}: {match.Value}"))
            .ToList();

        productImages.Should().NotBeEmpty();
        productImages.Should().OnlyContain(markup => markup.Contains(
            "data-fallback-src=",
            StringComparison.Ordinal));
    }

    [Fact]
    public void ProductCatalog_AvoidsNestedInteractiveCardsAndLowContrastCoralActions()
    {
        var clientRoot = Path.Combine(FindSolutionRoot(), "SportRental.Client");
        var products = File.ReadAllText(Path.Combine(clientRoot, "Pages", "Products.razor"));
        var css = File.ReadAllText(Path.Combine(clientRoot, "wwwroot", "css", "products.css"));

        products.Should().Contain("<article class=\"product-card\" @key=\"product.Id\">");
        products.Should().Contain("<article class=\"product-mobile-card\" @key=\"product.Id\">");
        products.Should().NotContain("<div class=\"product-card\"\n                     role=");
        products.Should().NotContain("<div class=\"product-mobile-card\"\n                         role=");
        products.Should().Contain("class=\"product-mobile-details-btn\"");
        products.Should().Contain("class=\"product-mobile-card-image\"");
        products.Should().Contain("class=\"product-mobile-card-actions\"");
        products.Should().NotContain("class=\"product-mobile-image\"");
        products.Should().NotContain("class=\"product-mobile-actions\"");

        css.Should().Contain(".product-card:focus-within .product-card-actions-overlay");
        css.Should().Contain(".product-mobile-card-actions");
        css.Should().NotContain(".product-mobile-actions {");
        css.Should().Contain("background: #C83645;");
        css.Should().NotContain("background: #F96167;");
        css.Should().NotContain("linear-gradient(135deg, #F96167");
    }

    private static string FindSolutionRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "SportRentalHybrid.sln")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("Nie znaleziono katalogu rozwiązania SportRentalHybrid.sln.");
    }
}
