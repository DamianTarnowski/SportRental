using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace SportRental.Admin.Tests.Security;

/// <summary>
/// Strażnik higieny publicznego repozytorium GitHub:
/// 1) brak prawdziwych sekretów, kluczy API i produkcyjnych URL-i Key Vault w śledzonych plikach konfiguracyjnych i źródłowych,
/// 2) 100% spójności wszystkich względnych linków i obrazów w dokumentacji Markdown,
/// 3) integralność i nagłówki PNG zrzutów ekranu w docs/screenshots/,
/// 4) kompletność definicji bezpieczeństwa OpenAPI (Bearer JWT + X-Tenant-Id) w Program.ConfigureSwaggerGen.
/// </summary>
public sealed class PublicRepositoryHygieneAndDocsIntegrityTests
{
    private static readonly byte[] PngMagicHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    public void TrackedConfigurationFiles_ContainZeroSecretsOrLiveKeyVaultUrls()
    {
        var repoRoot = FindSolutionRoot();

        var adminAppSettingsPath = Path.Combine(repoRoot, "SportRental.Admin", "appsettings.json");
        File.Exists(adminAppSettingsPath).Should().BeTrue();

        using var adminJson = JsonDocument.Parse(File.ReadAllText(adminAppSettingsPath));
        var root = adminJson.RootElement;

        if (root.TryGetProperty("KeyVault", out var kv) && kv.TryGetProperty("Url", out var kvUrl))
        {
            kvUrl.GetString().Should().BeNullOrEmpty(
                "public repository appsettings.json must never ship a hardcoded Azure Key Vault URL");
        }

        if (root.TryGetProperty("ConnectionStrings", out var cs))
        {
            foreach (var prop in cs.EnumerateObject())
            {
                var value = prop.Value.GetString() ?? string.Empty;
                value.Should().NotContain("Password=",
                    $"ConnectionStrings:{prop.Name} in tracked appsettings.json must not contain a database password");
                value.Should().NotContain(".postgres.database.azure.com",
                    $"ConnectionStrings:{prop.Name} in tracked appsettings.json must not expose a cloud database hostname");
            }
        }

        var dbToolAppSettingsPath = Path.Combine(repoRoot, "SportRental.DbTool", "appsettings.json");
        File.Exists(dbToolAppSettingsPath).Should().BeTrue();
        var dbToolRaw = File.ReadAllText(dbToolAppSettingsPath);
        dbToolRaw.Should().NotContain("Password=");
        dbToolRaw.Should().NotContain(".postgres.database.azure.com");

        var examplePath = Path.Combine(repoRoot, "appsettings.Development.json.example");
        File.Exists(examplePath).Should().BeTrue();
        var exampleRaw = File.ReadAllText(examplePath);
        exampleRaw.Should().NotContain(".vault.azure.net",
            "example template should keep KeyVault:Url empty or symbolic for local onboarding");
    }

    [Fact]
    public void RepositorySourceAndConfigFiles_ContainZeroLiveApiKeysOrPrivateInfraNames()
    {
        var repoRoot = FindSolutionRoot();
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".razor", ".json", ".toml", ".props", ".targets", ".ps1", ".sh", ".mjs", ".ts", ".md"
        };

        var files = Directory.EnumerateFiles(repoRoot, "*.*", SearchOption.AllDirectories)
            .Where(path => extensions.Contains(Path.GetExtension(path)) && !IsExcludedPath(repoRoot, path))
            .ToList();

        files.Should().HaveCountGreaterThan(400);

        // Wzorce budowane przez konkatenację, aby sam plik testu nie zawierał literalnych prefiksów sekretów.
        var secretAndPrivatePatterns = new (string Name, Regex Pattern)[]
        {
            ("Stripe live secret key", new Regex(string.Concat("sk_", "live_[0-9A-Za-z]{16,}"), RegexOptions.Compiled)),
            ("Stripe live restricted key", new Regex(string.Concat("rk_", "live_[0-9A-Za-z]{16,}"), RegexOptions.Compiled)),
            ("Stripe real test key", new Regex(string.Concat("sk_", "test_51[0-9A-Za-z]{16,}"), RegexOptions.Compiled)),
            ("Stripe real webhook secret", new Regex(string.Concat("whsec", "_[0-9A-Za-z]{24,}"), RegexOptions.Compiled)),
            ("Google API key", new Regex(string.Concat("AIza", "Sy[0-9A-Za-z_-]{25,}"), RegexOptions.Compiled)),
            ("GitHub personal token", new Regex(string.Concat("gh", "p_[0-9A-Za-z]{25,}|github_", "pat_[0-9A-Za-z_]{25,}"), RegexOptions.Compiled)),
            ("Private Key Vault or App Service host", new Regex(string.Concat("srental", "2|zasoby", "Polska|sradmin", "2blob|foundry", "polska|vault", "2127|eduedu\\.postgres"), RegexOptions.IgnoreCase | RegexOptions.Compiled)),
            ("Maintainer personal email", new Regex(string.Concat("hdtdtr", "@gmail\\.com|sportrental\\.kontakt", "@gmail\\.com"), RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        };

        var violations = new List<string>();

        foreach (var file in files)
        {
            var relPath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var text = File.ReadAllText(file);
            foreach (var (name, regex) in secretAndPrivatePatterns)
            {
                var match = regex.Match(text);
                if (match.Success)
                {
                    violations.Add($"{relPath} matched [{name}]");
                }
            }
        }

        violations.Should().BeEmpty(
            "public repository files must contain zero live API keys, private cloud resource names, or personal email addresses");
    }

    [Fact]
    public void AllMarkdownDocumentationFiles_HaveZeroBrokenRelativeLinksOrImages()
    {
        var repoRoot = FindSolutionRoot();
        var mdFiles = Directory.EnumerateFiles(repoRoot, "*.md", SearchOption.AllDirectories)
            .Where(path => !IsExcludedPath(repoRoot, path))
            .Where(path => !Path.GetRelativePath(repoRoot, path).Replace('\\', '/')
                .Equals(".claude/skills/kombajn/SKILL.md", StringComparison.OrdinalIgnoreCase))
            .ToList();

        mdFiles.Should().HaveCountGreaterThanOrEqualTo(35);

        var fencedCodeRegex = new Regex(@"(?s)```.*?```", RegexOptions.Compiled);
        var inlineCodeRegex = new Regex(@"`[^`\r\n]+`", RegexOptions.Compiled);
        var linkRegex = new Regex(
            @"!?\[[^\]]*\]\(([^)]+)\)|<img\s+[^>]*src=[""']([^""']+)[""']|<a\s+[^>]*href=[""']([^""']+)[""']",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        var brokenLinks = new List<string>();
        var checkedCount = 0;

        foreach (var mdFile in mdFiles)
        {
            var raw = File.ReadAllText(mdFile);
            var withoutCode = inlineCodeRegex.Replace(fencedCodeRegex.Replace(raw, string.Empty), string.Empty);
            var baseDir = Path.GetDirectoryName(mdFile)!;
            var relMd = Path.GetRelativePath(repoRoot, mdFile).Replace('\\', '/');

            foreach (Match match in linkRegex.Matches(withoutCode))
            {
                var targetRaw = match.Groups[1].Success
                    ? match.Groups[1].Value
                    : match.Groups[2].Success
                        ? match.Groups[2].Value
                        : match.Groups[3].Value;

                targetRaw = targetRaw.Trim();
                if (string.IsNullOrEmpty(targetRaw) ||
                    targetRaw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    targetRaw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    targetRaw.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
                    targetRaw.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ||
                    targetRaw.StartsWith("#", StringComparison.Ordinal) ||
                    targetRaw.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
                    targetRaw.StartsWith("conversation://", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var pathPart = targetRaw.Split('#', '?')[0].Trim();
                if (string.IsNullOrEmpty(pathPart) || pathPart.StartsWith('<') || pathPart.StartsWith('/'))
                {
                    continue;
                }

                checkedCount++;
                var resolved = Path.GetFullPath(Path.Combine(baseDir, pathPart));
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                {
                    brokenLinks.Add($"{relMd} -> {targetRaw}");
                }
            }
        }

        checkedCount.Should().BeGreaterThanOrEqualTo(80);
        brokenLinks.Should().BeEmpty(
            "every relative link and screenshot reference in repository Markdown documentation must resolve to an existing file");
    }

    [Fact]
    public void ShowcaseScreenshots_ExistAndHaveValidPngHeadersAndNonTrivialSize()
    {
        var repoRoot = FindSolutionRoot();
        var screenshotsDir = Path.Combine(repoRoot, "docs", "screenshots");
        Directory.Exists(screenshotsDir).Should().BeTrue();

        var expectedFiles = new[]
        {
            "01-hero-marketplace-light.png",
            "02-catalog-marketplace-light.png",
            "03-catalog-marketplace-dark.png",
            "04-map-locations-light.png",
            "05-partner-dashboard-light.png",
            "06-partner-dashboard-dark.png",
            "07-heron-calendar-ical-light.png",
            "08-invoices-ksef-fa3-light.png",
            "09-ai-assistant-budgets-light.png",
            "10-mobile-marketplace-dark.png"
        };

        foreach (var fileName in expectedFiles)
        {
            var fullPath = Path.Combine(screenshotsDir, fileName);
            File.Exists(fullPath).Should().BeTrue($"showcase screenshot {fileName} must exist");

            var info = new FileInfo(fullPath);
            info.Length.Should().BeGreaterThan(50_000, $"showcase screenshot {fileName} must be a fully rendered image");

            var header = new byte[PngMagicHeader.Length];
            using var stream = File.OpenRead(fullPath);
            stream.ReadExactly(header);
            header.Should().Equal(PngMagicHeader, $"{fileName} must have a valid PNG magic header");
        }
    }

    [Fact]
    public void SwaggerOpenApiConfiguration_RegistersBearerAndTenantHeaderSecuritySchemes()
    {
        var services = new ServiceCollection();
        services.AddSwaggerGen(Program.ConfigureSwaggerGen);

        using var provider = services.BuildServiceProvider();
        var generatorOptions = provider.GetRequiredService<IOptions<SwaggerGeneratorOptions>>().Value;

        generatorOptions.SwaggerDocs.Should().ContainKey("v1");
        var doc = generatorOptions.SwaggerDocs["v1"];
        doc.Title.Should().Contain("SportRental");
        doc.Description.Should().Contain("KSeF FA(3)");

        generatorOptions.SecuritySchemes.Should().ContainKey("Bearer");
        generatorOptions.SecuritySchemes["Bearer"].Type.Should().Be(SecuritySchemeType.Http);
        generatorOptions.SecuritySchemes["Bearer"].Scheme.Should().Be("bearer");

        generatorOptions.SecuritySchemes.Should().ContainKey("TenantId");
        generatorOptions.SecuritySchemes["TenantId"].Name.Should().Be("X-Tenant-Id");
        generatorOptions.SecuritySchemes["TenantId"].In.Should().Be(ParameterLocation.Header);

        generatorOptions.SecurityRequirements.Should().NotBeEmpty();
    }

    private static bool IsExcludedPath(string repoRoot, string fullPath)
    {
        var rel = Path.GetRelativePath(repoRoot, fullPath).Replace('\\', '/');
        if (rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith("admin/", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith("client/", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith("publish/", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith("DbQuery/", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith("TempHasher/", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith("_DEPRECATED_", StringComparison.OrdinalIgnoreCase) ||
            rel.StartsWith("Sport Rental old project/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
            || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
            || rel.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase)
            || rel.Contains("/wwwroot/lib/", StringComparison.OrdinalIgnoreCase)
            || rel.Contains("/App_Data/", StringComparison.OrdinalIgnoreCase)
            || rel.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase);
    }

    private static string FindSolutionRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "SportRentalHybrid.sln")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Nie znaleziono katalogu rozwiązania SportRentalHybrid.sln.");
    }
}
