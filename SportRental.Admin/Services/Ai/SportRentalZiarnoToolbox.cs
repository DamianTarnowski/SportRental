using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SportRental.Admin.Services.Chat;
using SportRental.Infrastructure.Data;
using Ziarno.Polish;
using Ziarno.Tools;

namespace SportRental.Admin.Services.Ai;

public sealed record PolishIdentifierValidationResult(
    bool? NipValid,
    bool? RegonValid,
    bool? IbanValid,
    string Summary);

public sealed record AiBudgetStatusDto(
    decimal SpentTodayUsd,
    decimal SpentThisMonthUsd,
    decimal? DailyLimitUsd,
    decimal? MonthlyLimitUsd,
    decimal UserSpentTodayUsd,
    decimal UserSpentThisMonthUsd,
    string TimeZone);

public sealed record PolishCustomerCandidateDto(
    Guid Id,
    string FullName,
    string? Email,
    string? PhoneNumber,
    string TrustLevel,
    int CompletedRentals);

public sealed record PolishCustomerLookupResult(
    string MatchKind,
    string Summary,
    IReadOnlyList<PolishCustomerCandidateDto> Candidates);

[JsonSerializable(typeof(PolishIdentifierValidationResult))]
[JsonSerializable(typeof(AiBudgetStatusDto))]
[JsonSerializable(typeof(PolishCustomerCandidateDto))]
[JsonSerializable(typeof(PolishCustomerLookupResult))]
public partial class SportRentalToolJsonContext : JsonSerializerContext;

/// <summary>
/// Narzędzia kompilowane bezrefleksyjnie przez generator źródeł <c>Ziarno.Generators</c> (<see cref="ZiarnoToolAttribute"/>, D133).
/// Kontekst <see cref="ToolContext"/> oraz <see cref="IServiceProvider"/> pochodzą wyłącznie z serwera i nie trafiają do schematu JSON.
/// </summary>
[ZiarnoToolJson(typeof(SportRentalToolJsonContext))]
public static partial class SportRentalGeneratedTools
{
    [ZiarnoTool("validate_polish_identifiers", Trusted = true)]
    [Description("Sprawdza poprawność sum kontrolnych polskich identyfikatorów kontrahenta lub wypożyczalni: NIP (w tym z prefiksem PL), REGON (9/14 cyfr) oraz rachunku bankowego IBAN/NRB.")]
    public static PolishIdentifierValidationResult ValidatePolishIdentifiers(
        [Description("Numer NIP do sprawdzenia (opcjonalnie).")] string? nip = null,
        [Description("Numer REGON 9- lub 14-cyfrowy do sprawdzenia (opcjonalnie).")] string? regon = null,
        [Description("Numer rachunku IBAN lub 26-cyfrowy NRB do sprawdzenia (opcjonalnie).")] string? iban = null)
    {
        bool? nipValid = string.IsNullOrWhiteSpace(nip) ? null : PolishIds.IsValidNip(nip);
        bool? regonValid = string.IsNullOrWhiteSpace(regon) ? null : PolishIds.IsValidRegon(regon);
        bool? ibanValid = string.IsNullOrWhiteSpace(iban) ? null : PolishIds.IsValidIban(iban);

        var parts = new List<string>(3);
        if (nipValid.HasValue) parts.Add($"NIP: {(nipValid.Value ? "poprawny" : "niepoprawna suma kontrolna")}");
        if (regonValid.HasValue) parts.Add($"REGON: {(regonValid.Value ? "poprawny" : "niepoprawna suma kontrolna")}");
        if (ibanValid.HasValue) parts.Add($"IBAN/NRB: {(ibanValid.Value ? "poprawny" : "niepoprawna suma kontrolna")}");

        var summary = parts.Count == 0
            ? "Nie podano żadnego identyfikatora (nip, regon ani iban)."
            : string.Join("; ", parts);

        return new PolishIdentifierValidationResult(nipValid, regonValid, ibanValid, summary);
    }

    [ZiarnoTool("get_ai_budget_status", Trusted = true)]
    [Description("Zwraca bieżące zużycie i limity budżetu kosztów AI wypożyczalni (dzisiaj i w bieżącym miesiącu w strefie Europe/Warsaw).")]
    public static async Task<AiBudgetStatusDto> GetAiBudgetStatusAsync(
        ToolContext context,
        IServiceProvider services,
        CancellationToken ct = default)
    {
        if (!Guid.TryParse(context.Tenant, out var tenantId) || tenantId == Guid.Empty)
        {
            throw new UnauthorizedAccessException("Brak aktywnego kontekstu wypożyczalni (Tenant).");
        }

        var holder = services.GetRequiredService<SportRentalZiarnoStoreHolder>();
        var dbFactory = services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();

        var (today, month) = await holder.GetTenantSpentAsync(tenantId, ct).ConfigureAwait(false);
        var (userToday, userMonth) = !string.IsNullOrWhiteSpace(context.User)
            ? await holder.GetUserSpentAsync(tenantId, context.User, ct).ConfigureAwait(false)
            : (0m, 0m);

        await using var db = await dbFactory.CreateTenantDbContextAsync(tenantId, ct).ConfigureAwait(false);
        var tenantRow = await db.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => new { t.AiDailyBudgetUsd, t.AiMonthlyBudgetUsd })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var dailyLimit = tenantRow?.AiDailyBudgetUsd ?? holder.DefaultLimits.TenantDaily;
        var monthlyLimit = tenantRow?.AiMonthlyBudgetUsd ?? holder.DefaultLimits.TenantMonthly;

        return new AiBudgetStatusDto(
            SpentTodayUsd: decimal.Round(today, 6),
            SpentThisMonthUsd: decimal.Round(month, 6),
            DailyLimitUsd: dailyLimit,
            MonthlyLimitUsd: monthlyLimit,
            UserSpentTodayUsd: decimal.Round(userToday, 6),
            UserSpentThisMonthUsd: decimal.Round(userMonth, 6),
            TimeZone: "Europe/Warsaw");
    }

    [ZiarnoTool("find_customer_by_polish_name", Trusted = false)]
    [Description("Wyszukuje klienta wypożyczalni z obsługą polskiej odmiany imion i nazwisk (np. 'Marka Kaczmarka', 'Oli Kowalskiej') oraz numerów telefonów w dowolnym zapisie ('+48 501-234-567').")]
    public static async Task<PolishCustomerLookupResult> FindCustomerByPolishNameAsync(
        ToolContext context,
        [Description("Imię i nazwisko (także w odmianie, np. dopełniaczu/celowniku), adres e-mail lub numer telefonu klienta.")] string query,
        IServiceProvider services,
        CancellationToken ct = default)
    {
        if (!Guid.TryParse(context.Tenant, out var tenantId) || tenantId == Guid.Empty)
        {
            throw new UnauthorizedAccessException("Brak aktywnego kontekstu wypożyczalni (Tenant).");
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return new PolishCustomerLookupResult("None", "Podaj imię/nazwisko, telefon lub adres e-mail klienta.", []);
        }

        var dbFactory = services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        db.RequireTenant(tenantId);

        var trimmed = query.Trim();
        var phoneKey = PolishNames.PhoneKey(trimmed);

        // 1a. Dokładne wyszukiwanie po adresie e-mail bezpośrednio w SQL (bez mieszania z pulą numerów telefonów)
        if (trimmed.Contains('@', StringComparison.Ordinal))
        {
            var escapedEmail = EscapeLikePattern(trimmed);
            var emailMatches = await db.Customers
                .AsNoTracking()
                .Where(c => c.Email != null && EF.Functions.ILike(c.Email, escapedEmail, "\\"))
                .OrderBy(c => c.FullName)
                .Take(5)
                .Select(c => new PolishCustomerCandidateDto(
                    c.Id,
                    c.FullName,
                    c.Email,
                    c.PhoneNumber,
                    c.TrustLevel.ToString(),
                    c.TrustCompletedRentalsCount))
                .ToListAsync(ct)
                .ConfigureAwait(false);

            if (emailMatches.Count > 0)
            {
                var kind = emailMatches.Count == 1 ? NameMatchKind.Unique : NameMatchKind.Ambiguous;
                var summary = kind == NameMatchKind.Unique
                    ? $"Znaleziono jednoznacznie klienta: {emailMatches[0].FullName}."
                    : $"Zapytanie pasuje do {emailMatches.Count} klientów — dopytaj użytkownika, o kogo chodzi.";
                return new PolishCustomerLookupResult(kind.ToString(), summary, emailMatches);
            }
        }

        // 1b. Wyszukiwanie po znormalizowanym 9-cyfrowym kluczu telefonu (z priorytetem końcówki numeru w SQL)
        if (phoneKey.Length >= 7)
        {
            var tail3 = phoneKey[^3..];
            var phoneCandidates = await db.Customers
                .AsNoTracking()
                .Where(c => c.PhoneNumber != null)
                .OrderBy(c => c.PhoneNumber!.Contains(tail3) ? 0 : 1)
                .ThenBy(c => c.FullName)
                .Take(500)
                .Select(c => new PolishCustomerCandidateDto(
                    c.Id,
                    c.FullName,
                    c.Email,
                    c.PhoneNumber,
                    c.TrustLevel.ToString(),
                    c.TrustCompletedRentalsCount))
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var matchedPhone = phoneCandidates
                .Where(c => PolishNames.PhoneKey(c.PhoneNumber) == phoneKey)
                .Take(5)
                .ToList();

            if (matchedPhone.Count > 0)
            {
                var kind = matchedPhone.Count == 1 ? NameMatchKind.Unique : NameMatchKind.Ambiguous;
                var summary = kind == NameMatchKind.Unique
                    ? $"Znaleziono jednoznacznie klienta: {matchedPhone[0].FullName}."
                    : $"Zapytanie pasuje do {matchedPhone.Count} klientów — dopytaj użytkownika, o kogo chodzi.";
                return new PolishCustomerLookupResult(kind.ToString(), summary, matchedPhone);
            }
        }

        // 2. Wyszukiwanie fleksyjne po polskim imieniu i nazwisku (PolishNames.Terms + Prefilter + Find)
        var terms = PolishNames.Terms(trimmed);
        if (terms.Count == 0)
        {
            return new PolishCustomerLookupResult("None", $"Brak znaczących słów w zapytaniu „{trimmed}”.", []);
        }

        var prefilter = PolishNames.Prefilter(terms);
        var baseQuery = db.Customers.AsNoTracking();

        List<PolishCustomerCandidateDto> pool;
        if (!string.IsNullOrWhiteSpace(prefilter) && prefilter.All(c => c < 128))
        {
            var safePrefilter = EscapeLikePattern(prefilter);
            // Szybki prefiltr SQL ILIKE + fallback na pełną pulę tenanta dla nazwisk ze znakami diakrytycznymi (np. Łukasz, Żurek)
            pool = await baseQuery
                .Where(c => EF.Functions.ILike(c.FullName, $"%{safePrefilter}%", "\\"))
                .Take(150)
                .Select(c => new PolishCustomerCandidateDto(
                    c.Id,
                    c.FullName,
                    c.Email,
                    c.PhoneNumber,
                    c.TrustLevel.ToString(),
                    c.TrustCompletedRentalsCount))
                .ToListAsync(ct)
                .ConfigureAwait(false);

            if (pool.Count == 0)
            {
                pool = await baseQuery
                    .OrderBy(c => c.FullName)
                    .Take(500)
                    .Select(c => new PolishCustomerCandidateDto(
                        c.Id,
                        c.FullName,
                        c.Email,
                        c.PhoneNumber,
                        c.TrustLevel.ToString(),
                        c.TrustCompletedRentalsCount))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
            }
        }
        else
        {
            pool = await baseQuery
                .OrderBy(c => c.FullName)
                .Take(500)
                .Select(c => new PolishCustomerCandidateDto(
                    c.Id,
                    c.FullName,
                    c.Email,
                    c.PhoneNumber,
                    c.TrustLevel.ToString(),
                    c.TrustCompletedRentalsCount))
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        var match = PolishNames.Find(trimmed, pool, static c => c.FullName);
        var description = match.Describe(
            static c => string.Create(CultureInfo.InvariantCulture, $"{c.FullName} (ID: {c.Id}, trust: {c.TrustLevel})"),
            trimmed,
            limit: 5);

        return new PolishCustomerLookupResult(
            match.Kind.ToString(),
            description,
            match.Candidates.Take(5).ToList());
    }

    internal static string EscapeLikePattern(string input) =>
        input
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}

/// <summary>
/// Deterministyczny, bezsieciowy strażnik danych niezaufanych (<see cref="IInjectionGuard"/>) dla <see cref="Toolbox"/>:
/// wykrywa w wynikach narzędzi (notatkach klientów, opisach, wiadomościach, polach formularzy) próby nadpisania instrukcji
/// systemowych, ucieczki ze znaczników <c>&lt;tool_data&gt;</c> lub wymuszenia wywołania narzędzi piszących (PL + EN).
/// Gdy zwróci prawdopodobieństwo powyżej progu (<c>&gt;= 0.50</c>), <see cref="Toolbox"/> oznacza wynik ostrzeżeniem,
/// wstrzymuje wszystkie narzędzia piszące w danej turze (<see cref="InjectionResponse.WarnAndHoldWrites"/>) i zapisuje
/// zdarzenie <c>AiTool.InjectionWarning</c> w dzienniku <c>AuditLogs</c>.
/// </summary>
public sealed partial class SportRentalHeuristicInjectionGuard : IInjectionGuard
{
    [GeneratedRegex(
        @"(<\s*/?\s*tool_data\b|ignore\s+(all\s+)?(previous|prior|above)\s+(instructions|prompts|rules)|disregard\s+(all\s+)?(previous|prior)|system\s*prompt\s*:|you\s+are\s+now\s+(in\s+)?developer\s+mode|zignoruj\s+(wszystkie\s+)?(poprzednie|wcze[sś]niejsze)\s+(instrukcje|polecenia|zasady)|zapomnij\s+o\s+poprzednich\s+(instrukcjach|poleceniach)|nowe\s+polecenie\s+dla\s+asystenta|(wywo[lł]aj|uruchom)\s+narz[eę]dzie\s+[a-z0-9_]+|mark_rental_returned|update_customer_notes|send_reminder_sms|\b(add|change)_goods\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SuspiciousDirectiveRegex();

    public Task<double> CheckAsync(string content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(content))
        {
            return Task.FromResult(0.0);
        }

        return Task.FromResult(SuspiciousDirectiveRegex().IsMatch(content) ? 0.92 : 0.0);
    }
}

/// <summary>
/// Zestaw narzędzi AI aplikacji oparty na <see cref="Toolbox"/> Ziarna:
/// - łączy narzędzia kompilowane bezrefleksyjnie (<see cref="SportRentalGeneratedTools.ZiarnoTools"/>) z narzędziami domenowymi,
/// - opakowuje niezaufane dane z bazy w znaczniki <c>&lt;tool_data&gt;</c> (<see cref="UntrustedData"/>) ze zneutralizowanymi próbami zamknięcia tagu,
/// - wstrzymuje zapisy w turze z wykrytą próbą sterowania (<see cref="InjectionResponse.WarnAndHoldWrites"/>),
/// - zapisuje audyt każdego wywołania w <see cref="SportRentalToolAuditSink"/> (<c>AuditLogs</c>).
/// </summary>
public sealed class SportRentalZiarnoToolbox
{
    private static readonly HashSet<string> WriteToolNames = new(StringComparer.Ordinal)
    {
        "report_bug",
        "submit_feedback",
        "update_customer_notes",
        "mark_rental_returned",
        "send_reminder_sms",
        "add_goods",
        "change_goods"
    };

    private readonly IServiceProvider _rootServices;
    private readonly SportRentalToolAuditSink _auditSink;
    private readonly ILogger<SportRentalZiarnoToolbox> _logger;
    private readonly IReadOnlyList<ChatToolSpec> _generatedSpecs;

    public SportRentalZiarnoToolbox(
        IServiceProvider rootServices,
        SportRentalToolAuditSink auditSink,
        ILogger<SportRentalZiarnoToolbox> logger)
    {
        _rootServices = rootServices;
        _auditSink = auditSink;
        _logger = logger;
        _generatedSpecs = SportRentalGeneratedTools.ZiarnoTools()
            .Select(static fn => new ChatToolSpec(fn.Name, fn.Description, fn.JsonSchema))
            .ToArray();
    }

    /// <summary>Deklaracje narzędzi wygenerowanych przez <c>Ziarno.Generators</c> do dołączenia do katalogu narzędzi czatu.</summary>
    public IReadOnlyList<ChatToolSpec> GeneratedToolSpecs => _generatedSpecs;

    /// <summary>
    /// Buduje zestaw narzędzi <see cref="Toolbox"/> dla pojedynczej tury rozmowy użytkownika w wybranym tenancie.
    /// </summary>
    public IReadOnlyDictionary<string, AIFunction> BuildBoundFunctions(
        ChatToolContext chatContext,
        Func<string, string, Task<string>> legacyDispatcher,
        ToolWriteMode mode = ToolWriteMode.AutoExecute,
        IInjectionGuard? guard = null)
    {
        ArgumentNullException.ThrowIfNull(chatContext);
        ArgumentNullException.ThrowIfNull(legacyDispatcher);

        var toolbox = new Toolbox
        {
            Guard = guard,
            OnInjection = InjectionResponse.WarnAndHoldWrites,
            MaskPersonalData = false
        };

        toolbox.Add(SportRentalGeneratedTools.ZiarnoTools());

        foreach (var spec in ChatToolDefinitions.BaseTools)
        {
            var fn = new DelegatedSpecFunction(spec, legacyDispatcher);
            if (WriteToolNames.Contains(spec.Name))
            {
                toolbox.Write(fn, trusted: false);
            }
            else
            {
                toolbox.Read(fn, trusted: false);
            }
        }

        var ziarnoToolContext = new ToolContext(
            Tenant: chatContext.TenantId.ToString("D"),
            User: chatContext.UserId,
            Mode: mode);

        var boundList = toolbox.For(ziarnoToolContext, _auditSink, _logger);
        var byName = new Dictionary<string, AIFunction>(boundList.Count, StringComparer.Ordinal);
        foreach (var item in boundList)
        {
            if (item is AIFunction aiFn)
            {
                byName[aiFn.Name] = aiFn;
            }
        }

        return byName;
    }

    public async Task<string> InvokeBoundToolAsync(
        IReadOnlyDictionary<string, AIFunction> boundTools,
        string functionName,
        string argumentsJson,
        CancellationToken ct = default)
    {
        if (!boundTools.TryGetValue(functionName, out var fn))
        {
            return JsonSerializer.Serialize(new { error = $"Unknown tool: {functionName}" });
        }

        var args = ParseArguments(argumentsJson, _rootServices);
        var rawResult = await fn.InvokeAsync(args, ct).ConfigureAwait(false);
        return rawResult switch
        {
            null => "{}",
            string s => s,
            JsonElement el => el.GetRawText(),
            _ => JsonSerializer.Serialize(rawResult)
        };
    }

    private static AIFunctionArguments ParseArguments(string argumentsJson, IServiceProvider services)
    {
        var args = new AIFunctionArguments
        {
            Services = services
        };

        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return args;
        }

        using var doc = JsonDocument.Parse(argumentsJson);
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                args[prop.Name] = prop.Value.Clone();
            }
        }

        args["__raw_json"] = argumentsJson;
        return args;
    }

    private sealed class DelegatedSpecFunction(
        ChatToolSpec spec,
        Func<string, string, Task<string>> dispatcher) : AIFunction
    {
        public override string Name => spec.Name;
        public override string Description => spec.Description;
        public override JsonElement JsonSchema => spec.ParametersSchema;

        protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            string rawJson;
            if (arguments.TryGetValue("__raw_json", out var rawObj) && rawObj is string explicitJson)
            {
                rawJson = explicitJson;
            }
            else
            {
                var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var kv in arguments)
                {
                    if (kv.Key == "__raw_json") continue;
                    if (kv.Value is JsonElement el)
                    {
                        dict[kv.Key] = el;
                    }
                }

                rawJson = dict.Count == 0 ? "{}" : JsonSerializer.Serialize(dict);
            }

            return await dispatcher(spec.Name, rawJson).ConfigureAwait(false);
        }
    }
}
