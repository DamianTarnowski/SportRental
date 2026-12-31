using System.Text.Json;
using Ziarno;
using Ziarno.Budgets;

namespace SportRental.Admin.Services.Ai;

/// <summary>Tokeny jednej odpowiedzi w rozmowie głosowej. Cache jest wydzielony, bo kosztuje ułamek zwykłej ceny.</summary>
public readonly record struct VoiceUsage(long TextInput, long AudioInput, long CachedInput, long TextOutput, long AudioOutput)
{
    private const long MaxTokens = 1_000_000;

    public long Input => TextInput + AudioInput + CachedInput;
    public long Output => TextOutput + AudioOutput;

    /// <summary>Cennik gpt-realtime-2.1 za milion tokenów, stan na grudzień 2026.</summary>
    public decimal CostUsd => (TextInput * 4m + AudioInput * 32m + CachedInput * 0.4m + TextOutput * 24m + AudioOutput * 64m) / 1_000_000m;

    /// <summary>Czyta pole <c>usage</c> ze zdarzenia <c>response.done</c>. Brakujące liczby traktuje jak zero.</summary>
    public static VoiceUsage Read(JsonElement usage)
    {
        var input = Child(usage, "input_token_details");
        var output = Child(usage, "output_token_details");
        var cache = Child(input, "cached_tokens_details");
        var (text, audio, cached) = (Count(input, "text_tokens"), Count(input, "audio_tokens"), Count(input, "cached_tokens"));
        var cachedText = Math.Min(text, cache.ValueKind == JsonValueKind.Object ? Count(cache, "text_tokens") : cached);
        var cachedAudio = Math.Min(audio, Math.Max(0, cached - cachedText));
        return new(text - cachedText, audio - cachedAudio, cachedText + cachedAudio, Count(output, "text_tokens"), Count(output, "audio_tokens"));
    }

    private static JsonElement Child(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var child) ? child : default;

    private static long Count(JsonElement parent, string name) =>
        Child(parent, name) is { ValueKind: JsonValueKind.Number } number && number.TryGetInt64(out var count) ? Math.Clamp(count, 0, MaxTokens) : 0;
}

/// <summary>
/// Dopisuje koszt rozmowy głosowej do limitu wypożyczalni. Dźwięk płynie z przeglądarki wprost do dostawcy,
/// więc Ziarno go nie widzi i samo go nie policzy.
/// </summary>
public sealed class VoiceSpend(SportRentalZiarnoStoreHolder store, IEnumerable<ILlmUsageSink> sinks, IConfiguration configuration, TimeProvider clock)
{
    private const decimal NextAnswerUsd = 0.01m;

    /// <returns>Powód zakończenia rozmowy, gdy limit jest wyczerpany. W innym razie <see langword="null"/>.</returns>
    public async Task<string?> AddAsync(Guid tenantId, string? userId, VoiceUsage used, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || used.Input + used.Output == 0)
            return null;

        var model = SportRentalZiarnoConfiguration.NormalizeRealtimeDeployment(configuration["OpenAI:RealtimeDeployment"]);
        var task = SportRentalZiarnoConfiguration.RealtimeTask(model);
        var subject = new BudgetSubject(tenantId.ToString("D"), userId);
        var record = new LlmUsageRecord
        {
            Task = task,
            Operation = "realtime",
            Provider = SportRentalZiarnoConfiguration.RealtimeProviderName,
            Model = task + "-model",
            ProviderModelId = model,
            Tenant = subject.Tenant,
            User = subject.User,
            Success = true,
            InputTokens = used.Input,
            CachedInputTokens = used.CachedInput,
            InputAudioTokens = used.AudioInput,
            OutputTokens = used.Output,
            OutputAudioTokens = used.AudioOutput,
            TokenSource = UsageTokenSource.Provider,
            Cost = used.CostUsd,
            Currency = "USD",
            Timestamp = clock.GetUtcNow()
        };
        foreach (var sink in sinks)
            await sink.RecordAsync(record, ct);

        try
        {
            // Odpowiedź już padła, więc jej koszt wchodzi do limitu w całości. Druga rezerwacja pyta, czy starczy na następną.
            await SpendAsync(0m, used.CostUsd);
            await SpendAsync(NextAnswerUsd, 0m);
            return null;
        }
        catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded)
        {
            return ZiarnoBudgetMessages.FormatPolishMessage(ex);
        }

        async Task SpendAsync(decimal estimate, decimal actual)
        {
            var reservation = await store.ActiveBudget.ReserveAsync(new BudgetRequest(subject, task, model, estimate, "USD"), ct);
            await store.ActiveBudget.SettleAsync(reservation, actual, CancellationToken.None);
        }
    }
}
