using System.Text.Json;
using Microsoft.Extensions.AI;
using SportRental.Admin.Services.Sales;
using Ziarno;
using Ziarno.Budgets;
using Ziarno.Extraction;
using Ziarno.Polish;
using Ziarno.Tools;
using AiChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace SportRental.Admin.Services.Ai;

/// <param name="Value">Odpowiedź modelu. Sprawdź ją jeszcze raz, bo poprawki mogły się nie udać.</param>
/// <param name="Refused">Powód, który można pokazać właścicielowi.</param>
internal readonly record struct ShopTextAnswer<T>(T? Value, SaleRefused? Refused) where T : class;

/// <summary>Jedno wywołanie modelu, który pisze teksty dla sklepu: limit wydatków, ślad zużycia i zrozumiała odmowa.</summary>
internal static class ShopTextModel
{
    private static readonly string Shared = "\n\n" + PolishStyle.GenderNeutral + "\n\n" + UntrustedData.Instructions;

    internal static async Task<ShopTextAnswer<T>> AskAsync<T>(
        this IZiarno ziarno, string operation, string instructions, string data, string label, Func<T, IReadOnlyList<ExtractionIssue>> check,
        JsonSerializerOptions json, Guid tenantId, AiActor actor, ILogger logger, CancellationToken ct) where T : class
    {
        using var budget = LlmBudget.For(new BudgetSubject(tenantId.ToString("D"), actor.UserId?.ToString("D")));
        using var scope = AiOperationScope.Begin(operation, version: "ziarno-50-v1");
        try
        {
            var answer = await ziarno.ExtractAsync(
                [new AiChatMessage(ChatRole.System, instructions + Shared), new AiChatMessage(ChatRole.User, UntrustedData.Wrap(data, label))],
                check, json, new ExtractionOptions
                {
                    Tasks = [SportRentalZiarnoConfiguration.ProductVisionTask, SportRentalZiarnoConfiguration.ProductVisionSecondOpinionTask],
                    ChatOptions = new ChatOptions { Temperature = null },
                    MaxOutputTokensAfterTruncation = 16_000
                }, ct);
            if (answer.Issues.Count > 0)
                logger.LogInformation("Uwagi do tekstów {Operation}: {Issues}", operation, string.Join("; ", answer.Issues.Select(i => i.Message)));
            return new(answer.Value, null);
        }
        catch (LlmException ex) when (ex.Kind == LlmErrorKind.BudgetExceeded)
        {
            return new(null, new SaleRefused(ZiarnoBudgetMessages.FormatPolishMessage(ex)));
        }
        catch (LlmException ex)
        {
            logger.LogError(ex, "Błąd modelu przy pisaniu tekstów {Operation} ({Kind})", operation, ex.Kind);
            return new(null, new SaleRefused("Asystent AI chwilowo nie odpowiada. Spróbuj za chwilę."));
        }
    }
}
