using System.Text.RegularExpressions;
using System.Web;
using Markdig;

namespace SportRental.Admin.Services.Chat;

/// <summary>
/// Bezpieczny renderer Markdown dla wiadomości asystenta AI.
/// Wyłącza wstrzykiwanie surowego HTML w Markdig (<c>DisableHtml()</c>) oraz blokuje niebezpieczne schematy URI
/// (<c>javascript:</c>, <c>vbscript:</c>, <c>data:</c>) w wygenerowanych atrybutach <c>href</c>/<c>src</c>.
/// </summary>
public static partial class ChatMarkdownRenderer
{
    private static readonly MarkdownPipeline SafePipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .Build();

    [GeneratedRegex("""(?<attr>\b(?:href|src)\s*=\s*)(?<q>["'])(?<url>[^"']*)(?:\k<q>)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlAttributeRegex();

    public static string RenderSafeHtml(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return string.Empty;
        }

        string html;
        try
        {
            html = Markdown.ToHtml(markdown, SafePipeline);
        }
        catch
        {
            return HttpUtility.HtmlEncode(markdown);
        }

        return UrlAttributeRegex().Replace(html, static match =>
        {
            var rawUrl = HttpUtility.HtmlDecode(match.Groups["url"].Value).Trim();
            if (IsSafeUrl(rawUrl))
            {
                return match.Value;
            }

            var attr = match.Groups["attr"].Value;
            var quote = match.Groups["q"].Value;
            return $"{attr}{quote}#{quote}";
        });
    }

    private static bool IsSafeUrl(string url)
    {
        if (string.IsNullOrEmpty(url))
        {
            return true;
        }

        if (url.StartsWith('/') || url.StartsWith('#') || url.StartsWith("./", StringComparison.Ordinal))
        {
            return !url.StartsWith("//", StringComparison.Ordinal);
        }

        // Usuń znaki sterujące / białe znaki z prefiksu przed porównaniem schematu
        var normalized = new string(url.Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c)).ToArray());
        if (normalized.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var colonIndex = normalized.IndexOf(':');
        if (colonIndex < 0)
        {
            return true;
        }

        var scheme = normalized[..colonIndex];
        return scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("tel", StringComparison.OrdinalIgnoreCase);
    }
}
