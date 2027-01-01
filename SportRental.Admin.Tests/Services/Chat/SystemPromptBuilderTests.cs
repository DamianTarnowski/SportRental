using System.Text.RegularExpressions;
using AwesomeAssertions;
using SportRental.Admin.Services.Chat;
using Xunit;

namespace SportRental.Admin.Tests.Services.Chat;

public partial class SystemPromptBuilderTests
{
    [Fact]
    public void AssistantKnowsEveryPageFromTheMenu()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "SportRentalHybrid.sln")))
            root = Path.GetDirectoryName(root)!;
        var menu = File.ReadAllText(Path.Combine(root, "SportRental.Admin", "Components", "Layout", "NavMenu.razor"));
        // Panel operatora widzi tylko superadministrator.
        var pages = MenuLink().Matches(menu).Select(link => link.Groups[1].Value).Where(page => page != "admin/super").Distinct().ToList();

        var prompt = SystemPromptBuilder.Build(null, null, "/dashboard", null);

        pages.Should().HaveCountGreaterThan(15);
        pages.Where(page => !prompt.Contains($"`/{page}`")).Should().BeEmpty("asystent nie może zgadywać, gdzie coś jest");
        prompt.Should().Contain("„Anuluj rezerwację”");
    }

    [GeneratedRegex("Href=\"(admin/[a-z-]+)\"")]
    private static partial Regex MenuLink();
}
