namespace SportRental.Admin.Services.Visibility;

public enum SearchSourceKind
{
    /// <summary>Człowiek wszedł z linku w wyszukiwarce, asystencie albo na innej stronie.</summary>
    Visit,
    /// <summary>Asystent otworzył stronę, żeby odpowiedzieć komuś na pytanie.</summary>
    Answer,
    /// <summary>Robot przeczytał stronę, żeby mieć ją w swojej wyszukiwarce.</summary>
    Index
}

public sealed record SearchSource(string Key, string Name, SearchSourceKind Kind);

/// <summary>Rozpoznaje, skąd przyszło wejście. Patrzy tylko na nagłówki i nie zapisuje niczego o osobie.</summary>
public static class SearchSources
{
    private static readonly (string Marker, SearchSource Source)[] Agents =
    [
        ("ChatGPT-User", new("ai-chatgpt", "ChatGPT", SearchSourceKind.Answer)),
        ("Claude-User", new("ai-claude", "Claude", SearchSourceKind.Answer)),
        ("Perplexity-User", new("ai-perplexity", "Perplexity", SearchSourceKind.Answer)),
        ("OAI-SearchBot", new("bot-chatgpt", "ChatGPT", SearchSourceKind.Index)),
        ("Claude-SearchBot", new("bot-claude", "Claude", SearchSourceKind.Index)),
        ("PerplexityBot", new("bot-perplexity", "Perplexity", SearchSourceKind.Index)),
        ("Googlebot", new("bot-google", "Google", SearchSourceKind.Index)),
        ("bingbot", new("bot-bing", "Bing i Copilot", SearchSourceKind.Index))
    ];

    private static readonly SearchSource Google = new("google", "Google", SearchSourceKind.Visit);
    private static readonly SearchSource Other = new("other", "Inne strony", SearchSourceKind.Visit);
    private static readonly (string Host, SearchSource Source)[] Pages =
    [
        ("chatgpt.com", new("chatgpt", "ChatGPT", SearchSourceKind.Visit)),
        ("gemini.google.com", new("gemini", "Gemini", SearchSourceKind.Visit)),
        ("perplexity.ai", new("perplexity", "Perplexity", SearchSourceKind.Visit)),
        ("claude.ai", new("claude", "Claude", SearchSourceKind.Visit)),
        ("copilot.microsoft.com", new("copilot", "Copilot", SearchSourceKind.Visit)),
        ("bing.com", new("bing", "Bing", SearchSourceKind.Visit)),
        ("facebook.com", new("facebook", "Facebook", SearchSourceKind.Visit)),
        ("instagram.com", new("instagram", "Instagram", SearchSourceKind.Visit))
    ];

    /// <summary>Wejścia z płatnych reklam liczymy osobno, bo właściciel porównuje je z wydatkiem. Klucz jest też wartością utm_source w linku reklamy.</summary>
    public static SearchSource ChatAds { get; } = new("reklama-chatgpt", "Reklama w ChatGPT", SearchSourceKind.Visit);
    public static SearchSource GoogleAds { get; } = new("reklama-google", "Reklama w Google", SearchSourceKind.Visit);

    public static IReadOnlyList<SearchSource> All { get; } = [Google, .. Pages.Select(p => p.Source), ChatAds, GoogleAds, Other, .. Agents.Select(a => a.Source)];

    public static SearchSource? Read(HttpRequest request)
    {
        var agent = request.Headers.UserAgent.ToString();
        foreach (var (marker, source) in Agents)
            if (agent.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return source;
        // Pozostałe roboty przedstawiają się różnie, ale prawie zawsze tymi słowami. Nie liczymy ich jako ludzi.
        if (agent.Length == 0 || agent.Contains("bot", StringComparison.OrdinalIgnoreCase) || agent.Contains("crawler", StringComparison.OrdinalIgnoreCase)
            || agent.Contains("spider", StringComparison.OrdinalIgnoreCase))
            return null;

        // ChatGPT dopisuje utm_source do linków, bo z aplikacji na telefonie nagłówek Referer nie przychodzi.
        var campaign = request.Query["utm_source"].ToString();
        if (campaign == ChatAds.Key)
            return ChatAds;
        // gclid dopisuje Google do każdego kliknięcia reklamy.
        if (campaign == GoogleAds.Key || request.Query.ContainsKey("gclid"))
            return GoogleAds;
        if (campaign is { Length: > 0 and < 100 } && FromHost(campaign) is { } tagged && tagged != Other)
            return tagged;
        return Uri.TryCreate(request.Headers.Referer.ToString(), UriKind.Absolute, out var from) && from.Scheme is ("http" or "https")
            && !from.Host.Equals(request.Host.Host, StringComparison.OrdinalIgnoreCase) ? FromHost(from.Host) : null;
    }

    private static SearchSource FromHost(string host)
    {
        foreach (var (known, source) in Pages)
            if (Belongs(host, known))
                return source;
        // Google ma osobną domenę w każdym kraju.
        var parts = host.ToLowerInvariant().Split('.');
        return parts.Contains("google") && !parts.Contains("accounts") ? Google : Other;
    }

    private static bool Belongs(string host, string known) =>
        host.Equals(known, StringComparison.OrdinalIgnoreCase) || host.EndsWith($".{known}", StringComparison.OrdinalIgnoreCase);
}
