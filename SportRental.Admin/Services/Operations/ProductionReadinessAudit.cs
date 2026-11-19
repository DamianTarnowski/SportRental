using SportRental.Admin.Api;

namespace SportRental.Admin.Services.Operations;

public sealed record ProductionReadinessFinding(
    string Code,
    string Severity,
    string Message);

public sealed record ProductionReadinessReport(
    bool IsProductionEnvironment,
    bool IsReadyForCommercialTraffic,
    string StripeMode,
    bool LegalOperatorComplete,
    bool PublicBaseUrlConfigured,
    bool CanonicalHostConfigured,
    bool SmtpEnabled,
    string SmsProvider,
    bool TelemetryConfigured,
    IReadOnlyList<ProductionReadinessFinding> Findings);

/// <summary>
/// Bezsekretny audyt gotowości konfiguracyjnej środowiska produkcyjnego.
/// Nigdy nie loguje ani nie zwraca wartości kluczy, haseł ani connection stringów —
/// ocenia wyłącznie ich obecność, tryb pracy (live/test) oraz spójność adresów publicznych.
/// </summary>
public static class ProductionReadinessAudit
{
    public static ProductionReadinessReport Evaluate(
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        var isProduction = environment.IsProduction();
        var findings = new List<ProductionReadinessFinding>();

        // 0. Azure Key Vault (informacyjnie, jeśli nie ustawiono URL w Production)
        if (string.IsNullOrWhiteSpace(configuration["KeyVault:Url"]))
        {
            findings.Add(new ProductionReadinessFinding(
                "keyvault.url.missing",
                "Info",
                "KeyVault:Url nie jest ustawione — sekrety pochodzą wyłącznie ze zmiennych środowiskowych / App Settings zamiast Azure Key Vault."));
        }

        // 1. Dokumenty prawne i dane Operatora (/terms, /privacy)
        var legalInfo = Endpoints.BuildLegalInfo(configuration);
        if (!legalInfo.IsOperatorDataComplete)
        {
            findings.Add(new ProductionReadinessFinding(
                "legal.operator.incomplete",
                "Warning",
                "Brak kompletu publicznych danych Operatora (Legal:OperatorName/Address/Email/Phone/Nip|Krs) — /terms i /privacy wyświetlają baner wersji roboczej."));
        }

        // 2. Publiczny adres bazowy i domena kanoniczna
        var explicitPublicBaseUrl = FirstNonEmpty(
            configuration["App:PublicBaseUrl"],
            configuration["ClientApp:PublicBaseUrl"],
            configuration["Admin:PublicBaseUrl"],
            configuration["App:BaseUrl"]);
        var canonicalHost = ClientAppUrlResolver.ResolveCanonicalHost(configuration);
        var publicBaseUrlConfigured = !string.IsNullOrWhiteSpace(explicitPublicBaseUrl) || !string.IsNullOrWhiteSpace(canonicalHost);

        if (!publicBaseUrlConfigured)
        {
            findings.Add(new ProductionReadinessFinding(
                "domain.public_base_url.missing",
                "Warning",
                "Nie ustawiono jawnie App:PublicBaseUrl ani App:CanonicalHost — aplikacja polega wyłącznie na fallbacku WEBSITE_HOSTNAME (*.azurewebsites.net)."));
        }

        if (string.IsNullOrWhiteSpace(canonicalHost))
        {
            findings.Add(new ProductionReadinessFinding(
                "domain.canonical_host.missing",
                "Info",
                "App:CanonicalHost nie jest ustawione — przekierowanie kanoniczne 301 (apex/www/azurewebsites) pozostaje nieaktywne."));
        }

        // 3. Stripe: tryb klucza, webhook oraz spójność ewentualnych nadpisanych URL-i powrotnych
        var stripeSecret = configuration["Stripe:SecretKey"]?.Trim();
        var stripePublishable = configuration["Stripe:PublishableKey"]?.Trim();
        var stripeMode = ClassifyStripeMode(stripeSecret, stripePublishable);

        if (stripeMode == "unconfigured")
        {
            findings.Add(new ProductionReadinessFinding(
                "stripe.unconfigured",
                "Warning",
                "Brak skonfigurowanego klucza Stripe:SecretKey — płatności online są wyłączone."));
        }
        else if (stripeMode == "test")
        {
            findings.Add(new ProductionReadinessFinding(
                "stripe.test_mode",
                "Warning",
                "Stripe działa na kluczach testowych (sk_test_/pk_test_) — przed ruchem komercyjnym podmień sekrety na klucze LIVE (sk_live_/pk_live_)."));
        }
        else if (stripeMode == "mixed")
        {
            findings.Add(new ProductionReadinessFinding(
                "stripe.mode_mismatch",
                "Warning",
                "Niespójne klucze Stripe:SecretKey i Stripe:PublishableKey (mieszanka trybu live i test)."));
        }

        if (stripeMode != "unconfigured" && string.IsNullOrWhiteSpace(configuration["Stripe:WebhookSecret"]))
        {
            findings.Add(new ProductionReadinessFinding(
                "stripe.webhook_secret.missing",
                "Warning",
                "Brak Stripe:WebhookSecret — weryfikacja podpisu webhooków płatności Stripe odrzuci przychodzące powiadomienia."));
        }

        var expectedHost = canonicalHost ?? TryExtractHost(explicitPublicBaseUrl);
        if (!string.IsNullOrWhiteSpace(expectedHost))
        {
            CheckStripeRedirectHost(configuration["Stripe:SuccessUrl"], "Stripe:SuccessUrl", expectedHost, findings);
            CheckStripeRedirectHost(configuration["Stripe:CancelUrl"], "Stripe:CancelUrl", expectedHost, findings);
        }

        // 4. Poczta transakcyjna SMTP (zgodnie z SmtpEmailSender.cs)
        var smtpEnabledFlag = configuration.GetValue<bool?>("Email:Smtp:Enabled") ?? false;
        var smtpHost = configuration["Email:Smtp:Host"]?.Trim();
        var smtpSender = configuration["Email:Smtp:SenderEmail"]?.Trim();
        var smtpUsername = configuration["Email:Smtp:Username"]?.Trim();
        var smtpPassword = configuration["Email:Smtp:Password"];
        var smtpEnabled = smtpEnabledFlag && !string.IsNullOrWhiteSpace(smtpHost);

        if (!smtpEnabled)
        {
            findings.Add(new ProductionReadinessFinding(
                "email.smtp.disabled",
                "Warning",
                "Email:Smtp:Enabled nie jest aktywne lub brak Email:Smtp:Host — maile transakcyjne (potwierdzenia kont, umowy, przypomnienia) trafiają do NoOpEmailSender."));
        }
        else
        {
            var isLocalSender = string.IsNullOrWhiteSpace(smtpSender)
                || !smtpSender.Contains('@')
                || smtpSender.EndsWith("@localhost", StringComparison.OrdinalIgnoreCase);
            var hasBrokenCredentials = !string.IsNullOrWhiteSpace(smtpUsername) && string.IsNullOrWhiteSpace(smtpPassword);

            if (isLocalSender || hasBrokenCredentials)
            {
                findings.Add(new ProductionReadinessFinding(
                    "email.smtp.incomplete",
                    "Warning",
                    "Konfiguracja SMTP jest niepełna (brak domenowego Email:Smtp:SenderEmail lub brak Email:Smtp:Password przy ustawionym Email:Smtp:Username)."));
            }
        }

        // 5. SMS (1:1 z SmsSenderRouter.cs: pusty provider spada na SerwerSms; aliasy console/consolesms)
        var smsProvider = EvaluateSmsProvider(configuration, findings);

        // 6. Zewnętrzna telemetria OTLP (binaria hosta zawierają OpenTelemetry.Exporter.OpenTelemetryProtocol)
        var telemetryConfigured = !string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        if (!telemetryConfigured)
        {
            findings.Add(new ProductionReadinessFinding(
                "observability.otlp.not_configured",
                "Info",
                "Brak OTEL_EXPORTER_OTLP_ENDPOINT — śledzenie OpenTelemetry nie jest eksportowane na zewnątrz (logi i błędy pozostają lokalnie w App Service i tabeli błędów)."));
        }

        var hasBlockingWarnings = findings.Any(f => string.Equals(f.Severity, "Warning", StringComparison.OrdinalIgnoreCase));

        return new ProductionReadinessReport(
            IsProductionEnvironment: isProduction,
            IsReadyForCommercialTraffic: !hasBlockingWarnings,
            StripeMode: stripeMode,
            LegalOperatorComplete: legalInfo.IsOperatorDataComplete,
            PublicBaseUrlConfigured: publicBaseUrlConfigured,
            CanonicalHostConfigured: !string.IsNullOrWhiteSpace(canonicalHost),
            SmtpEnabled: smtpEnabled,
            SmsProvider: smsProvider,
            TelemetryConfigured: telemetryConfigured,
            Findings: findings);
    }

    public static void LogStartupSummary(
        ProductionReadinessReport report,
        ILogger logger)
    {
        if (!report.IsProductionEnvironment)
        {
            return;
        }

        logger.LogInformation(
            "Production readiness audit: CommercialReady={CommercialReady}, LegalComplete={LegalComplete}, PublicBaseUrl={PublicBaseUrl}, CanonicalHost={CanonicalHost}, StripeMode={StripeMode}, SmtpEnabled={SmtpEnabled}, SmsProvider={SmsProvider}, OtlpTelemetry={Telemetry}, Findings={FindingsCount}",
            report.IsReadyForCommercialTraffic,
            report.LegalOperatorComplete,
            report.PublicBaseUrlConfigured,
            report.CanonicalHostConfigured,
            report.StripeMode,
            report.SmtpEnabled,
            report.SmsProvider,
            report.TelemetryConfigured,
            report.Findings.Count);

        foreach (var finding in report.Findings)
        {
            if (string.Equals(finding.Severity, "Warning", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Production readiness [{Code}]: {Message}", finding.Code, finding.Message);
            }
            else
            {
                logger.LogInformation("Production readiness [{Code}]: {Message}", finding.Code, finding.Message);
            }
        }
    }

    private static string EvaluateSmsProvider(
        IConfiguration configuration,
        List<ProductionReadinessFinding> findings)
    {
        var rawProvider = configuration["Sms:Provider"]?.Trim();
        var effectiveProvider = string.IsNullOrWhiteSpace(rawProvider) ? "SerwerSms" : rawProvider;

        switch (effectiveProvider.ToLowerInvariant())
        {
            case "console":
            case "consolesms":
                findings.Add(new ProductionReadinessFinding(
                    "sms.provider.console",
                    "Warning",
                    $"Sms:Provider='{effectiveProvider}' — powiadomienia SMS trafiają wyłącznie do logów i nie są wysyłane do klientów."));
                return "Console";

            case "smsapi":
            case "smsapi.pl":
            {
                var isEnabled = configuration.GetValue<bool?>("smsApi:isEnabled") ?? false;
                var hasToken = !string.IsNullOrWhiteSpace(configuration["smsApi:authToken"]);
                if (!isEnabled || !hasToken)
                {
                    findings.Add(new ProductionReadinessFinding(
                        "sms.credentials.incomplete",
                        "Warning",
                        "Sms:Provider=SmsApi wymaga smsApi:isEnabled=true oraz niepustego tokenu smsApi:authToken w Key Vault — inaczej SMS-y są wyciszone ([SMS-DISABLED])."));
                }

                return "SmsApi";
            }

            case "serwersms":
            case "serwersms.pl":
            case "serwersmsender":
            case "serwersms-sender":
            case "serwer":
            {
                var isEnabled = configuration.GetValue<bool?>("SerwerSms:IsEnabled") ?? false;
                var testMode = configuration.GetValue<bool?>("SerwerSms:TestMode") ?? false;
                var hasCreds = !string.IsNullOrWhiteSpace(configuration["SerwerSms:Username"])
                    && !string.IsNullOrWhiteSpace(configuration["SerwerSms:Password"]);

                if (!isEnabled || !hasCreds)
                {
                    findings.Add(new ProductionReadinessFinding(
                        "sms.credentials.incomplete",
                        "Warning",
                        "Aktywny dostawca SerwerSms wymaga SerwerSms:IsEnabled=true oraz poświadczeń SerwerSms:Username/Password — inaczej SMS-y nie zostaną wysłane."));
                }
                else if (testMode)
                {
                    findings.Add(new ProductionReadinessFinding(
                        "sms.test_mode",
                        "Warning",
                        "SerwerSms:TestMode=true — powiadomienia SMS są wyłącznie symulowane."));
                }

                return "SerwerSms";
            }

            default:
                findings.Add(new ProductionReadinessFinding(
                    "sms.provider.unknown",
                    "Warning",
                    $"Nieznany Sms:Provider='{effectiveProvider}' (router spadnie awaryjnie na SerwerSms). Ustaw jawnie 'SmsApi' lub 'SerwerSms'."));
                return effectiveProvider;
        }
    }

    private static string ClassifyStripeMode(string? secretKey, string? publishableKey)
    {
        var hasSecret = !string.IsNullOrWhiteSpace(secretKey);
        var hasPublishable = !string.IsNullOrWhiteSpace(publishableKey);
        if (!hasSecret && !hasPublishable)
        {
            return "unconfigured";
        }

        var secretLive = secretKey is not null &&
            (secretKey.StartsWith("sk_live_", StringComparison.OrdinalIgnoreCase) ||
             secretKey.StartsWith("rk_live_", StringComparison.OrdinalIgnoreCase));
        var secretTest = secretKey is not null &&
            (secretKey.StartsWith("sk_test_", StringComparison.OrdinalIgnoreCase) ||
             secretKey.StartsWith("rk_test_", StringComparison.OrdinalIgnoreCase));

        var pubLive = publishableKey is not null && publishableKey.StartsWith("pk_live_", StringComparison.OrdinalIgnoreCase);
        var pubTest = publishableKey is not null && publishableKey.StartsWith("pk_test_", StringComparison.OrdinalIgnoreCase);

        if ((secretLive && pubTest) || (secretTest && pubLive))
        {
            return "mixed";
        }

        if (secretLive || (!hasSecret && pubLive))
        {
            return "live";
        }

        if (secretTest || (!hasSecret && pubTest))
        {
            return "test";
        }

        return hasSecret ? "custom" : "unconfigured";
    }

    private static void CheckStripeRedirectHost(
        string? configuredUrl,
        string keyName,
        string expectedHost,
        List<ProductionReadinessFinding> findings)
    {
        if (string.IsNullOrWhiteSpace(configuredUrl))
        {
            return;
        }

        var configuredHost = TryExtractHost(configuredUrl);
        if (!string.IsNullOrWhiteSpace(configuredHost) &&
            !string.Equals(configuredHost, expectedHost, StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new ProductionReadinessFinding(
                "stripe.redirect_host_mismatch",
                "Warning",
                $"{keyName} wskazuje na host '{configuredHost}' zamiast skonfigurowanej domeny '{expectedHost}' — usuń stary wpis z Key Vault, aby Stripe wracał na właściwą domenę z ciasteczkiem sesji."));
        }
    }

    private static string? TryExtractHost(string? rawUri) =>
        !string.IsNullOrWhiteSpace(rawUri) && Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out var uri)
            ? uri.Host
            : null;

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }
}
