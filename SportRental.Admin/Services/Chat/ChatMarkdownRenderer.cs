using System.Text.RegularExpressions;
using System.Web;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace SportRental.Admin.Services.Chat;

/// <summary>
/// Bezpieczny renderer Markdown dla wiadomości asystenta AI.
/// Wyłącza wstrzykiwanie surowego HTML w Markdig (<c>DisableHtml()</c>), przepisuje niebezpieczne adresy na drzewie AST
/// (<see cref="LinkInline"/>) oraz filtruje atrybuty <c>href</c>/<c>src</c> w wynikowym HTML.
/// </summary>
public static partial class ChatMarkdownRenderer
{
    private static readonly MarkdownPipeline SafePipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .Build();

    [GeneratedRegex("""(?<attr>\b(?:href|src)\s*=\s*)(?:"(?<dq>[^"]*)"|'(?<sq>[^']*)')""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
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
            var document = Markdown.Parse(markdown, SafePipeline);
            foreach (var link in document.Descendants<LinkInline>())
            {
                if (!string.IsNullOrEmpty(link.Url) && !IsSafeUrl(link.Url))
                {
                    link.Url = "#";
                }
            }

            using var writer = new StringWriter();
            var renderer = new Markdig.Renderers.HtmlRenderer(writer);
            SafePipeline.Setup(renderer);
            renderer.Render(document);
            writer.Flush();
            html = writer.ToString();
        }
        catch
        {
            return HttpUtility.HtmlEncode(markdown);
        }

        return UrlAttributeRegex().Replace(html, static match =>
        {
            var isDouble = match.Groups["dq"].Success;
            var encodedUrl = isDouble ? match.Groups["dq"].Value : match.Groups["sq"].Value;
            var rawUrl = HttpUtility.HtmlDecode(encodedUrl).Trim();
            if (IsSafeUrl(rawUrl))
            {
                return match.Value;
            }

            var attr = match.Groups["attr"].Value;
            var quote = isDouble ? "\"" : "'";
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
