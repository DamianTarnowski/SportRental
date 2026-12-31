using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SportRental.Admin.Services.Chat;
using Ziarno;
using Ziarno.Blazor;
using Ziarno.Budgets;
using Ziarno.Tools;

namespace SportRental.Admin.Services.Ai;

/// <summary>
/// Centralna konfiguracja frameworka <c>Ziarno</c> dla SportRental (czat z narzędziami, analiza zdjęć produktów, sesje głosowe WebRTC).
/// Wykorzystuje wyłącznie aktualne modele z rodziny GPT-6 (<c>gpt-6.1-sol-eu</c> / <c>gpt-6-luna-eu</c>) bez niestandardowego
/// parametru <c>Temperature</c> i bez ukrytych modeli zapasowych (zgodnie z regułami <c>Kombajn.AI</c>).
/// </summary>
public static class SportRentalZiarnoConfiguration
{
    public const string OpenAiProviderName = "sportrental-openai";
    public const string RealtimeProviderName = "sportrental-realtime";
    public const string SpeechProviderName = "sportrental-speech";

    public const string ChatPrimaryTask = "sportrental-chat-sol";
    public const string ChatFastTask = "sportrental-chat-luna";
    public const string ProductVisionTask = "sportrental-product-vision";
    public const string ProductVisionSecondOpinionTask = "sportrental-product-vision-luna";
    public const string GoodsVoiceTask = "sportrental-goods-voice";

    public static string RealtimeTask(string deployment) =>
        "sportrental-realtime-" + NormalizeRealtimeDeployment(deployment).ToLowerInvariant();

    public static string NormalizeRealtimeDeployment(string? configured) =>
        string.IsNullOrWhiteSpace(configured) ? "gpt-realtime-2.1" : configured.Trim();

    internal static (string? Endpoint, string? Key) SpeechAccess(IConfiguration config) =>
        string.IsNullOrWhiteSpace(config["OpenAI:SpeechEndpoint"])
            ? (config["OpenAI:RealtimeEndpoint"]?.Trim(), config["OpenAI:RealtimeApiKey"]?.Trim())
            : (config["OpenAI:SpeechEndpoint"]!.Trim(), config["OpenAI:SpeechApiKey"]?.Trim());

    public static string ResolveChatTask(string? deployment)
    {
        var normalized = OpenAiChatService.NormalizeModelName(deployment);
        return string.Equals(normalized, OpenAiChatService.FastModel, StringComparison.OrdinalIgnoreCase)
            ? ChatFastTask
            : ChatPrimaryTask;
    }

    public static IServiceCollection AddSportRentalZiarno(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.TryAddSingleton(configuration);
        services
            .AddZiarno(configuration.GetSection("Ziarno"))
            .AddOpenAI()
            .AddTokenizers();

        services.AddZiarnoBlazor();

        // Lekki agregat zużycia w pamięci procesu (D249 / ZIARNO014) do panelu statusu modeli i kosztów
        services.TryAddSingleton(static sp => new AggregateUsageSink(timeProvider: sp.GetRequiredService<TimeProvider>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILlmUsageSink, AggregateUsageSink>(static sp => sp.GetRequiredService<AggregateUsageSink>()));

        // Trwały wieloinstancyjny ledger i budżet kosztów w PostgreSQL (ziarno_usage, Europe/Warsaw)
        services.TryAddSingleton(static sp => new SportRentalZiarnoStoreHolder(
            sp.GetRequiredService<IConfiguration>(),
            sp,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetService<IHostEnvironment>()));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILlmUsageSink, SportRentalPostgresUsageSinkAdapter>());
        services.TryAddSingleton<ILlmBudget, SportRentalBudgetAdapter>();
        services.TryAddSingleton(new BudgetOptions { RequireSubject = false });

        // Audyt wywołań narzędzi, strażnik prompt injection oraz zestaw Toolbox (Ziarno.Generators + UntrustedData)
        services.TryAddSingleton<IInjectionGuard, SportRentalHeuristicInjectionGuard>();
        services.TryAddSingleton<SportRentalToolAuditSink>();
        services.TryAddSingleton<SportRentalZiarnoToolbox>();

        services.PostConfigure<ZiarnoOptions>(options => Configure(options, configuration));
        services.AddSingleton<ZiarnoAiAvailability>();
        return services;
    }

    public static void Configure(ZiarnoOptions options, IConfiguration config)
    {
        options.FailOnMissingCredentials = false;
        options.Retry.MaxRetries = 0;
        options.Tools.EmptyTurnNudge = string.Empty;

        var endpoint = config["OpenAI:Endpoint"]?.Trim();
        var apiKey = config["OpenAI:ApiKey"]?.Trim();
        var configuredProviderType = config["OpenAI:ProviderType"]?.Trim();

        var openAiProvider = GetOrAddProvider(options, OpenAiProviderName);
        openAiProvider.Type = ResolveProviderType(configuredProviderType, endpoint);
        openAiProvider.Endpoint ??= NormalizeEndpointOrDefault(endpoint);
        if (!string.IsNullOrWhiteSpace(apiKey))
            openAiProvider.ApiKey ??= apiKey;
        openAiProvider.TimeoutSeconds ??= 90;
        openAiProvider.Settings.TryAdd("Store", "false");
        openAiProvider.Settings.TryAdd("StrictTools", "false");
        openAiProvider.Settings.TryAdd("StrictSchemas", "false");

        var solPricing = new ModelPricing
        {
            InputPerMillion = 0.50m,
            CachedInputPerMillion = 0.05m,
            CacheWriteInputPerMillion = 0.625m,
            OutputPerMillion = 2.00m,
            LongContextThresholdTokens = 272_000,
            LongContextInputPerMillion = 1.00m,
            LongContextCachedInputPerMillion = 0.10m,
            LongContextCacheWriteInputPerMillion = 1.25m,
            LongContextOutputPerMillion = 4.00m,
        };

        var lunaPricing = new ModelPricing
        {
            InputPerMillion = 0.12m,
            CachedInputPerMillion = 0.012m,
            CacheWriteInputPerMillion = 0.15m,
            OutputPerMillion = 0.60m,
            LongContextThresholdTokens = 272_000,
            LongContextInputPerMillion = 0.24m,
            LongContextCachedInputPerMillion = 0.024m,
            LongContextCacheWriteInputPerMillion = 0.30m,
            LongContextOutputPerMillion = 0.90m,
        };

        options.Models.TryAdd("sportrental-sol-model", new ModelOptions
        {
            Provider = OpenAiProviderName,
            Model = OpenAiChatService.PrimaryModel,
            Reasoning = "low",
            MinReasoning = "low",
            Residency = "eu",
            MaxOutputTokens = 4096,
            Pricing = solPricing,
        });

        options.Models.TryAdd("sportrental-luna-model", new ModelOptions
        {
            Provider = OpenAiProviderName,
            Model = OpenAiChatService.FastModel,
            Reasoning = "low",
            Residency = "eu",
            MaxOutputTokens = 4096,
            Pricing = lunaPricing,
        });

        var visionModelName = OpenAiChatService.NormalizeModelName(config["OpenAI:TextDeployment"]);
        var visionAlias = string.Equals(visionModelName, OpenAiChatService.FastModel, StringComparison.OrdinalIgnoreCase)
            ? "sportrental-luna-model"
            : "sportrental-sol-model";

        options.Tasks.TryAdd(ChatPrimaryTask, new TaskOptions
        {
            Model = "sportrental-sol-model",
            Residency = "eu",
            Temperature = null,
            EmptyTurnNudge = string.Empty,
            ToolPreselection = false,
        });

        options.Tasks.TryAdd(ChatFastTask, new TaskOptions
        {
            Model = "sportrental-luna-model",
            Residency = "eu",
            Temperature = null,
            EmptyTurnNudge = string.Empty,
            ToolPreselection = false,
        });

        options.Tasks.TryAdd(ProductVisionTask, new TaskOptions
        {
            Model = visionAlias,
            Residency = "eu",
            Temperature = null,
            EmptyTurnNudge = string.Empty,
            ToolPreselection = false,
        });

        options.Tasks.TryAdd(ProductVisionSecondOpinionTask, new TaskOptions
        {
            Model = "sportrental-luna-model",
            Residency = "eu",
            Temperature = null,
            EmptyTurnNudge = string.Empty,
            ToolPreselection = false,
        });

        var realtimeEndpoint = config["OpenAI:RealtimeEndpoint"]?.Trim() ?? endpoint;
        var realtimeApiKey = config["OpenAI:RealtimeApiKey"]?.Trim() ?? apiKey;
        var realtimeProvider = GetOrAddProvider(options, RealtimeProviderName);
        realtimeProvider.Type = ResolveProviderType(config["OpenAI:RealtimeProviderType"]?.Trim(), realtimeEndpoint);
        realtimeProvider.Endpoint = NormalizeEndpointOrDefault(realtimeEndpoint);
        if (!string.IsNullOrWhiteSpace(realtimeApiKey))
            realtimeProvider.ApiKey = realtimeApiKey;
        realtimeProvider.TimeoutSeconds = 45;

        // Osobny zasób do nagrań jest opcjonalny. Bez niego transkrypcja działa na zasobie rozmów głosowych.
        var (speechEndpoint, speechKey) = SpeechAccess(config);
        if (!string.IsNullOrWhiteSpace(speechEndpoint))
        {
            var speechProvider = GetOrAddProvider(options, SpeechProviderName);
            speechProvider.Type = ResolveProviderType(null, speechEndpoint);
            speechProvider.Endpoint = NormalizeEndpointOrDefault(speechEndpoint);
            speechProvider.ApiKey = speechKey;
            speechProvider.TimeoutSeconds = 60;
            options.Models.TryAdd("sportrental-speech-model", new ModelOptions
            {
                Provider = SpeechProviderName,
                Model = config["OpenAI:SpeechDeployment"]?.Trim() is { Length: > 0 } deployment ? deployment : "gpt-transcribe",
            });
            options.Speech.SpeechToText.TryAdd(GoodsVoiceTask, new SpeechToTextTaskOptions
            {
                Model = "sportrental-speech-model",
                Language = "pl",
                Prompt = "Lista towarów w wypożyczalni sportowej: woski i smary narciarskie, skrobaki, gogle, rękawiczki. Marki: Swix, Toko, Vola, Holmenkol, Uvex.",
            });
        }

        var configuredRealtime = NormalizeRealtimeDeployment(config["OpenAI:RealtimeDeployment"]);
        foreach (var deployment in new[] { configuredRealtime, "gpt-realtime-2.1", "gpt-realtime" }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var rtTask = RealtimeTask(deployment);
            var rtModelAlias = rtTask + "-model";
            options.Models.TryAdd(rtModelAlias, new ModelOptions
            {
                Provider = RealtimeProviderName,
                Model = deployment,
            });
            options.Realtime.Tasks.TryAdd(rtTask, new RealtimeTaskOptions
            {
                Model = rtModelAlias,
                Voice = config["OpenAI:RealtimeVoice"] ?? "alloy",
                Language = "pl-PL",
                InvokeTools = false,
                MaxSessionSeconds = 330,
            });
        }
    }

    private static ProviderOptions GetOrAddProvider(ZiarnoOptions options, string name)
    {
        if (!options.Providers.TryGetValue(name, out var provider))
        {
            provider = new ProviderOptions();
            options.Providers[name] = provider;
        }
        return provider;
    }

    private static string ResolveProviderType(string? configuredType, string? endpoint)
    {
        if (!string.IsNullOrWhiteSpace(configuredType))
            return configuredType;

        if (!string.IsNullOrWhiteSpace(endpoint) &&
            !endpoint.Contains(".azure.com", StringComparison.OrdinalIgnoreCase) &&
            endpoint.Contains("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return "OpenAI";
        }

        return "AzureOpenAI";
    }

    private static string NormalizeEndpointOrDefault(string? endpoint)
    {
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            return uri.AbsoluteUri.TrimEnd('/');
        }

        return "https://unconfigured.openai.azure.com";
    }
}

/// <summary>
/// Sprawdza dostępność poświadczeń AI bez nawiązywania połączenia sieciowego na starcie aplikacji,
/// dzięki czemu brak lokalnych sekretów nie blokuje renderowania niezwiązanych komponentów Blazor.
/// </summary>
public sealed class ZiarnoAiAvailability
{
    public bool IsConfigured { get; }
    public bool IsRealtimeConfigured { get; }
    public bool IsSpeechConfigured { get; }

    public ZiarnoAiAvailability(
        IConfiguration configuration,
        ILogger<ZiarnoAiAvailability> logger)
    {
        IsConfigured = HasValidCredentials(
            configuration["OpenAI:Endpoint"],
            configuration["OpenAI:ApiKey"],
            logger,
            "Ziarno OpenAI");

        var rtEndpoint = configuration["OpenAI:RealtimeEndpoint"] ?? configuration["OpenAI:Endpoint"];
        var rtKey = configuration["OpenAI:RealtimeApiKey"] ?? configuration["OpenAI:ApiKey"];
        IsRealtimeConfigured = HasValidCredentials(rtEndpoint, rtKey, null, "Ziarno Realtime");
        var (speechEndpoint, speechKey) = SportRentalZiarnoConfiguration.SpeechAccess(configuration);
        IsSpeechConfigured = HasValidCredentials(speechEndpoint, speechKey, null, "Ziarno Speech");
    }

    private static bool HasValidCredentials(
        string? endpoint,
        string? apiKey,
        ILogger? logger,
        string label)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey))
        {
            logger?.LogInformation("{Label} is not configured; AI features are disabled.", label);
            return false;
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            logger?.LogWarning("{Label} endpoint is invalid; AI features are disabled.", label);
            return false;
        }

        return true;
    }
}
