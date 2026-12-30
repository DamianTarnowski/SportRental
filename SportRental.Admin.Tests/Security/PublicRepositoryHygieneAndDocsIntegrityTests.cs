using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using SportRental.Admin.Services.Dashboard;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Invoices;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace SportRental.Admin.Tests.Security;

/// <summary>
/// Strażnik higieny publicznego repozytorium, zgodności ze schemą Ministerstwa Finansów KSeF FA(3) 1-0E
/// oraz spójności metryk finansowych:
/// 1) brak prawdziwych sekretów, kluczy API, prywatnych nazw infrastruktury i prywatnych adresów e-mail,
/// 2) 100% spójności linków i obrazów w dokumentacji Markdown oraz integralność PNG w docs/screenshots/,
/// 3) poprawność metadanych bezpieczeństwa OpenAPI (CookieAuth + Bearer wyłącznie na [Authorize], X-Tenant-Id jako nagłówek),
/// 4) walidacja XSD generowanego XML KSeF FA(3) 1-0E (B2B, B2C BrakID, stawki 23%, 8%, zw) względem oficjalnych schematów MF,
/// 5) spójność rozliczania zaliczek między dniami w DashboardMetricsService oraz 15-minutowej blokady konta Identity.
/// </summary>
public sealed class PublicRepositoryHygieneAndDocsIntegrityTests
{
    private static readonly byte[] PngMagicHeader = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    // Skróty SHA-256 ("sr-public-hygiene-v1:" + lowercase token) prywatnych identyfikatorów zasobów i prefiksów e-mail:
    // weryfikują brak wycieków bez ujawniania jakichkolwiek prywatnych nazw w publicznym kodzie testu.
    private static readonly HashSet<string> BlockedPrivateTokenDigests = new(StringComparer.Ordinal)
    {
        "40390f4a8ced0c349049b9a3fcd81ab1f18514376e652d94be830cc52f68f77c",
        "b27103c06401d8d23349c24e721d59ecf1648510bd64e66d5a92fd97489dba89",
        "cde5c17bf67f3a95c300e1fdae64beca243d6e90279ea0e675d93305dd5218d1",
        "1e4bbb2c5ff236335f43cb6729fa4b2bbb1b1eb50785e8e74d16d76d23a08773",
        "b252819e0dc32b51882c2c794038cfada729b96433dabc59eefad1f30e3fd368",
        "e3453b04508db3a454f23873d4bfcf0ccdb680133138e734711708b7ed0d2bc2",
        "e3e96d24d6781ff851c0cf9afcceb105ba4686f553237fe2411e455adc677c2c",
        "8dcb1d72a74c3a4db22f968a2ef59c6860186ed154d3da5b2d6c7a3ed464ab84",
        "b819601cbcdc1460ea0f75cd4513df36a3d080a067ecf92da8c98d5ecc72445a",
        "8fe249a1183e9b7c0c6cb86c58868c01626960eced8b0d52fb332121135f1c2a",
        "59ddbff2fb9a5ce0dd7c5dc7fe81d5f58b83828e7f4faa65a54fcf7b79605ab0",
        "a0a6a26b8b96c3f8271dbe092f1b88872ede8d93403a50c61c51e26337af8849",
        "3ef9859e7be3c450fd1acef270499b7fc39d09356eac17631904870a0a5b65e4",
        "600a3b9ba5b0f8bf9767213ab3abcbd964301e2861aab8d969ce0ee94cd23e58",
        "a3f2eccd0941c403305fcd1b139e2092d992d3696f1ec28d868de8d241396911",
        "b8b3496433f733d8259dc5d1ad63b98b7077226c87256008fe9dd6437ad1b014",
        "2752585de52437ca4ed5f84b29ee68461409ad84853df184ec004bb3c38f3c12",
        "e0fb5cc7e251508d8b992f40c1923d35f47139aa234b47a77537914b7b7816cf",
    };

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".woff", ".woff2", ".ttf", ".otf", ".eot",
        ".pdf", ".zip", ".nupkg", ".snupkg", ".dll", ".exe", ".pdb"
    };

    [Fact]
    public void TrackedConfigurationFiles_ContainZeroSecretsOrLiveKeyVaultUrls()
    {
        var repoRoot = FindSolutionRoot();

        var gitignorePath = Path.Combine(repoRoot, ".gitignore");
        File.Exists(gitignorePath).Should().BeTrue();
        File.ReadAllText(gitignorePath).Should().Contain("appsettings.Development.json",
            ".gitignore must protect local appsettings.Development.json files from accidental commits");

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
        dbToolRaw.Should().NotContain("PROD_DB");

        var examplePath = Path.Combine(repoRoot, "appsettings.Development.json.example");
        File.Exists(examplePath).Should().BeTrue();
        var exampleRaw = File.ReadAllText(examplePath);
        exampleRaw.Should().NotContain(".vault.azure.net",
            "example template should keep KeyVault:Url empty for local onboarding");
    }

    [Fact]
    public void RepositorySourceAndConfigFiles_ContainZeroLiveApiKeysOrPrivateInfraNames()
    {
        var repoRoot = FindSolutionRoot();
        var files = EnumerateTrackedOrBundledFiles(repoRoot)
            .Where(path => !BinaryExtensions.Contains(Path.GetExtension(path)))
            .ToList();

        files.Should().HaveCountGreaterThan(500);

        // Wyłącznie ogólne wzorce strukturalne kluczy i ścieżek — bez żadnych prywatnych nazw w kodzie testu.
        var secretAndPrivatePatterns = new (string Name, Regex Pattern)[]
        {
            ("Stripe live secret key", new Regex(@"sk_live_[0-9A-Za-z]{16,}", RegexOptions.Compiled)),
            ("Stripe live restricted key", new Regex(@"rk_live_[0-9A-Za-z]{16,}", RegexOptions.Compiled)),
            ("Stripe real test key", new Regex(@"sk_test_51[0-9A-Za-z]{16,}", RegexOptions.Compiled)),
            ("Stripe real webhook secret", new Regex(@"whsec_[0-9A-Za-z]{24,}", RegexOptions.Compiled)),
            ("OpenAI API or project key", new Regex(@"\bsk-(?:proj-)?[0-9A-Za-z_-]{24,}", RegexOptions.Compiled)),
            ("Google API or OAuth secret", new Regex(@"AIzaSy[0-9A-Za-z_-]{25,}|GOCSPX-[0-9A-Za-z_-]{20,}", RegexOptions.Compiled)),
            ("GitHub personal token", new Regex(@"ghp_[0-9A-Za-z]{25,}|github_pat_[0-9A-Za-z_]{25,}", RegexOptions.Compiled)),
            ("PEM private key", new Regex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled)),
            ("Azure Storage AccountKey or SAS", new Regex(@"AccountKey=[A-Za-z0-9+/]{32,}=|[?&]sig=[A-Za-z0-9%+/]{24,}", RegexOptions.Compiled)),
            ("Remote PostgreSQL password in connection string", new Regex(@"Host=(?!localhost\b|127\.0\.0\.1\b|<|\$)[^;\r\n""']+;\s*(?:Port=\d+;\s*)?(?:Database=[^;\r\n""']+;\s*)?(?:Username=[^;\r\n""']+;\s*)?Password=(?!<|\$|postgres\b|your[_-]|changeme\b)[^;\s""']{6,}", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
            ("Private Linux lab path or LAN IP", new Regex(@"/mnt/(?:nvme|ssd|dane)\b|\b192\.168\.18\.\d+\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)),
        };

        var compoundTokenRegex = new Regex(@"[a-z0-9][a-z0-9._-]{2,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var simpleWordRegex = new Regex(@"[a-z0-9]{4,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var violations = new List<string>();

        foreach (var file in files)
        {
            var relPath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var text = File.ReadAllText(file);
            foreach (var (name, regex) in secretAndPrivatePatterns)
            {
                if (regex.IsMatch(text))
                {
                    violations.Add($"{relPath} matched [{name}]");
                }
            }

            foreach (Match m in compoundTokenRegex.Matches(text))
            {
                if (MatchesBlockedDigest(m.Value))
                {
                    violations.Add($"{relPath} matched blocked private identifier digest");
                    break;
                }
            }

            foreach (Match m in simpleWordRegex.Matches(text))
            {
                if (MatchesBlockedDigest(m.Value))
                {
                    violations.Add($"{relPath} matched blocked private token digest");
                    break;
                }
            }
        }

        violations.Should().BeEmpty(
            "public repository files must contain zero live API keys, private cloud/lab resource names, or personal email addresses");
    }

    private static bool MatchesBlockedDigest(string token)
    {
        var bytes = Encoding.UTF8.GetBytes("sr-public-hygiene-v1:" + token.ToLowerInvariant());
        var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return BlockedPrivateTokenDigests.Contains(digest);
    }

    [Fact]
    public void AllMarkdownDocumentationFiles_HaveZeroBrokenRelativeLinksOrImages()
    {
        var repoRoot = FindSolutionRoot();
        var mdFiles = EnumerateTrackedOrBundledFiles(repoRoot)
            .Where(path => Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase))
            .ToList();

        mdFiles.Should().HaveCountGreaterThanOrEqualTo(35);

        var fencedBacktickRegex = new Regex(@"(?s)```.*?```", RegexOptions.Compiled);
        var fencedTildeRegex = new Regex(@"(?s)~~~.*?~~~", RegexOptions.Compiled);
        var inlineCodeRegex = new Regex(@"`[^`\r\n]+`", RegexOptions.Compiled);
        var linkRegex = new Regex(
            @"!?\[[^\]]*\]\(([^)]+)\)|<img\s+[^>]*src=[""']([^""']+)[""']|<a\s+[^>]*href=[""']([^""']+)[""']|(?m)^\[[^\]]+\]:\s*(\S+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        var brokenLinks = new List<string>();
        var checkedCount = 0;

        foreach (var mdFile in mdFiles)
        {
            var raw = File.ReadAllText(mdFile);
            var stripped = inlineCodeRegex.Replace(
                fencedTildeRegex.Replace(
                    fencedBacktickRegex.Replace(raw, string.Empty),
                    string.Empty),
                string.Empty);

            var baseDir = Path.GetDirectoryName(mdFile)!;
            var relMd = Path.GetRelativePath(repoRoot, mdFile).Replace('\\', '/');

            foreach (Match match in linkRegex.Matches(stripped))
            {
                var targetRaw = match.Groups[1].Success
                    ? match.Groups[1].Value
                    : match.Groups[2].Success
                        ? match.Groups[2].Value
                        : match.Groups[3].Success
                            ? match.Groups[3].Value
                            : match.Groups[4].Value;

                targetRaw = targetRaw.Trim();
                if (targetRaw.Contains(' ') && targetRaw.Contains('"'))
                {
                    targetRaw = targetRaw.Split(' ')[0].Trim();
                }

                if (string.IsNullOrEmpty(targetRaw) ||
                    targetRaw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    targetRaw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                    targetRaw.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ||
                    targetRaw.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ||
                    targetRaw.StartsWith("#", StringComparison.Ordinal) ||
                    targetRaw.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
                    targetRaw.StartsWith("conversation://", StringComparison.OrdinalIgnoreCase) ||
                    targetRaw.StartsWith("sidecar://", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var pathPart = Uri.UnescapeDataString(targetRaw.Split('#', '?')[0].Trim());
                if (string.IsNullOrEmpty(pathPart) || pathPart.StartsWith('<'))
                {
                    continue;
                }

                checkedCount++;
                var resolved = pathPart.StartsWith('/')
                    ? Path.GetFullPath(Path.Combine(repoRoot, pathPart.TrimStart('/')))
                    : Path.GetFullPath(Path.Combine(baseDir, pathPart));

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
            "10-mobile-marketplace-dark.png",
            "11-product-availability.png",
            "12-partner-landing.png",
            "13-mobile-search-dark.png"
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
        var swaggerGenOptions = new SwaggerGenOptions();
        Program.ConfigureSwaggerGen(swaggerGenOptions);

        var generatorOptions = swaggerGenOptions.SwaggerGeneratorOptions;
        generatorOptions.SwaggerDocs.Should().ContainKey("v1");
        generatorOptions.SwaggerDocs["v1"].Title.Should().Contain("SportRental");
        generatorOptions.SwaggerDocs["v1"].Description.Should().Contain("KSeF FA(3)");

        generatorOptions.SecuritySchemes.Should().ContainKey("CookieAuth");
        generatorOptions.SecuritySchemes["CookieAuth"].In.Should().Be(ParameterLocation.Cookie);
        generatorOptions.SecuritySchemes["CookieAuth"].Name.Should().Be("__Host-sr_access_token");

        generatorOptions.SecuritySchemes.Should().ContainKey("Bearer");
        generatorOptions.SecuritySchemes["Bearer"].Type.Should().Be(SecuritySchemeType.Http);
        generatorOptions.SecuritySchemes["Bearer"].Scheme.Should().Be("bearer");

        // Endpointy [AllowAnonymous] nie mogą otrzymywać globalnego wymogu autoryzacji.
        generatorOptions.SecurityRequirements.Should().BeEmpty();

        var filter = new Program.SwaggerEndpointMetadataFilter();
        var anonApiDesc = new ApiDescription
        {
            ActionDescriptor = new ActionDescriptor { EndpointMetadata = [new AllowAnonymousAttribute(), new AuthorizeAttribute()] }
        };
        var anonOp = new OpenApiOperation();
        filter.Apply(anonOp, new OperationFilterContext(anonApiDesc, null!, new SchemaRepository(), typeof(Program).GetMethod(nameof(Program.ConfigureSwaggerGen))!));
        anonOp.Security.Should().BeNullOrEmpty();
        anonOp.Parameters.Should().ContainSingle(p => p.Name == "X-Tenant-Id" && p.In == ParameterLocation.Header && !p.Required);

        var protectedApiDesc = new ApiDescription
        {
            ActionDescriptor = new ActionDescriptor { EndpointMetadata = [new AuthorizeAttribute()] }
        };
        var protectedOp = new OpenApiOperation();
        filter.Apply(protectedOp, new OperationFilterContext(protectedApiDesc, null!, new SchemaRepository(), typeof(Program).GetMethod(nameof(Program.ConfigureSwaggerGen))!));
        protectedOp.Security.Should().HaveCount(2);
    }

    [Fact]
    public async Task KsefInvoiceExportService_GeneratesXmlValidAgainstOfficialMinistryOfFinanceFa3Xsd_AcrossB2bB2cAndExemptRates()
    {
        var repoRoot = FindSolutionRoot();
        var xsdDir = Path.Combine(repoRoot, "SportRental.Admin.Tests", "Schemas", "KSeF");
        Directory.Exists(xsdDir).Should().BeTrue();

        var schemaSet = new XmlSchemaSet { XmlResolver = null };
        foreach (var file in new[] { "KodyKrajow_v10-0E.xsd", "ElementarneTypyDanych_v10-0E.xsd", "StrukturyDanych_v10-0E.xsd", "fa3-schemat.xsd" })
        {
            using var reader = XmlReader.Create(Path.Combine(xsdDir, file));
            var schema = XmlSchema.Read(reader, null)!;
            schemaSet.Add(schema);
        }
        schemaSet.Compile();

        var dbName = $"ksef-xsd-{Guid.NewGuid():N}";
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        var factory = new TestInMemoryDbContextFactory(options);
        var tenantId = Guid.NewGuid();
        var b2bInvoiceId = Guid.NewGuid();
        var b2cInvoiceId = Guid.NewGuid();
        var exemptInvoiceId = Guid.NewGuid();

        await using (var db = await factory.CreateDbContextAsync())
        {
            db.RequireTenant(tenantId);
            var customerB2b = new Customer
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                FullName = "Marek Zieliński",
                CompanyName = "NordicTech Event Sp. z o.o.",
                Nip = "5842741900",
                Address = "ul. Grunwaldzka 102, 80-244 Gdańsk",
                Email = "marek@nordictech.example"
            };
            var customerB2c = new Customer
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                FullName = "Karolina Wiśniewska",
                Address = "ul. Świętojańska 45, 81-391 Gdynia",
                Email = "karolina@example.test"
            };
            var product = new Product
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = "Deska SUP Starboard Touring 12'6\"",
                Category = "SUP",
                Sku = "SUP-01",
                DailyPrice = 140m,
                AvailableQuantity = 5
            };
            var rentalB2b = new Rental
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                CustomerId = customerB2b.Id,
                StartDateUtc = new DateTime(2026, 11, 16, 9, 0, 0, DateTimeKind.Utc),
                EndDateUtc = new DateTime(2026, 11, 18, 17, 0, 0, DateTimeKind.Utc),
                TotalAmount = 1230.00m,
                PaidAmount = 1230.00m,
                PaidAtUtc = new DateTime(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc),
                PaymentStatus = "Paid",
                Status = RentalStatus.Active,
                Items =
                [
                    new RentalItem { Id = Guid.NewGuid(), ProductId = product.Id, Quantity = 3, PricePerDay = 410m, Subtotal = 1230m }
                ]
            };
            var rentalB2c = new Rental
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                CustomerId = customerB2c.Id,
                StartDateUtc = new DateTime(2026, 11, 18, 9, 0, 0, DateTimeKind.Utc),
                EndDateUtc = new DateTime(2026, 11, 19, 17, 0, 0, DateTimeKind.Utc),
                TotalAmount = 216.00m,
                Status = RentalStatus.Confirmed
            };

            db.Tenants.Add(new Tenant { Id = tenantId, Name = "Baltic Surf & Kite Hel" });
            db.CompanyInfos.Add(new CompanyInfo
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = "Baltic Surf & Kite Hel Sp. z o.o.",
                NIP = "5871700915",
                Address = "ul. Kaperska 14",
                PostalCode = "84-150",
                City = "Hel"
            });
            db.Products.Add(product);
            db.Customers.AddRange(customerB2b, customerB2c);
            db.Rentals.AddRange(rentalB2b, rentalB2c);
            db.Invoices.AddRange(
                new Invoice
                {
                    Id = b2bInvoiceId,
                    TenantId = tenantId,
                    RentalId = rentalB2b.Id,
                    CustomerId = customerB2b.Id,
                    Number = "FV/2026/0001",
                    IssuedAtUtc = new DateTime(2026, 11, 18, 10, 15, 0, DateTimeKind.Utc),
                    DueAtUtc = new DateTime(2026, 12, 2, 10, 15, 0, DateTimeKind.Utc),
                    NetAmount = 1000.00m,
                    VatAmount = 230.00m,
                    GrossAmount = 1230.00m,
                    VatRate = "23%",
                    Status = InvoiceStatus.Paid,
                    BuyerFullName = customerB2b.FullName,
                    BuyerCompanyName = customerB2b.CompanyName,
                    BuyerNip = customerB2b.Nip,
                    BuyerAddress = customerB2b.Address
                },
                new Invoice
                {
                    Id = b2cInvoiceId,
                    TenantId = tenantId,
                    RentalId = rentalB2c.Id,
                    CustomerId = customerB2c.Id,
                    Number = "FV/2026/0002",
                    IssuedAtUtc = new DateTime(2026, 11, 18, 11, 0, 0, DateTimeKind.Utc),
                    DueAtUtc = new DateTime(2026, 11, 25, 11, 0, 0, DateTimeKind.Utc),
                    NetAmount = 200.00m,
                    VatAmount = 16.00m,
                    GrossAmount = 216.00m,
                    VatRate = "8%",
                    Status = InvoiceStatus.Issued,
                    BuyerFullName = customerB2c.FullName,
                    BuyerAddress = customerB2c.Address
                },
                new Invoice
                {
                    Id = exemptInvoiceId,
                    TenantId = tenantId,
                    RentalId = rentalB2c.Id,
                    CustomerId = customerB2c.Id,
                    Number = "FV/2026/0003",
                    IssuedAtUtc = new DateTime(2026, 11, 18, 11, 30, 0, DateTimeKind.Utc),
                    DueAtUtc = new DateTime(2026, 11, 25, 11, 30, 0, DateTimeKind.Utc),
                    NetAmount = 150.00m,
                    VatAmount = 0.00m,
                    GrossAmount = 150.00m,
                    VatRate = "zw",
                    Status = InvoiceStatus.Paid,
                    BuyerFullName = "Klient bez adresu"
                });

            await db.SaveChangesAsync();
        }

        var exporter = new KsefInvoiceExportService(factory);
        XDocument? validSample = null;
        foreach (var invoiceId in new[] { b2bInvoiceId, b2cInvoiceId, exemptInvoiceId })
        {
            var (xmlBytes, _, invoiceNumber) = await exporter.GenerateKsefFa3XmlAsync(invoiceId, tenantId);
            var xmlDoc = XDocument.Parse(Encoding.UTF8.GetString(xmlBytes));
            validSample ??= new XDocument(xmlDoc);
            var schemaErrors = new List<string>();
            xmlDoc.Validate(schemaSet, (_, e) => schemaErrors.Add($"{invoiceNumber} [{e.Severity}]: {e.Message}"));
            schemaErrors.Should().BeEmpty($"invoice {invoiceNumber} must pass strict MF KSeF FA(3) 1-0E XSD validation");
        }

        // Kontrola negatywna: uszkodzenie wymaganego pola KodWaluty musi zostać odrzucone przez oficjalne XSD MF.
        validSample.Should().NotBeNull();
        var currencyEl = validSample!.Descendants().First(e => e.Name.LocalName == "KodWaluty");
        currencyEl.Value = "INVALID_CURRENCY";
        var negativeErrors = new List<string>();
        validSample.Validate(schemaSet, (_, e) => negativeErrors.Add(e.Message));
        negativeErrors.Should().NotBeEmpty("official MF KSeF FA(3) XSD validator must actively reject malformed elements");
    }

    [Fact]
    public async Task DashboardMetricsService_SplitsCrossDayDepositsIdenticallyToPaymentsView_AndLockoutPolicyMatchesAsvs()
    {
        var dbName = $"dash-split-{Guid.NewGuid():N}";
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        var factory = new TestInMemoryDbContextFactory(options);
        var tenantId = Guid.NewGuid();
        var todayLocal = PolishTimeZone.Today;
        var todayStartUtc = PolishTimeZone.ToUtc(todayLocal);
        var tomorrowStartUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(1));
        var monthStartLocal = new DateTime(todayLocal.Year, todayLocal.Month, 1);
        var monthStartUtc = PolishTimeZone.ToUtc(monthStartLocal);
        var nextMonthStartUtc = PolishTimeZone.ToUtc(monthStartLocal.AddMonths(1));
        var todayNoonUtc = PolishTimeZone.ToUtc(todayLocal.AddHours(12));
        var yesterdayNoonUtc = PolishTimeZone.ToUtc(todayLocal.AddDays(-1).AddHours(12));

        Rental[] seededRentals;
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.RequireTenant(tenantId);
            var customerId = Guid.NewGuid();
            db.Tenants.Add(new Tenant { Id = tenantId, Name = "Hel Surf" });
            db.Customers.Add(new Customer { Id = customerId, TenantId = tenantId, FullName = "Jan Testowy" });

            seededRentals =
            [
                // 1) Zaliczka 400 zł wczoraj + dopłata 840 zł dzisiaj -> dziś 840 zł
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = yesterdayNoonUtc,
                    EndDateUtc = todayNoonUtc.AddDays(1),
                    TotalAmount = 1240m,
                    DepositAmount = 400m,
                    PaidAmount = 1240m,
                    DepositPaidAtUtc = yesterdayNoonUtc,
                    PaidAtUtc = todayNoonUtc,
                    PaymentStatus = "Paid",
                    Status = RentalStatus.Active
                },
                // 2) Anulowana rezerwacja z PaidAmount > 0 -> 0 zł w obu widokach
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = todayNoonUtc,
                    EndDateUtc = todayNoonUtc.AddDays(1),
                    TotalAmount = 300m,
                    PaidAmount = 300m,
                    PaidAtUtc = todayNoonUtc,
                    PaymentStatus = "Paid",
                    Status = RentalStatus.Cancelled
                },
                // 3) Nadpłata PaidAmount (550 zł) ponad TotalAmount (500 zł) -> ograniczona do 500 zł
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = todayNoonUtc,
                    EndDateUtc = todayNoonUtc.AddDays(1),
                    TotalAmount = 500m,
                    PaidAmount = 550m,
                    PaidAtUtc = todayNoonUtc,
                    PaymentStatus = "Paid",
                    Status = RentalStatus.Completed
                },
                // 4) DepositRefunded bez ReturnDepositRefund i bez PaidAtUtc -> 0 zł
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = todayNoonUtc,
                    EndDateUtc = todayNoonUtc.AddDays(1),
                    TotalAmount = 600m,
                    DepositAmount = 200m,
                    PaidAmount = 200m,
                    DepositPaidAtUtc = todayNoonUtc,
                    PaymentStatus = "DepositRefunded",
                    Status = RentalStatus.Completed
                },
                // 5) Pojedyncza pełna płatność dzisiaj (320 zł) -> 320 zł
                new Rental
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    CustomerId = customerId,
                    StartDateUtc = todayNoonUtc,
                    EndDateUtc = todayNoonUtc.AddDays(1),
                    TotalAmount = 320m,
                    PaidAmount = 320m,
                    PaidAtUtc = todayNoonUtc,
                    PaymentStatus = "Paid",
                    Status = RentalStatus.Active
                }
            ];

            db.Rentals.AddRange(seededRentals);
            await db.SaveChangesAsync();
        }

        var metricsService = new DashboardMetricsService(factory);
        var metrics = await metricsService.GetAsync(tenantId);

        var expectedToday = seededRentals.Sum(r =>
            RentalGuards.GetCollectedInUtcWindow(r, todayStartUtc, tomorrowStartUtc));
        var expectedMonth = seededRentals.Sum(r =>
            RentalGuards.GetCollectedInUtcWindow(r, monthStartUtc, nextMonthStartUtc));

        // 840 + 0 + 500 + 0 + 320 = 1660 zł dzisiaj, 100% zgodne ze wspólną funkcją RentalGuards używaną w Payments.razor.
        expectedToday.Should().Be(1660m);
        metrics.PaidTodayAmount.Should().Be(expectedToday);
        metrics.MonthRevenue.Should().Be(expectedMonth);

        // Rzeczywiste wywołanie Program.ConfigureIdentityOptions przez kontener DI (ASVS L2: 5 prób -> 15 min blokady, min. 12 znaków).
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIdentityCore<ApplicationUser>(Program.ConfigureIdentityOptions);
        await using var sp = services.BuildServiceProvider();
        var identityOpts = sp.GetRequiredService<IOptions<IdentityOptions>>().Value;

        identityOpts.Lockout.MaxFailedAccessAttempts.Should().Be(5);
        identityOpts.Lockout.DefaultLockoutTimeSpan.Should().Be(TimeSpan.FromMinutes(15));
        identityOpts.Lockout.AllowedForNewUsers.Should().BeTrue();
        identityOpts.Password.RequiredLength.Should().Be(12);
    }

    private sealed class TestInMemoryDbContextFactory(DbContextOptions<ApplicationDbContext> options) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() => new(options);

        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private static IEnumerable<string> EnumerateTrackedOrBundledFiles(string repoRoot)
    {
        var gitDir = Path.Combine(repoRoot, ".git");
        if (Directory.Exists(gitDir) || File.Exists(gitDir))
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "git",
                Arguments = "ls-files",
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });

            if (proc is not null)
            {
                var stdout = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(10_000);
                if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
                {
                    return stdout
                        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                        .Select(rel => Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar)))
                        .Where(File.Exists)
                        .Where(path => !IsExcludedPath(repoRoot, path, isGitTracked: true))
                        .ToList();
                }
            }
        }

        return Directory.EnumerateFiles(repoRoot, "*", SearchOption.AllDirectories)
            .Where(path => !IsExcludedPath(repoRoot, path, isGitTracked: false))
            .ToList();
    }

    private static bool IsExcludedPath(string repoRoot, string fullPath, bool isGitTracked)
    {
        var rel = Path.GetRelativePath(repoRoot, fullPath).Replace('\\', '/');
        var fileName = Path.GetFileName(rel);

        if (!isGitTracked)
        {
            // Wyłącznie w trybie bez .git (np. lokalny rozpakowany katalog): pomijamy nieśledzone pliki developerskie.
            // Jeśli jakikolwiek plik appsettings.*.json zostanie omyłkowo dodany do Gita (isGitTracked == true), ZOSTANIE przeskanowany!
            if (fileName.Equals("appsettings.Development.json", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("appsettings.Test.json", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("test-data.json", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("secrets.", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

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
            || rel.Contains("/playwright-report/", StringComparison.OrdinalIgnoreCase)
            || rel.Contains("/test-results/", StringComparison.OrdinalIgnoreCase)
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
