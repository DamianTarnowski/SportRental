using Kombajn.AI;
using Ziarno;

namespace SportRental.Admin.Services.Ai;

/// <summary>
/// Most z <c>Ziarno</c> do księgi wywołań modeli <c>Kombajn.AI</c> (<see cref="KombajnAiLedger"/>).
/// Przekazuje wyłącznie metadane operacji, nazwy modeli oraz liczniki tokenów i czasu trwania —
/// bez treści zapytań ani danych klientów wypożyczalni.
/// </summary>
public sealed class KombajnAiUsageBridge(KombajnAiLedger ledger) : ILlmUsageSink
{
    public ValueTask RecordAsync(LlmUsageRecord record, CancellationToken cancellationToken)
    {
        // Odmowa lokalna przed wyjściem sieciowym do dostawcy (wyczerpany budżet aplikacji lub brak konfiguracji)
        // nie stanowi zewnętrznego wywołania API LLM — nie wpisujemy jej do księgi wywołań zewnętrznych Kombajn.AI,
        // aby strażnik ai_calls="forbid" nie uznał lokalnej odmowy 429 za ruch do zewnętrznego modelu.
        if (!record.Success && record.Error == LlmErrorKind.BudgetExceeded)
        {
            return ValueTask.CompletedTask;
        }

        // Bez tokenu anulowania: żądanie do dostawcy już się odbyło i musi zostać rozliczone w księdze.
        return ledger.RecordExternalAsync(Map(record));
    }

    public static KombajnAiExternalCall Map(LlmUsageRecord record) => new()
    {
        Operation = record.Operation,
        Provider = record.Provider,
        RequestModel = record.Model,
        ResponseModel = record.ProviderModelId,
        Outcome = record.Success
            ? KombajnAiExternalOutcome.Completed
            : record.Operation == "abandoned" && record.Error is null
                ? KombajnAiExternalOutcome.Cancelled
                : KombajnAiExternalOutcome.Failed,
        ErrorKind = record.Error?.ToString(),
        Streaming = record.Streaming,
        InputTokens = record.InputTokens,
        OutputTokens = record.OutputTokens,
        CachedInputTokens = record.CachedInputTokens,
        ReasoningTokens = record.ReasoningTokens,
        UsageSource = record.TokenSource switch
        {
            UsageTokenSource.Provider => KombajnAiUsageSource.Provider,
            UsageTokenSource.Estimate or UsageTokenSource.Mixed => KombajnAiUsageSource.Estimated,
            _ => KombajnAiUsageSource.Unknown,
        },
        Duration = record.Duration,
        CompletedAt = record.Timestamp == default ? null : record.Timestamp,
        AppOperationId = record.AiOperation?.Id,
    };
}
