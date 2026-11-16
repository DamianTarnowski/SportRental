using System.Text.RegularExpressions;
using FluentAssertions;

namespace SportRental.Admin.Tests.Components;

public sealed class DesignSystemRegressionTests
{
    [Fact]
    public void SourceFiles_ContainZeroLegacyIndigoPurpleGradients()
    {
        var repoRoot = FindSolutionRoot();
        var projectRoots = new[]
        {
            Path.Combine(repoRoot, "SportRental.Admin"),
            Path.Combine(repoRoot, "SportRental.Client"),
            Path.Combine(repoRoot, "SportRental.Shared")
        };

        foreach (var root in projectRoots)
        {
            Directory.Exists(root).Should().BeTrue($"expected UI source root '{root}' to exist");
        }

        var scannedFiles = projectRoots
            .SelectMany(EnumerateUiSourceFiles)
            .ToList();
        scannedFiles.Should().NotBeEmpty("regression scan must inspect real UI source files");

        var legacyHexPattern = new Regex(
            "#(?:667eea|764ba2)\\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        var violations = scannedFiles
            .SelectMany(path => File.ReadLines(path)
                .Select((line, idx) => new { Path = path, Line = idx + 1, Text = line }))
            .Where(entry => legacyHexPattern.IsMatch(entry.Text))
            .Select(entry => $"{Path.GetRelativePath(repoRoot, entry.Path)}:{entry.Line}: {entry.Text.Trim()}")
            .ToList();

        violations.Should().BeEmpty(
            "RentSpot Coral Energy Design System v2 replaced all legacy #667eea/#764ba2 gradients across Admin, Client, and Shared");
    }

    [Fact]
    public void RazorDialogs_UseIMudDialogInstanceInterfaceExclusively()
    {
        var repoRoot = FindSolutionRoot();
        var projectRoots = new[]
        {
            Path.Combine(repoRoot, "SportRental.Admin"),
            Path.Combine(repoRoot, "SportRental.Client"),
            Path.Combine(repoRoot, "SportRental.Shared")
        };

        foreach (var root in projectRoots)
        {
            Directory.Exists(root).Should().BeTrue($"expected Razor root '{root}' to exist");
        }

        var razorFiles = projectRoots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.razor", SearchOption.AllDirectories))
            .Where(path => !IsExcludedBuildOrVendorPath(path))
            .ToList();
        razorFiles.Should().NotBeEmpty("regression scan must inspect real .razor components");

        var forbiddenCascadePattern = new Regex(
            "\\[CascadingParameter[^\\]]*\\]\\s*(?:public|private|protected|internal)?\\s*(?:MudBlazor\\.)?(?:MudDialogInstance|IDialogReference)\\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        var violations = razorFiles
            .SelectMany(path => File.ReadLines(path)
                .Select((line, idx) => new { Path = path, Line = idx + 1, Text = line }))
            .Where(entry => forbiddenCascadePattern.IsMatch(entry.Text))
            .Select(entry => $"{Path.GetRelativePath(repoRoot, entry.Path)}:{entry.Line}: {entry.Text.Trim()}")
            .ToList();

        violations.Should().BeEmpty(
            "MudBlazor 8 requires [CascadingParameter] IMudDialogInstance instead of concrete MudDialogInstance or IDialogReference");
    }

    [Fact]
    public void Dashboard_FormatsTimelinePercentagesWithInvariantCulture()
    {
        var repoRoot = FindSolutionRoot();
        var dashboardPath = Path.Combine(
            repoRoot,
            "SportRental.Admin",
            "Components",
            "Pages",
            "Dashboard.razor");

        var source = File.ReadAllText(dashboardPath);

        source.Should().Contain("CultureInfo.InvariantCulture");
        var leftStyleInterpolations = Regex.Matches(
            source,
            "style=\"@\\(\\$?\"left:\\s*\\{[^}]+\\}%\"\\)\"",
            RegexOptions.CultureInvariant);
        leftStyleInterpolations.Count.Should().BeGreaterThanOrEqualTo(3);

        // Ensure raw double interpolation without InvariantCulture formatting is never used in left: ...%
        source.Should().NotContain("style=\"left: @(");
        source.Should().NotContain(".ToString(\"F1\")%");
        source.Should().NotContain(".ToString(\"0.##\")%");
    }

    [Fact]
    public void ClientNavigation_ExposesCoreMarketplaceLinksWithRelativeRoutes()
    {
        var repoRoot = FindSolutionRoot();
        var clientLayoutDir = Path.Combine(repoRoot, "SportRental.Client", "Layout");

        var homeNav = File.ReadAllText(Path.Combine(clientLayoutDir, "HomeNavigation.razor"));
        var shellNav = File.ReadAllText(Path.Combine(clientLayoutDir, "ClientShellNavigation.razor"));
        var sideNav = File.ReadAllText(Path.Combine(clientLayoutDir, "NavMenu.razor"));

        foreach (var route in new[] { "products", "map", "select-tenant", "contact" })
        {
            homeNav.Should().Contain($"href=\"{route}\"",
                $"HomeNavigation should expose relative marketplace route '{route}'");
            shellNav.Should().Contain($"href=\"{route}\"",
                $"ClientShellNavigation should expose relative marketplace route '{route}'");
            sideNav.Should().Contain($"href=\"{route}\"",
                $"Client NavMenu should expose relative marketplace route '{route}'");
        }
    }

    [Fact]
    public void UiMarkup_DoesNotRenderQrCodeGenerators()
    {
        var repoRoot = FindSolutionRoot();
        var uiRoots = new[]
        {
            Path.Combine(repoRoot, "SportRental.Admin", "Components"),
            Path.Combine(repoRoot, "SportRental.Client")
        };

        foreach (var root in uiRoots)
        {
            Directory.Exists(root).Should().BeTrue($"expected UI directory '{root}' to exist");
        }

        var razorFiles = uiRoots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.razor", SearchOption.AllDirectories))
            .Where(path => !IsExcludedBuildOrVendorPath(path))
            .ToList();
        razorFiles.Should().NotBeEmpty("QR scan must inspect real .razor components");

        var qrUiPattern = new Regex(
            "(?:GenerateQrCode|QRCoder|QrCodeGenerator\\.(?!ParseQrCodeData\\b))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        var violations = razorFiles
            .SelectMany(path => File.ReadLines(path)
                .Select((line, idx) => new { Path = path, Line = idx + 1, Text = line }))
            .Where(entry => qrUiPattern.IsMatch(entry.Text))
            .Select(entry => $"{Path.GetRelativePath(repoRoot, entry.Path)}:{entry.Line}: {entry.Text.Trim()}")
            .ToList();

        violations.Should().BeEmpty("QR codes are disabled in the UI and replaced by Code 128 barcodes");
    }

    [Fact]
    public void AdminAndClientSources_ContainZeroUncheckedSetTenantCalls()
    {
        var repoRoot = FindSolutionRoot();
        var projectRoots = new[]
        {
            Path.Combine(repoRoot, "SportRental.Admin"),
            Path.Combine(repoRoot, "SportRental.Client"),
            Path.Combine(repoRoot, "SportRental.Shared")
        };

        var sourceFiles = projectRoots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            .Where(path =>
            {
                var ext = Path.GetExtension(path);
                return (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".razor", StringComparison.OrdinalIgnoreCase))
                       && !IsExcludedBuildOrVendorPath(path);
            })
            .ToList();
        sourceFiles.Should().NotBeEmpty();

        var setTenantPattern = new Regex(
            "\\.SetTenant\\s*\\(",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        var violations = sourceFiles
            .SelectMany(path => File.ReadLines(path)
                .Select((line, idx) => new { Path = path, Line = idx + 1, Text = line }))
            .Where(entry => setTenantPattern.IsMatch(entry.Text))
            .Select(entry => $"{Path.GetRelativePath(repoRoot, entry.Path)}:{entry.Line}: {entry.Text.Trim()}")
            .ToList();

        violations.Should().BeEmpty(
            "all tenant-scoped DbContext usages in Admin/Client/Shared must call RequireTenant(...) or EnableSystemCrossTenantAccess() instead of SetTenant(...)");
    }

    [Fact]
    public void RazorComponents_ContainZeroBlockingShowMessageBoxOrDialogResultAwaits()
    {
        var repoRoot = FindSolutionRoot();
        var projectRoots = new[]
        {
            Path.Combine(repoRoot, "SportRental.Admin"),
            Path.Combine(repoRoot, "SportRental.Client"),
            Path.Combine(repoRoot, "SportRental.Shared")
        };

        var razorFiles = projectRoots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.razor", SearchOption.AllDirectories))
            .Where(path => !IsExcludedBuildOrVendorPath(path))
            .ToList();
        razorFiles.Should().NotBeEmpty();

        var blockingModalPattern = new Regex(
            "(?:\\.ShowMessageBox\\s*\\(|await\\s+\\(?\\s*[A-Za-z0-9_]+\\.Result\\b)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        var violations = razorFiles
            .SelectMany(path => File.ReadLines(path)
                .Select((line, idx) => new { Path = path, Line = idx + 1, Text = line }))
            .Where(entry => blockingModalPattern.IsMatch(entry.Text))
            .Select(entry => $"{Path.GetRelativePath(repoRoot, entry.Path)}:{entry.Line}: {entry.Text.Trim()}")
            .ToList();

        violations.Should().BeEmpty(
            "Razor UI handlers must use callback-driven dialogs or ShowConfirmDialogAsync so KombajnBusy never deadlocks on open modals");
    }

    [Fact]
    public void RazorComponents_EquipEveryMudAvatarWithAccessibleNameOrAriaHidden()
    {
        var repoRoot = FindSolutionRoot();
        var projectRoots = new[]
        {
            Path.Combine(repoRoot, "SportRental.Admin"),
            Path.Combine(repoRoot, "SportRental.Client"),
            Path.Combine(repoRoot, "SportRental.Shared")
        };

        var razorFiles = projectRoots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.razor", SearchOption.AllDirectories))
            .Where(path => !IsExcludedBuildOrVendorPath(path))
            .ToList();
        razorFiles.Should().NotBeEmpty();

        var mudAvatarTagPattern = new Regex(
            "<MudAvatar\\b(?<attrs>[^>]*?)(?:>|/>)",
            RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);

        var violations = new List<string>();
        foreach (var path in razorFiles)
        {
            var content = File.ReadAllText(path);
            foreach (Match match in mudAvatarTagPattern.Matches(content))
            {
                var attrs = match.Groups["attrs"].Value;
                if (!attrs.Contains("aria-hidden=", StringComparison.OrdinalIgnoreCase)
                    && !attrs.Contains("aria-label=", StringComparison.OrdinalIgnoreCase))
                {
                    var line = content[..match.Index].Count(ch => ch == '\n') + 1;
                    violations.Add($"{Path.GetRelativePath(repoRoot, path)}:{line}: {match.Value.Replace('\n', ' ').Trim()}");
                }
            }
        }

        violations.Should().BeEmpty(
            "every <MudAvatar> (rendered with role='img' in MudBlazor 8) must specify aria-hidden='true' or aria-label for WCAG 2.1 AA compliance");
    }

    [Fact]
    public void RoutedRazorPages_ExposeSemanticH1Heading()
    {
        var repoRoot = FindSolutionRoot();
        var pageRoots = new[]
        {
            Path.Combine(repoRoot, "SportRental.Admin", "Components", "Pages"),
            Path.Combine(repoRoot, "SportRental.Client", "Pages")
        };

        var routedPages = pageRoots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.razor", SearchOption.AllDirectories))
            .Where(path => !IsExcludedBuildOrVendorPath(path))
            .Where(path => Regex.IsMatch(File.ReadAllText(path), @"(?m)^@page\s+""", RegexOptions.CultureInvariant))
            .ToList();
        routedPages.Should().NotBeEmpty();

        var legalShellPath = Path.Combine(repoRoot, "SportRental.Client", "Components", "LegalPageShell.razor");
        File.ReadAllText(legalShellPath).Should().Contain("<h1",
            "LegalPageShell must render the semantic <h1> heading for /terms and /privacy");

        var violations = new List<string>();
        foreach (var path in routedPages)
        {
            var content = File.ReadAllText(path);
            // Terms.razor and Privacy.razor delegate their semantic <h1> heading to <LegalPageShell Title="...">
            var hasH1 = content.Contains("<h1", StringComparison.OrdinalIgnoreCase)
                        || content.Contains("HtmlTag=\"h1\"", StringComparison.Ordinal)
                        || content.Contains("<LegalPageShell", StringComparison.Ordinal);
            if (!hasH1)
            {
                violations.Add(Path.GetRelativePath(repoRoot, path));
            }
        }

        violations.Should().BeEmpty(
            "every routed Admin and Client @page view must render a semantic <h1> heading for WCAG 2.1 AA document structure");
    }

    [Fact]
    public void SourceFiles_ContainZeroUnsupportedIcuMonthFormatSpecifiers()
    {
        var repoRoot = FindSolutionRoot();
        var projectRoots = new[]
        {
            Path.Combine(repoRoot, "SportRental.Admin"),
            Path.Combine(repoRoot, "SportRental.Client"),
            Path.Combine(repoRoot, "SportRental.Shared"),
            Path.Combine(repoRoot, "SportRental.Infrastructure")
        };

        var sourceFiles = projectRoots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            .Where(path =>
            {
                var ext = Path.GetExtension(path);
                return (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".razor", StringComparison.OrdinalIgnoreCase))
                       && !IsExcludedBuildOrVendorPath(path);
            })
            .ToList();
        sourceFiles.Should().NotBeEmpty();

        // In .NET custom DateTime/DateTimeOffset/DateOnly formatting, 'LLLL' or 'LLL' is NOT supported
        // and outputs literal 'LLLL' in UI strings (unlike ICU/JS).
        var icuMonthPattern = new Regex(
            @"\.ToString\s*\(\s*""[^""]*LLL+[^""]*""",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        var violations = sourceFiles
            .SelectMany(path => File.ReadLines(path)
                .Select((line, idx) => new { Path = path, Line = idx + 1, Text = line }))
            .Where(entry => icuMonthPattern.IsMatch(entry.Text))
            .Select(entry => $"{Path.GetRelativePath(repoRoot, entry.Path)}:{entry.Line}: {entry.Text.Trim()}")
            .ToList();

        violations.Should().BeEmpty(
            ".NET DateTime.ToString does not support ICU 'LLLL'/'LLL' specifiers and renders literal 'LLLL' in UI");
    }

    [Fact]
    public void RoutedClientRazorPages_ContainZeroNestedMainLandmarks()
    {
        var repoRoot = FindSolutionRoot();
        var clientPagesRoot = Path.Combine(repoRoot, "SportRental.Client", "Pages");

        var routedPages = Directory.EnumerateFiles(clientPagesRoot, "*.razor", SearchOption.AllDirectories)
            .Where(path => !IsExcludedBuildOrVendorPath(path))
            .Where(path => Regex.IsMatch(File.ReadAllText(path), @"(?m)^@page\s+""", RegexOptions.CultureInvariant))
            .ToList();
        routedPages.Should().NotBeEmpty();

        var mainTagPattern = new Regex(@"<main\b", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
        var violations = routedPages
            .SelectMany(path => File.ReadLines(path)
                .Select((line, idx) => new { Path = path, Line = idx + 1, Text = line }))
            .Where(entry => mainTagPattern.IsMatch(entry.Text))
            .Select(entry => $"{Path.GetRelativePath(repoRoot, entry.Path)}:{entry.Line}: {entry.Text.Trim()}")
            .ToList();

        violations.Should().BeEmpty(
            "MainLayout and HomeLayout already wrap @Body in a semantic <main> landmark; child pages must not nest a second <main>");
    }

    [Fact]
    public void ScopedRazorCssFiles_ContainZeroUnsupportedCssModulesGlobalPseudoSelectors()
    {
        var repoRoot = FindSolutionRoot();
        var projectRoots = new[]
        {
            Path.Combine(repoRoot, "SportRental.Admin"),
            Path.Combine(repoRoot, "SportRental.Client"),
            Path.Combine(repoRoot, "SportRental.Shared")
        };

        var scopedCssFiles = projectRoots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.razor.css", SearchOption.AllDirectories))
            .Where(path => !IsExcludedBuildOrVendorPath(path))
            .ToList();
        scopedCssFiles.Should().NotBeEmpty();

        var globalPseudoPattern = new Regex(@":global\s*\(", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
        var violations = scopedCssFiles
            .SelectMany(path => File.ReadLines(path)
                .Select((line, idx) => new { Path = path, Line = idx + 1, Text = line }))
            .Where(entry => globalPseudoPattern.IsMatch(entry.Text))
            .Select(entry => $"{Path.GetRelativePath(repoRoot, entry.Path)}:{entry.Line}: {entry.Text.Trim()}")
            .ToList();

        violations.Should().BeEmpty(
            "Blazor CSS isolation does not transform CSS Modules ':global(...)' syntax; put root [data-theme='dark'] rules in global stylesheets");
    }

    private static IEnumerable<string> EnumerateUiSourceFiles(string projectRoot)
    {
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".razor",
            ".css",
            ".js"
        };

        return Directory.EnumerateFiles(projectRoot, "*.*", SearchOption.AllDirectories)
            .Where(path => extensions.Contains(Path.GetExtension(path)) && !IsExcludedBuildOrVendorPath(path));
    }

    private static bool IsExcludedBuildOrVendorPath(string fullPath)
    {
        var normalized = fullPath.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/wwwroot/lib/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase);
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
