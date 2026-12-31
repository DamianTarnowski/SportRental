using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SportRental.Admin.Services.Ai;

/// <summary>
/// Zamienia nagranie na tekst przez szybką transkrypcję Azure Speech. Używa zasobu rozmów głosowych, więc nie wymaga osobnego klucza.
/// </summary>
public sealed class RecordingTranscriber(HttpClient http, IConfiguration configuration)
{
    private const int MaxPhrases = 300;

    private readonly string? _key = configuration["OpenAI:RealtimeApiKey"]?.Trim();

    private readonly Uri? _address =
        Uri.TryCreate(configuration["OpenAI:RealtimeEndpoint"]?.Trim(), UriKind.Absolute, out var endpoint)
        && endpoint.Scheme == Uri.UriSchemeHttps && endpoint.Host.EndsWith(".cognitiveservices.azure.com", StringComparison.OrdinalIgnoreCase)
            ? new Uri(endpoint, "/speechtotext/transcriptions:transcribe?api-version=2025-10-15")
            : null;

    public bool IsConfigured => _address is not null && !string.IsNullOrEmpty(_key);

    /// <param name="wav">Nagranie WAV.</param>
    /// <param name="phrases">Nazwy, które mogą paść w nagraniu. Bez nich marki zapisują się fonetycznie.</param>
    /// <param name="ct">Przerywa pracę.</param>
    /// <exception cref="HttpRequestException">Usługa odmówiła albo nie odpowiada.</exception>
    public async Task<string> TranscribeAsync(byte[] wav, IEnumerable<string> phrases, CancellationToken ct)
    {
        var definition = new JsonObject
        {
            ["locales"] = new JsonArray("pl-PL"),
            ["profanityFilterMode"] = "None",
            ["phraseList"] = new JsonObject { ["phrases"] = new JsonArray([.. phrases.Distinct().Take(MaxPhrases).Select(p => JsonValue.Create(p))]) }
        };
        using var audio = new ByteArrayContent(wav);
        audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        using var form = new MultipartFormDataContent { { audio, "audio", "nagranie.wav" }, { new StringContent(definition.ToJsonString()), "definition" } };
        using var request = new HttpRequestMessage(HttpMethod.Post, _address) { Content = form };
        request.Headers.Add("Ocp-Apim-Subscription-Key", _key);

        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var answer = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return string.Join(' ', answer.RootElement.GetProperty("combinedPhrases").EnumerateArray().Select(p => p.GetProperty("text").GetString())).Trim();
    }
}
