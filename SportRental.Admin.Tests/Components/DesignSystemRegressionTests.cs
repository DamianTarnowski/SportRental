using System.Text.RegularExpressions;
using AwesomeAssertions;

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
            "MudBlazor 9 requires [CascadingParameter] IMudDialogInstance instead of concrete MudDialogInstance or IDialogReference");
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

    [Fact]
    public void AppRazor_UsesDynamicHeadOutletRenderMode_WithoutStaticTitleShadowing()
    {
        var repoRoot = FindSolutionRoot();
        var appRazorPath = Path.Combine(repoRoot, "SportRental.Admin", "Components", "App.razor");
        var source = File.ReadAllText(appRazorPath);

        source.Should().Contain("<HeadOutlet @rendermode=",
            "App.razor must align HeadOutlet render mode with endpoint metadata so <PageTitle> updates across InteractiveServer/InteractiveAuto without SectionRegistry warnings");
        Regex.IsMatch(source, @"<title\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Should().BeFalse("a static <title> before <HeadOutlet /> shadows dynamic <PageTitle> in browsers");
    }

    [Fact]
    public void StaticSsrAccountPages_ContainZeroNamelessMudTextFieldsInsidePostForms()
    {
        var repoRoot = FindSolutionRoot();
        var accountPagesRoot = Path.Combine(repoRoot, "SportRental.Admin", "Components", "Account", "Pages");
        Directory.Exists(accountPagesRoot).Should().BeTrue();

        var postFormPages = Directory.EnumerateFiles(accountPagesRoot, "*.razor", SearchOption.AllDirectories)
            .Where(path => !IsExcludedBuildOrVendorPath(path))
            .Where(path => Regex.IsMatch(File.ReadAllText(path), @"method\s*=\s*""post""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .ToList();
        postFormPages.Should().NotBeEmpty();

        var violations = postFormPages
            .SelectMany(path => File.ReadLines(path)
                .Select((line, idx) => new { Path = path, Line = idx + 1, Text = line }))
            .Where(entry => entry.Text.Contains("<MudTextField", StringComparison.Ordinal))
            .Select(entry => $"{Path.GetRelativePath(repoRoot, entry.Path)}:{entry.Line}: {entry.Text.Trim()}")
            .ToList();

        violations.Should().BeEmpty(
            "Static SSR Identity forms with method='post' must use <InputText> emitting name='Input.*' rather than <MudTextField>, which omits HTML name attributes in SSR");
    }

    [Fact]
    public void FloatingChatAndDarkPalette_EnforceSafeMarkdownAndWcagContrastTokens()
    {
        var repoRoot = FindSolutionRoot();
        var floatingChatPath = Path.Combine(repoRoot, "SportRental.Admin", "Components", "Layout", "FloatingChat.razor");
        var themeServicePath = Path.Combine(repoRoot, "SportRental.Admin", "Services", "UI", "ThemeService.cs");

        var chatSource = File.ReadAllText(floatingChatPath);
        chatSource.Should().Contain("ChatMarkdownRenderer.RenderSafeHtml",
            "FloatingChat must sanitize assistant Markdown through ChatMarkdownRenderer before rendering MarkupString");
        chatSource.Should().NotContain("Markdown.ToHtml(",
            "raw Markdig Markdown.ToHtml without DisableHtml() and URI filtering allows stored/reflected XSS in chat bubbles");

        var themeSource = File.ReadAllText(themeServicePath);
        foreach (var token in new[] { "SuccessContrastText", "WarningContrastText", "ErrorContrastText", "InfoContrastText" })
        {
            themeSource.Should().Contain(token,
                $"PaletteDark must explicitly define {token} so pastel semantic chips/buttons meet WCAG 2.1 AA contrast");
        }
    }

    [Fact]
    public void MudBlazor9Ecosystem_UsesSelfHostedAssetsAndZeroRemovedV8Attributes()
    {
        var repoRoot = FindSolutionRoot();
        typeof(MudBlazor.MudChart<double>).Assembly.GetName().Version!.Major.Should().BeGreaterThanOrEqualTo(9);
        var packagesProps = File.ReadAllText(Path.Combine(repoRoot, "Directory.Packages.props"));

        packagesProps.Should().Contain("Include=\"MudBlazor\" Version=\"9.14.0\"");
        packagesProps.Should().Contain("Include=\"CodeBeam.MudBlazor.Extensions\" Version=\"9.14.0\"");
        packagesProps.Should().Contain("Include=\"Heron.MudCalendar\" Version=\"4.1.0\"");
        packagesProps.Should().Contain("Include=\"MudBlazor.Translations\" Version=\"3.7.0\"");
        packagesProps.Should().Contain("Include=\"MudBlazor.FontIcons.MaterialSymbols\" Version=\"1.5.0\"");
        packagesProps.Should().Contain("Include=\"Ziarno\" Version=\"0.1.0-eduedu.55\"");

        var appRazor = File.ReadAllText(Path.Combine(repoRoot, "SportRental.Admin", "Components", "App.razor"));
        appRazor.Should().Contain("_content/MudBlazor.FontIcons.MaterialSymbols/css/font.min.css");
        appRazor.Should().Contain("_content/CodeBeam.MudBlazor.Extensions/MudExtensions.min.css");
        appRazor.Should().Contain("_content/CodeBeam.MudBlazor.Extensions/MudExtensions.min.js");
        appRazor.Should().Contain("_content/Heron.MudCalendar/Heron.MudCalendar.min.css");
        appRazor.Should().NotContain("fonts.googleapis.com");
        appRazor.Should().NotContain("fonts.gstatic.com");

        var mudTabsPanelClassRegex = new Regex(@"<MudTabs\b[^>]*\bPanelClass\s*=", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        var projectRoots = new[]
        {
            Path.Combine(repoRoot, "SportRental.Admin"),
            Path.Combine(repoRoot, "SportRental.Client"),
            Path.Combine(repoRoot, "SportRental.Shared")
        };

        var violations = projectRoots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.razor", SearchOption.AllDirectories))
            .Where(path => !IsExcludedBuildOrVendorPath(path))
            .Where(path => mudTabsPanelClassRegex.IsMatch(File.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(repoRoot, path))
            .ToList();

        violations.Should().BeEmpty("MudBlazor 9 replaced PanelClass on <MudTabs> with TabPanelsClass");

        var mudInputFlexBasisRegex = new Regex(
            @"<Mud(?:TextField|NumericField|Select|DatePicker|TimePicker|Autocomplete|ColorPicker)\b[^>]*\bStyle\s*=\s*""[^""]*\bflex\s*:",
            RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);
        var flexBasisViolations = projectRoots
            .SelectMany(root => Directory.EnumerateFiles(root, "*.razor", SearchOption.AllDirectories))
            .Where(path => !IsExcludedBuildOrVendorPath(path))
            .Where(path => mudInputFlexBasisRegex.IsMatch(File.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(repoRoot, path))
            .ToList();

        flexBasisViolations.Should().BeEmpty(
            "MudBlazor 9 input controls forward Style onto inner column-flex elements where flex-basis stretches height vertically; wrap the input in a <div> for horizontal flex sizing");

        var mudProgressRegex = new Regex(
            @"<MudProgress(?:Circular|Linear)\b(?<attrs>[^>]*?)(?:>|/>)",
            RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant);
        var progressViolations = new List<string>();
        foreach (var path in projectRoots
                     .SelectMany(root => Directory.EnumerateFiles(root, "*.razor", SearchOption.AllDirectories))
                     .Where(path => !IsExcludedBuildOrVendorPath(path)))
        {
            var content = File.ReadAllText(path);
            foreach (Match match in mudProgressRegex.Matches(content))
            {
                var attrs = match.Groups["attrs"].Value;
                if (!attrs.Contains("aria-label=", StringComparison.OrdinalIgnoreCase)
                    && !attrs.Contains("aria-labelledby=", StringComparison.OrdinalIgnoreCase))
                {
                    var line = content[..match.Index].Count(ch => ch == '\n') + 1;
                    progressViolations.Add($"{Path.GetRelativePath(repoRoot, path)}:{line}");
                }
            }
        }

        progressViolations.Should().BeEmpty(
            "every <MudProgressCircular> and <MudProgressLinear> renders role='progressbar' in MudBlazor 9 and requires aria-label or aria-labelledby for WCAG 2.1 AA");
    }

    [Fact]
    public void PartnerAdminRoutedPages_AllExposeZiarnoPageContext()
    {
        var repoRoot = FindSolutionRoot();
        var adminPagesDir = Path.Combine(repoRoot, "SportRental.Admin", "Components", "Pages", "Admin");
        var dashboardPage = Path.Combine(repoRoot, "SportRental.Admin", "Components", "Pages", "Dashboard.razor");

        var routedAdminFiles = Directory.EnumerateFiles(adminPagesDir, "*.razor", SearchOption.AllDirectories)
            .Append(dashboardPage)
            .Where(path => !IsExcludedBuildOrVendorPath(path))
            .Where(path => Regex.IsMatch(File.ReadAllText(path), @"(?m)^@page\s+""", RegexOptions.CultureInvariant))
            .ToList();

        routedAdminFiles.Should().HaveCountGreaterThanOrEqualTo(20);

        var missing = routedAdminFiles
            .Where(path => !File.ReadAllText(path).Contains("<ZiarnoPageContext", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(repoRoot, path))
            .ToList();

        missing.Should().BeEmpty(
            "every routed partner/admin view must declare <ZiarnoPageContext> so the Ziarno AI assistant knows the active screen context");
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
