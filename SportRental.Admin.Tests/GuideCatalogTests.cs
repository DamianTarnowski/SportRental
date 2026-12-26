using System.Globalization;
using System.Text.RegularExpressions;

namespace SportRental.Admin.Tests;

public sealed class GuideCatalogTests
{
    [Fact]
    public void DocumentedTotals_MatchTheRequiredCaseCatalogs()
    {
        var guide = GuideFiles.Read("doc/TESTING_GUIDE.md");
        var instructions = Regex.Replace(GuideFiles.Read("AGENTS.md"), @"\s+", " ");
        var client = VerifyTableRow("client");
        var admin = VerifyTableRow("admin");
        var browser = VerifyTableRow("e2e");
        var total = admin + client + browser;
        var count = Assert.Single(Regex.Matches(guide,
            @"(?m)^Łącznie[^\r\n]*?\*\*(\d+) przypad(?:ki|ków|ek)\*\*"));
        Assert.Equal(total, int.Parse(count.Groups[1].Value, CultureInfo.InvariantCulture));
        Assert.Contains($"**{client + admin} required tests**", instructions);
        Assert.Contains($"**{total} required cases**", instructions);
        Assert.Contains($"`{client}` Client", instructions);
        Assert.Contains($"`{admin}` Admin/Postgres", instructions);
        Assert.Contains($"`{browser}` Playwright", instructions);

        int VerifyTableRow(string suite)
        {
            var path = $"scripts/qa/{suite}-required.txt";
            var cases = GuideFiles.Read(path).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => !line.StartsWith('#')).ToArray();
            Assert.NotEmpty(cases);
            Assert.Distinct(cases);
            var row = Assert.Single(guide.Split('\n'), line =>
                line.StartsWith('|') && line.Contains($"(../{path})", StringComparison.Ordinal));
            var number = Assert.Single(row.Split('|').Select(cell => cell.Trim(' ', '*', '`')),
                cell => int.TryParse(cell, NumberStyles.None, CultureInfo.InvariantCulture, out _));
            Assert.Equal(cases.Length, int.Parse(number, CultureInfo.InvariantCulture));
            return cases.Length;
        }
    }
}

internal static class GuideFiles
{
    private static readonly string Root = FindRoot();

    public static string Read(string path) => File.ReadAllText(Path.Combine(Root, path));

    private static string FindRoot()
    {
        foreach (var origin in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(origin); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "SportRentalHybrid.sln")))
                    return dir.FullName;
        }
        throw new DirectoryNotFoundException("SportRentalHybrid.sln");
    }
}
