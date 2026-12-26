using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Storage;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;
using SportRental.Shared.Models;
using SportRental.Shared.Validation;

namespace SportRental.Admin.Services.Invoices.Ksef;

/// <summary>
/// Oczekiwana odmowa biznesowa operacji KSeF 2.0 (parowana z <c>ReportRefusal</c> w endpointach HTTP).
/// </summary>
public sealed class KsefBusinessRefusalException(string code, string message, int httpStatusCode = 409)
    : InvalidOperationException(message)
{
    public string Code { get; } = code;
    public int HttpStatusCode { get; } = httpStatusCode;
}

public interface IKsefSubmissionService
{
    Task<KsefConfigSummaryDto> GetConfigSummaryAsync(Guid tenantId, CancellationToken ct = default);

    Task<KsefConfigSummaryDto> SaveConfigAsync(
        Guid tenantId,
        SaveKsefConfigRequest request,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default);

    Task<KsefConnectionTestResultDto> TestConnectionAsync(
        Guid tenantId,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default);

    Task<KsefSubmissionResultDto> SubmitInvoiceAsync(
        Guid invoiceId,
        Guid tenantId,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default);

    /// <summary>
    /// Jeśli wypożyczalnia (nie-demo) ma włączone <c>AutoSendOnIssue</c> oraz zapisany token KSeF,
    /// wysyła nowo wystawioną fakturę do KSeF 2.0. Zwraca <see langword="null"/>, gdy auto-wysyłka jest wyłączona.
    /// </summary>
    Task<KsefSubmissionResultDto?> TryAutoSendIfEnabledAsync(
        Guid invoiceId,
        Guid tenantId,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default);

    Task<KsefSubmissionResultDto> RefreshInvoiceStatusAsync(
        Guid invoiceId,
        Guid tenantId,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default);

    Task<(byte[] XmlBytes, string FileName)?> GetStoredUpoAsync(
        Guid invoiceId,
        Guid tenantId,
        CancellationToken ct = default);

    Task<int> PollPendingInvoicesAsync(CancellationToken ct = default);
}

/// <summary>
/// Wielotenantowy serwis zarządzania konfiguracją KSeF 2.0, szyfrowaniem tokenów (<c>enc:v1:...</c>),
/// wysyłką faktur FA(3) w sesji online, odświeżaniem statusów oraz prywatnym archiwum dokumentów UPO XML.
/// Wszystkie wywołania HTTP do KSeF odbywają się wyłącznie poza transakcjami bazy danych.
/// </summary>
public sealed class KsefSubmissionService : IKsefSubmissionService
{
    private const string EncryptedPrefix = "enc:v1:";
    private const string ProtectorPurposePrefix = "SportRental.Ksef.Token.v1:";

    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly IKsefInvoiceExportService _exportService;
    private readonly IKsefV2ApiClient _apiClient;
    private readonly IFileStorage _fileStorage;
    private readonly IAuditLogger _auditLogger;
    private readonly IDataProtectionProvider _dataProtection;
    private readonly ILogger<KsefSubmissionService> _logger;

    public KsefSubmissionService(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        IKsefInvoiceExportService exportService,
        IKsefV2ApiClient apiClient,
        IFileStorage fileStorage,
        IAuditLogger auditLogger,
        ILogger<KsefSubmissionService> logger,
        IDataProtectionProvider? dataProtection = null)
    {
        _dbFactory = dbFactory;
        _exportService = exportService;
        _apiClient = apiClient;
        _fileStorage = fileStorage;
        _auditLogger = auditLogger;
        _logger = logger;
        _dataProtection = dataProtection ?? DataProtectionProvider.Create("SportRental.Ksef");
    }

    public async Task<KsefConfigSummaryDto> GetConfigSummaryAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new UnauthorizedAccessException("Wymagany kontekst wypożyczalni (TenantId).");

        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var tenant = await db.Tenants.AsNoTracking().IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            ?? throw new KeyNotFoundException("Nie znaleziono wypożyczalni.");

        var company = await db.CompanyInfos.AsNoTracking()
            .FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
        var config = await db.KsefConfigs.AsNoTracking()
            .FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);

        return BuildSummary(config, company?.NIP, tenant.IsDemo);
    }

    public async Task<KsefConfigSummaryDto> SaveConfigAsync(
        Guid tenantId,
        SaveKsefConfigRequest request,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new UnauthorizedAccessException("Wymagany kontekst wypożyczalni (TenantId).");

        if (!Enum.TryParse<KsefEnvironment>(request.Environment?.Trim(), ignoreCase: true, out var environment))
        {
            throw new KsefBusinessRefusalException(
                "ksef.invalid_environment",
                "Nieprawidłowe środowisko KSeF. Dozwolone wartości: Disabled, Test, Demo, Production.",
                httpStatusCode: 400);
        }

        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var tenant = await db.Tenants.AsNoTracking().IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.Id == tenantId, ct)
            ?? throw new KeyNotFoundException("Nie znaleziono wypożyczalni.");

        if (tenant.IsDemo && (environment != KsefEnvironment.Disabled || !string.IsNullOrWhiteSpace(request.Token)))
        {
            throw new KsefBusinessRefusalException(
                "ksef.demo.forbidden",
                "Wysyłka do API KSeF 2.0 i zapisywanie tokenów KSeF są zablokowane w piaskownicy demonstracyjnej.",
                httpStatusCode: 403);
        }

        var config = await db.KsefConfigs.FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
        var now = DateTime.UtcNow;
        if (config is null)
        {
            config = new KsefConfig
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                CreatedAtUtc = now
            };
            db.KsefConfigs.Add(config);
        }

        config.Environment = environment;
        config.AutoSendOnIssue = environment != KsefEnvironment.Disabled && request.AutoSendOnIssue;
        config.UpdatedAtUtc = now;

        if (request.ClearToken)
        {
            config.EncryptedToken = null;
            config.TokenMaskedPreview = null;
        }
        else if (!string.IsNullOrWhiteSpace(request.Token))
        {
            var trimmed = request.Token.Trim();
            if (trimmed.Length < 10)
            {
                throw new KsefBusinessRefusalException(
                    "ksef.invalid_token",
                    "Token KSeF jest za krótki — wklej pełny token wygenerowany w Aplikacji Podatnika KSeF 2.0.",
                    httpStatusCode: 400);
            }

            config.EncryptedToken = ProtectToken(tenantId, trimmed);
            config.TokenMaskedPreview = MaskToken(trimmed);
        }

        await db.SaveChangesAsync(ct);

        await _auditLogger.LogTenantActionAsync(
            tenantId: tenantId,
            action: "Ksef.ConfigUpdated",
            entityType: "KsefConfig",
            entityId: config.Id,
            message: $"Zapisano konfigurację KSeF 2.0: środowisko={config.Environment}, token={(!string.IsNullOrWhiteSpace(config.EncryptedToken) ? "ustawiony" : "brak")}, autoSend={config.AutoSendOnIssue}",
            actorUserId: actorUserId,
            actorName: actorName,
            cancellationToken: ct);

        var company = await db.CompanyInfos.AsNoTracking()
            .FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
        return BuildSummary(config, company?.NIP, tenant.IsDemo);
    }

    public async Task<KsefConnectionTestResultDto> TestConnectionAsync(
        Guid tenantId,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new UnauthorizedAccessException("Wymagany kontekst wypożyczalni (TenantId).");

        KsefConfig? config;
        CompanyInfo? company;
        bool isDemo;

        await using (var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct))
        {
            isDemo = await db.Tenants.AsNoTracking().IgnoreQueryFilters()
                .Where(t => t.Id == tenantId)
                .Select(t => (bool?)t.IsDemo)
                .FirstOrDefaultAsync(ct) ?? true;
            if (isDemo)
            {
                throw new KsefBusinessRefusalException(
                    "ksef.demo.forbidden",
                    "Testowanie połączenia z zewnętrznym API KSeF 2.0 jest wyłączone w piaskownicy demonstracyjnej.",
                    httpStatusCode: 403);
            }

            config = await db.KsefConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
            company = await db.CompanyInfos.AsNoTracking().FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
        }

        if (config is null || config.Environment == KsefEnvironment.Disabled)
        {
            throw new KsefBusinessRefusalException(
                "ksef.not_configured",
                "Wybierz środowisko KSeF (Sandbox Test, Demo lub Produkcja) i zapisz konfigurację przed testem połączenia.",
                httpStatusCode: 409);
        }

        var baseUrl = _apiClient.ResolveBaseUrl(config.Environment);
        var checkedAt = DateTime.UtcNow;
        var publicKeysLoaded = false;
        var challengeReceived = false;
        var tokenAuthenticated = false;
        bool success;
        string message;

        try
        {
            var certs = await _apiClient.GetPublicKeyCertificatesAsync(config.Environment, ct);
            publicKeysLoaded = certs.Count > 0;

            var challenge = await _apiClient.RequestChallengeAsync(config.Environment, ct);
            challengeReceived = !string.IsNullOrWhiteSpace(challenge.Challenge);

            var sellerNip = NormalizeDigits(company?.NIP);
            var hasToken = !string.IsNullOrWhiteSpace(config.EncryptedToken);

            if (hasToken && PolishNipValidator.IsValid(sellerNip))
            {
                var plainToken = UnprotectToken(tenantId, config.EncryptedToken!);
                // bypassCache: true — test łączności zawsze sprawdza żywe uwierzytelnienie tokenu w bramce MF
                _ = await _apiClient.AuthenticateWithKsefTokenAsync(config.Environment, sellerNip, plainToken, bypassCache: true, ct: ct);
                tokenAuthenticated = true;
                success = true;
                message = $"Połączenie i uwierzytelnienie tokenem KSeF 2.0 ({config.Environment}) zakończone sukcesem.";
            }
            else if (hasToken)
            {
                success = false;
                message = "Bramka KSeF odpowiada (certyfikaty i challenge OK), ale NIP sprzedawcy w Ustawieniach firmy jest pusty lub nieprawidłowy.";
            }
            else
            {
                success = true;
                message = $"Bramka KSeF 2.0 ({config.Environment}) odpowiada poprawnie (certyfikaty MF + challenge OK). Dodaj token KSeF, aby włączyć wysyłkę faktur.";
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            success = false;
            message = ex is TaskCanceledException
                ? "Przekroczono czas odpowiedzi bramki KSeF (timeout HTTP)."
                : Truncate(ex.Message, 480);
            _logger.LogWarning(ex, "KSeF connection test failed for tenant {TenantId} ({Environment})", tenantId, config.Environment);
        }

        await using (var updateDb = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct))
        {
            var tracked = await updateDb.KsefConfigs.FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
            if (tracked is not null)
            {
                tracked.LastConnectionCheckUtc = checkedAt;
                tracked.LastConnectionOk = success;
                tracked.LastConnectionMessage = Truncate(message, 500);
                tracked.UpdatedAtUtc = checkedAt;
                await updateDb.SaveChangesAsync(ct);
            }
        }

        await _auditLogger.LogTenantActionAsync(
            tenantId: tenantId,
            action: "Ksef.ConnectionTested",
            entityType: "KsefConfig",
            entityId: config.Id,
            message: $"Test KSeF ({config.Environment}): success={success}, auth={tokenAuthenticated}",
            actorUserId: actorUserId,
            actorName: actorName,
            cancellationToken: ct);

        return new KsefConnectionTestResultDto(
            Success: success,
            Environment: config.Environment.ToString(),
            BaseUrl: baseUrl,
            PublicKeysLoaded: publicKeysLoaded,
            ChallengeReceived: challengeReceived,
            TokenAuthenticated: tokenAuthenticated,
            Message: message,
            CheckedAtUtc: checkedAt);
    }

    public async Task<KsefSubmissionResultDto> SubmitInvoiceAsync(
        Guid invoiceId,
        Guid tenantId,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new UnauthorizedAccessException("Wymagany kontekst wypożyczalni (TenantId).");

        Invoice invoice;
        KsefConfig? config;
        CompanyInfo? company;

        await using (var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct))
        {
            var isDemo = await db.Tenants.AsNoTracking().IgnoreQueryFilters()
                .Where(t => t.Id == tenantId)
                .Select(t => (bool?)t.IsDemo)
                .FirstOrDefaultAsync(ct) ?? true;
            if (isDemo)
            {
                throw new KsefBusinessRefusalException(
                    "ksef.demo.forbidden",
                    "Wysyłka faktur do API KSeF 2.0 jest zablokowana w piaskownicy demonstracyjnej (użyj eksportu XML FA(3)).",
                    httpStatusCode: 403);
            }

            invoice = await db.Invoices.AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
                ?? throw new KeyNotFoundException("Nie znaleziono faktury VAT.");

            if (invoice.Status == InvoiceStatus.Cancelled)
            {
                throw new KsefBusinessRefusalException(
                    "ksef.cancelled_invoice",
                    "Nie można wysłać anulowanej faktury VAT do KSeF.",
                    httpStatusCode: 409);
            }

            if (invoice.KsefStatus == KsefSubmissionStatus.Accepted && !string.IsNullOrWhiteSpace(invoice.KsefNumber))
            {
                return ToResultDto(invoice);
            }

            if (invoice.KsefStatus == KsefSubmissionStatus.Pending &&
                !string.IsNullOrWhiteSpace(invoice.KsefSessionReferenceNumber) &&
                !string.IsNullOrWhiteSpace(invoice.KsefInvoiceReferenceNumber))
            {
                // Idempotencja: faktura jest już w trakcie przetwarzania — odśwież status zamiast duplikować wysyłkę.
                return await RefreshInvoiceStatusAsync(invoiceId, tenantId, actorUserId, actorName, ct);
            }

            config = await db.KsefConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
            company = await db.CompanyInfos.AsNoTracking().FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
        }

        if (config is null || config.Environment == KsefEnvironment.Disabled || string.IsNullOrWhiteSpace(config.EncryptedToken))
        {
            throw new KsefBusinessRefusalException(
                "ksef.not_configured",
                "Skonfiguruj środowisko KSeF 2.0 (Sandbox/Demo/Produkcja) i token autoryzacyjny w Ustawieniach firmy przed wysyłką.",
                httpStatusCode: 409);
        }

        var sellerNip = ResolveSellerNip(invoice, company);
        if (!PolishNipValidator.IsValid(sellerNip))
        {
            throw new KsefBusinessRefusalException(
                "ksef.invalid_seller_nip",
                "Uzupełnij poprawny 10-cyfrowy NIP sprzedawcy w Ustawieniach firmy przed wysyłką do KSeF.",
                httpStatusCode: 422);
        }

        // Wygenerowanie oficjalnego XML FA(3) i pełna walidacja pól (poza transakcją sieciową).
        var (xmlBytes, _, invoiceNumber) = await _exportService.GenerateKsefFa3XmlAsync(invoiceId, tenantId, ct);
        var plainToken = UnprotectToken(tenantId, config.EncryptedToken);

        // C1: Atomowe przejęcie faktury przed jakimkolwiek wywołaniem HTTP do KSeF (eliminuje podwójną wysyłkę z dwóch kart/wątków).
        var claimNowUtc = DateTime.UtcNow;
        var staleClaimCutoff = claimNowUtc.AddMinutes(-10);
        var claimed = await TryClaimInvoiceForSubmissionAsync(invoiceId, tenantId, config.Environment, claimNowUtc, staleClaimCutoff, ct);
        if (!claimed)
        {
            await using var checkDb = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
            var current = await checkDb.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
                ?? throw new KeyNotFoundException("Nie znaleziono faktury VAT.");

            if (current.Status == InvoiceStatus.Cancelled)
            {
                throw new KsefBusinessRefusalException(
                    "ksef.cancelled_invoice",
                    "Nie można wysłać anulowanej faktury VAT do KSeF.",
                    httpStatusCode: 409);
            }

            if (current.KsefStatus == KsefSubmissionStatus.Accepted && !string.IsNullOrWhiteSpace(current.KsefNumber))
            {
                return ToResultDto(current);
            }

            if (current.KsefStatus == KsefSubmissionStatus.Pending &&
                !string.IsNullOrWhiteSpace(current.KsefSessionReferenceNumber) &&
                !string.IsNullOrWhiteSpace(current.KsefInvoiceReferenceNumber))
            {
                return await RefreshInvoiceStatusAsync(invoiceId, tenantId, actorUserId, actorName, ct);
            }

            throw new KsefBusinessRefusalException(
                "ksef.submission_in_progress",
                "Wysyłka tej faktury do KSeF 2.0 jest już w toku — poczekaj chwilę i odśwież status.",
                httpStatusCode: 409);
        }

        KsefAccessTokenResult accessToken;
        KsefOnlineSubmitResult submitResult;
        try
        {
            accessToken = await _apiClient.AuthenticateWithKsefTokenAsync(config.Environment, sellerNip, plainToken, bypassCache: false, ct: ct);
            submitResult = await _apiClient.SubmitInvoiceOnlineAsync(
                config.Environment,
                accessToken.AccessToken,
                xmlBytes,
                onSessionOpened: sessionRef => PersistOpenedSessionAsync(invoiceId, tenantId, config.Environment, sessionRef),
                ct: ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var isTimeout = ex is TaskCanceledException;
            var errMsg = isTimeout
                ? "Przekroczono czas odpowiedzi bramki KSeF (timeout HTTP) — zweryfikuj status faktury w KSeF przed ponowną wysyłką."
                : Truncate(ex.Message, 950);
            await PersistSubmissionErrorAsync(invoiceId, tenantId, config.Environment, errMsg, (ex as KsefApiException)?.KsefStatusCode);
            await _auditLogger.LogTenantActionAsync(
                tenantId: tenantId,
                action: "Ksef.InvoiceSubmitFailed",
                entityType: "Invoice",
                entityId: invoiceId,
                message: $"Błąd wysyłki faktury {invoiceNumber} do KSeF ({config.Environment}): {Truncate(errMsg, 300)}",
                actorUserId: actorUserId,
                actorName: actorName,
                cancellationToken: CancellationToken.None);

            if (isTimeout)
            {
                throw new KsefApiException(errMsg, innerException: ex);
            }

            throw;
        }
        catch (OperationCanceledException)
        {
            // Anulowanie żądania HTTP klienta podczas wysyłki — oznacz stan do weryfikacji, nie zostawiaj w zawieszonym Submitting
            await PersistSubmissionErrorAsync(
                invoiceId,
                tenantId,
                config.Environment,
                "Przerwano połączenie podczas wysyłki do KSeF — zweryfikuj status w KSeF przed ponowieniem.",
                statusCode: null);
            throw;
        }

        // C2: Po zaakceptowaniu przez bramkę KSeF zapisujemy referencje sesji/faktury z CancellationToken.None,
        // aby rozłączenie przeglądarki lub zamknięcie circuitu Blazor nigdy nie utraciło numerów referencyjnych.
        var submittedAt = DateTime.UtcNow;
        await using (var saveDb = await _dbFactory.CreateTenantDbContextAsync(tenantId, CancellationToken.None))
        {
            var tracked = await saveDb.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, CancellationToken.None)
                ?? throw new KeyNotFoundException("Nie znaleziono faktury VAT.");

            if (tracked.KsefStatus != KsefSubmissionStatus.Accepted)
            {
                tracked.KsefStatus = KsefSubmissionStatus.Pending;
                tracked.KsefEnvironment = config.Environment;
                tracked.KsefSessionReferenceNumber = submitResult.SessionReferenceNumber;
                tracked.KsefInvoiceReferenceNumber = submitResult.InvoiceReferenceNumber;
                tracked.KsefSubmittedAtUtc = submittedAt;
                tracked.KsefLastStatusCode = 100;
                tracked.KsefLastError = null;
                await saveDb.SaveChangesAsync(CancellationToken.None);
            }

            invoice = tracked;
        }

        await _auditLogger.LogTenantActionAsync(
            tenantId: tenantId,
            action: "Ksef.InvoiceSubmitted",
            entityType: "Invoice",
            entityId: invoiceId,
            message: $"Wysłano fakturę {invoiceNumber} do KSeF ({config.Environment}), sesja={submitResult.SessionReferenceNumber}, ref={submitResult.InvoiceReferenceNumber}",
            actorUserId: actorUserId,
            actorName: actorName,
            cancellationToken: CancellationToken.None);

        // Natychmiastowe jednorazowe sprawdzenie statusu na istniejącym accessTokenie (często sandbox akceptuje od razu).
        try
        {
            return await RefreshWithAccessTokenAsync(
                invoiceId,
                tenantId,
                config.Environment,
                accessToken.AccessToken,
                submitResult.SessionReferenceNumber,
                submitResult.InvoiceReferenceNumber,
                actorUserId,
                actorName,
                ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Natychmiastowe odświeżenie statusu KSeF dla faktury {InvoiceId} nieudane — pozostaje w stanie Pending do pollingu.", invoiceId);
            return ToResultDto(invoice);
        }
    }

    public async Task<KsefSubmissionResultDto?> TryAutoSendIfEnabledAsync(
        Guid invoiceId,
        Guid tenantId,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            return null;

        bool shouldAutoSend;
        await using (var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct))
        {
            var isDemo = await db.Tenants.AsNoTracking().IgnoreQueryFilters()
                .Where(t => t.Id == tenantId)
                .Select(t => (bool?)t.IsDemo)
                .FirstOrDefaultAsync(ct) ?? true;
            if (isDemo)
                return null;

            shouldAutoSend = await db.KsefConfigs.AsNoTracking()
                .AnyAsync(c => c.TenantId == tenantId
                               && c.AutoSendOnIssue
                               && c.Environment != KsefEnvironment.Disabled
                               && c.EncryptedToken != null, ct);
        }

        if (!shouldAutoSend)
            return null;

        return await SubmitInvoiceAsync(invoiceId, tenantId, actorUserId, actorName, ct);
    }

    public async Task<KsefSubmissionResultDto> RefreshInvoiceStatusAsync(
        Guid invoiceId,
        Guid tenantId,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new UnauthorizedAccessException("Wymagany kontekst wypożyczalni (TenantId).");

        Invoice invoice;
        KsefConfig? config;
        CompanyInfo? company;

        await using (var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct))
        {
            var isDemo = await db.Tenants.AsNoTracking().IgnoreQueryFilters()
                .Where(t => t.Id == tenantId)
                .Select(t => (bool?)t.IsDemo)
                .FirstOrDefaultAsync(ct) ?? true;
            if (isDemo)
            {
                throw new KsefBusinessRefusalException(
                    "ksef.demo.forbidden",
                    "Odświeżanie statusów w API KSeF 2.0 jest zablokowane w piaskownicy demonstracyjnej.",
                    httpStatusCode: 403);
            }

            invoice = await db.Invoices.AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
                ?? throw new KeyNotFoundException("Nie znaleziono faktury VAT.");

            if (string.IsNullOrWhiteSpace(invoice.KsefSessionReferenceNumber) ||
                string.IsNullOrWhiteSpace(invoice.KsefInvoiceReferenceNumber) ||
                !invoice.KsefEnvironment.HasValue ||
                invoice.KsefEnvironment == KsefEnvironment.Disabled)
            {
                throw new KsefBusinessRefusalException(
                    "ksef.not_submitted",
                    "Ta faktura nie została jeszcze wysłana do API KSeF 2.0.",
                    httpStatusCode: 409);
            }

            if (invoice.KsefStatus == KsefSubmissionStatus.Accepted &&
                !string.IsNullOrWhiteSpace(invoice.KsefNumber) &&
                !string.IsNullOrWhiteSpace(invoice.KsefUpoStoragePath))
            {
                return ToResultDto(invoice);
            }

            config = await db.KsefConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
            company = await db.CompanyInfos.AsNoTracking().FirstOrDefaultAsync(c => c.TenantId == tenantId, ct);
        }

        if (config is null || string.IsNullOrWhiteSpace(config.EncryptedToken))
        {
            throw new KsefBusinessRefusalException(
                "ksef.not_configured",
                "Brak zapisanego tokenu KSeF do sprawdzenia statusu faktury.",
                httpStatusCode: 409);
        }

        var sellerNip = ResolveSellerNip(invoice, company);
        if (!PolishNipValidator.IsValid(sellerNip))
        {
            throw new KsefBusinessRefusalException(
                "ksef.invalid_seller_nip",
                "Uzupełnij poprawny 10-cyfrowy NIP sprzedawcy w Ustawieniach firmy przed odświeżeniem statusu KSeF.",
                httpStatusCode: 422);
        }

        var plainToken = UnprotectToken(tenantId, config.EncryptedToken);
        try
        {
            var accessToken = await _apiClient.AuthenticateWithKsefTokenAsync(
                invoice.KsefEnvironment.Value,
                sellerNip,
                plainToken,
                bypassCache: false,
                ct: ct);

            return await RefreshWithAccessTokenAsync(
                invoiceId,
                tenantId,
                invoice.KsefEnvironment.Value,
                accessToken.AccessToken,
                invoice.KsefSessionReferenceNumber,
                invoice.KsefInvoiceReferenceNumber,
                actorUserId,
                actorName,
                ct);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new KsefApiException("Przekroczono czas odpowiedzi bramki KSeF podczas sprawdzania statusu faktury.", innerException: ex);
        }
    }

    public async Task<(byte[] XmlBytes, string FileName)?> GetStoredUpoAsync(
        Guid invoiceId,
        Guid tenantId,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new UnauthorizedAccessException("Wymagany kontekst wypożyczalni (TenantId).");

        Invoice? invoice;
        await using (var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct))
        {
            invoice = await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == invoiceId, ct);
        }

        if (invoice is null || string.IsNullOrWhiteSpace(invoice.KsefUpoStoragePath))
        {
            return null;
        }

        var bytes = await _fileStorage.ReadPrivateAsync(invoice.KsefUpoStoragePath, ct);
        if (bytes is null || bytes.Length == 0)
        {
            return null;
        }

        var safeNumber = invoice.Number.Replace('/', '_').Replace('\\', '_');
        return (bytes, $"KSeF_UPO_{safeNumber}.xml");
    }

    public async Task<int> PollPendingInvoicesAsync(CancellationToken ct = default)
    {
        List<Invoice> candidates;
        var nowUtc = DateTime.UtcNow;
        var pendingMaxAgeCutoff = nowUtc.AddHours(-48);
        var upoRecoveryCutoff = nowUtc.AddDays(-7);

        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            db.EnableSystemCrossTenantAccess();

            // H2: Oznacz przeterminowane faktury Pending (>48h) jako wymagające ręcznej weryfikacji,
            // aby nie blokowały slotów pollingu w nieskończoność.
            if (db.Database.IsRelational())
            {
                await db.Invoices.IgnoreQueryFilters()
                    .Where(i => i.KsefStatus == KsefSubmissionStatus.Pending
                                && i.KsefSubmittedAtUtc != null
                                && i.KsefSubmittedAtUtc < pendingMaxAgeCutoff)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(i => i.KsefStatus, KsefSubmissionStatus.Error)
                        .SetProperty(i => i.KsefLastError, "Przekroczono 48h oczekiwania na status KSeF — zweryfikuj status faktury ręcznie w KSeF."),
                        ct);
            }

            // H2 + L6: Filtracja demo i braku tokenu bezpośrednio w SQL (zero marnowania slotów i zero zagłodzenia innych tenantów).
            candidates = await db.Invoices.AsNoTracking()
                .IgnoreQueryFilters()
                .Where(i => ((i.KsefStatus == KsefSubmissionStatus.Pending
                              && (i.KsefSubmittedAtUtc == null || i.KsefSubmittedAtUtc >= pendingMaxAgeCutoff))
                             || (i.KsefStatus == KsefSubmissionStatus.Accepted
                                 && i.KsefUpoStoragePath == null
                                 && i.KsefAcceptedAtUtc >= upoRecoveryCutoff))
                            && i.KsefEnvironment != null
                            && i.KsefEnvironment != KsefEnvironment.Disabled
                            && i.KsefSessionReferenceNumber != null
                            && i.KsefInvoiceReferenceNumber != null
                            && db.Tenants.IgnoreQueryFilters().Any(t => t.Id == i.TenantId && !t.IsDemo)
                            && db.KsefConfigs.IgnoreQueryFilters().Any(c => c.TenantId == i.TenantId
                                                                             && c.Environment != KsefEnvironment.Disabled
                                                                             && c.EncryptedToken != null))
                .OrderByDescending(i => i.KsefSubmittedAtUtc)
                .Take(100)
                .ToListAsync(ct);
        }

        if (candidates.Count == 0)
        {
            return 0;
        }

        // Fair-share cap: maks. 5 faktur na tenanta w jednym cyklu i maks. 25 łącznie — żaden tenant nie zagłodzi pozostałych.
        var fairBatch = candidates
            .GroupBy(i => (i.TenantId, Env: i.KsefEnvironment!.Value))
            .SelectMany(g => g.Take(5))
            .Take(25)
            .ToList();

        var updatedCount = 0;
        foreach (var group in fairBatch.GroupBy(i => (i.TenantId, Env: i.KsefEnvironment!.Value)))
        {
            try
            {
                KsefConfig? cfg;
                CompanyInfo? company;
                await using (var tenantDb = await _dbFactory.CreateTenantDbContextAsync(group.Key.TenantId, ct))
                {
                    cfg = await tenantDb.KsefConfigs.AsNoTracking().FirstOrDefaultAsync(c => c.TenantId == group.Key.TenantId, ct);
                    company = await tenantDb.CompanyInfos.AsNoTracking().FirstOrDefaultAsync(c => c.TenantId == group.Key.TenantId, ct);
                }

                if (cfg is null || string.IsNullOrWhiteSpace(cfg.EncryptedToken))
                {
                    continue;
                }

                var sampleInvoice = group.First();
                var sellerNip = ResolveSellerNip(sampleInvoice, company);
                if (!PolishNipValidator.IsValid(sellerNip))
                {
                    continue;
                }

                var plainToken = UnprotectToken(group.Key.TenantId, cfg.EncryptedToken);
                var accessToken = await _apiClient.AuthenticateWithKsefTokenAsync(group.Key.Env, sellerNip, plainToken, bypassCache: false, ct: ct);

                foreach (var inv in group)
                {
                    try
                    {
                        var refreshed = await RefreshWithAccessTokenAsync(
                            inv.Id,
                            inv.TenantId,
                            group.Key.Env,
                            accessToken.AccessToken,
                            inv.KsefSessionReferenceNumber!,
                            inv.KsefInvoiceReferenceNumber!,
                            actorUserId: null,
                            actorName: "KsefStatusPollingService",
                            ct);

                        var statusChanged = inv.KsefStatus == KsefSubmissionStatus.Pending
                            && !string.Equals(refreshed.Status, nameof(KsefSubmissionStatus.Pending), StringComparison.Ordinal);
                        var upoAcquired = string.IsNullOrWhiteSpace(inv.KsefUpoStoragePath) && refreshed.HasUpo;
                        if (statusChanged || upoAcquired)
                        {
                            updatedCount++;
                        }
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex, "Błąd pollingu statusu KSeF dla faktury {InvoiceId}", inv.Id);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Błąd uwierzytelniania pollingu KSeF dla tenanta {TenantId}", group.Key.TenantId);
            }
        }

        return updatedCount;
    }

    private async Task<KsefSubmissionResultDto> RefreshWithAccessTokenAsync(
        Guid invoiceId,
        Guid tenantId,
        KsefEnvironment environment,
        string accessToken,
        string sessionRef,
        string invoiceRef,
        Guid? actorUserId,
        string? actorName,
        CancellationToken ct)
    {
        var status = await _apiClient.GetInvoiceStatusAsync(environment, accessToken, sessionRef, invoiceRef, ct);
        byte[]? upoBytes = null;

        // H1: Obsługa duplikatu KSeF (status 440 z extensions.originalKsefNumber / originalSessionReferenceNumber)
        string? effectiveKsefNumber = null;
        string? effectiveSessionRef = null;
        var isDuplicateAccepted = false;

        if (status.StatusCode == 200)
        {
            effectiveKsefNumber = status.KsefNumber;
            try
            {
                upoBytes = await _apiClient.DownloadInvoiceUpoAsync(environment, accessToken, sessionRef, invoiceRef, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Faktura {InvoiceId} zaakceptowana w KSeF ({KsefNumber}), ale pobieranie UPO chwilowo nie powiodło się.", invoiceId, status.KsefNumber);
            }
        }
        else if (status.StatusCode == 440
                 && status.Extensions is not null
                 && status.Extensions.TryGetValue("originalKsefNumber", out var origKsef)
                 && !string.IsNullOrWhiteSpace(origKsef))
        {
            isDuplicateAccepted = true;
            effectiveKsefNumber = origKsef.Trim();
            status.Extensions.TryGetValue("originalSessionReferenceNumber", out effectiveSessionRef);
            var upoSession = !string.IsNullOrWhiteSpace(effectiveSessionRef) ? effectiveSessionRef.Trim() : sessionRef;
            try
            {
                upoBytes = await _apiClient.DownloadInvoiceUpoByKsefNumberAsync(environment, accessToken, upoSession, effectiveKsefNumber, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Faktura {InvoiceId} odzyskana z duplikatu 440 ({KsefNumber}), ale pobieranie UPO chwilowo nie powiodło się.", invoiceId, effectiveKsefNumber);
            }
        }

        string? savedUpoPath = null;
        if (upoBytes is { Length: > 0 })
        {
            savedUpoPath = await _fileStorage.SavePrivateAsync($"ksef-upo/{tenantId:N}/{invoiceId:N}.xml", upoBytes, CancellationToken.None);
        }

        Invoice updatedInvoice;
        string? auditAction = null;
        string? auditMessage = null;

        // C1 + C2: Zapis wyników używa CancellationToken.None i NIGDY nie nadpisuje stanu Accepted stanem Rejected/Pending/Error!
        await using (var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, CancellationToken.None))
        {
            var tracked = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, CancellationToken.None)
                ?? throw new KeyNotFoundException("Nie znaleziono faktury VAT.");

            var alreadyAccepted = tracked.KsefStatus == KsefSubmissionStatus.Accepted && !string.IsNullOrWhiteSpace(tracked.KsefNumber);

            if (status.StatusCode == 200 || isDuplicateAccepted)
            {
                tracked.KsefLastStatusCode = status.StatusCode;
                tracked.KsefStatus = KsefSubmissionStatus.Accepted;
                if (!string.IsNullOrWhiteSpace(effectiveKsefNumber))
                {
                    tracked.KsefNumber = effectiveKsefNumber;
                }
                if (!string.IsNullOrWhiteSpace(effectiveSessionRef))
                {
                    tracked.KsefSessionReferenceNumber = effectiveSessionRef.Trim();
                }
                tracked.KsefAcceptedAtUtc ??= status.AcquisitionDateUtc?.UtcDateTime ?? DateTime.UtcNow;
                tracked.KsefLastError = null;
                if (!string.IsNullOrWhiteSpace(savedUpoPath))
                {
                    tracked.KsefUpoStoragePath = savedUpoPath;
                }

                auditAction = "Ksef.InvoiceAccepted";
                auditMessage = isDuplicateAccepted
                    ? $"Faktura {tracked.Number} powiązana z istniejącym numerem KSeF z duplikatu 440 ({environment}): {tracked.KsefNumber}, UPO={(savedUpoPath is not null ? "zapisane" : "oczekuje")}"
                    : $"Faktura {tracked.Number} zaakceptowana przez KSeF ({environment}), numer KSeF={tracked.KsefNumber}, UPO={(savedUpoPath is not null ? "zapisane" : "oczekuje")}";
            }
            else if (!alreadyAccepted && status.StatusCode >= 400)
            {
                var detailText = status.Details.Count > 0
                    ? $"{status.Description} ({string.Join("; ", status.Details)})"
                    : status.Description;
                tracked.KsefLastStatusCode = status.StatusCode;
                tracked.KsefStatus = KsefSubmissionStatus.Rejected;
                tracked.KsefLastError = Truncate(detailText, 1000);

                auditAction = "Ksef.InvoiceRejected";
                auditMessage = $"Faktura {tracked.Number} odrzucona przez KSeF (kod {status.StatusCode}): {Truncate(detailText, 300)}";
            }
            else if (!alreadyAccepted)
            {
                tracked.KsefLastStatusCode = status.StatusCode;
                tracked.KsefStatus = KsefSubmissionStatus.Pending;
            }

            await db.SaveChangesAsync(CancellationToken.None);
            updatedInvoice = tracked;
        }

        if (auditAction is not null)
        {
            await _auditLogger.LogTenantActionAsync(
                tenantId: tenantId,
                action: auditAction,
                entityType: "Invoice",
                entityId: invoiceId,
                message: auditMessage!,
                actorUserId: actorUserId,
                actorName: actorName,
                cancellationToken: CancellationToken.None);
        }

        return ToResultDto(updatedInvoice);
    }

    private async Task<bool> TryClaimInvoiceForSubmissionAsync(
        Guid invoiceId,
        Guid tenantId,
        KsefEnvironment environment,
        DateTime claimNowUtc,
        DateTime staleClaimCutoffUtc,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        if (db.Database.IsRelational())
        {
            var updated = await db.Invoices
                .Where(i => i.Id == invoiceId
                            && i.TenantId == tenantId
                            && i.Status != InvoiceStatus.Cancelled
                            && (i.KsefStatus == KsefSubmissionStatus.NotSent
                                || i.KsefStatus == KsefSubmissionStatus.Error
                                || i.KsefStatus == KsefSubmissionStatus.Rejected
                                || (i.KsefStatus == KsefSubmissionStatus.Submitting
                                    && (i.KsefSubmittedAtUtc == null || i.KsefSubmittedAtUtc < staleClaimCutoffUtc))))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(i => i.KsefStatus, KsefSubmissionStatus.Submitting)
                    .SetProperty(i => i.KsefEnvironment, environment)
                    .SetProperty(i => i.KsefSubmittedAtUtc, claimNowUtc)
                    .SetProperty(i => i.KsefLastError, (string?)null),
                    ct);
            return updated == 1;
        }

        // Fallback dla InMemory w testach jednostkowych
        var tracked = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct);
        if (tracked is null || tracked.Status == InvoiceStatus.Cancelled)
            return false;

        var claimable = tracked.KsefStatus is KsefSubmissionStatus.NotSent
                        or KsefSubmissionStatus.Error
                        or KsefSubmissionStatus.Rejected
                        || (tracked.KsefStatus == KsefSubmissionStatus.Submitting
                            && (tracked.KsefSubmittedAtUtc == null || tracked.KsefSubmittedAtUtc < staleClaimCutoffUtc));
        if (!claimable)
            return false;

        tracked.KsefStatus = KsefSubmissionStatus.Submitting;
        tracked.KsefEnvironment = environment;
        tracked.KsefSubmittedAtUtc = claimNowUtc;
        tracked.KsefLastError = null;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task PersistOpenedSessionAsync(Guid invoiceId, Guid tenantId, KsefEnvironment environment, string sessionRef)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, CancellationToken.None);
        var tracked = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, CancellationToken.None);
        if (tracked is null || tracked.KsefStatus == KsefSubmissionStatus.Accepted)
            return;

        tracked.KsefEnvironment = environment;
        tracked.KsefSessionReferenceNumber = sessionRef;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task PersistSubmissionErrorAsync(
        Guid invoiceId,
        Guid tenantId,
        KsefEnvironment environment,
        string errorMessage,
        int? statusCode)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, CancellationToken.None);
        var tracked = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, CancellationToken.None);
        if (tracked is null || tracked.KsefStatus == KsefSubmissionStatus.Accepted)
            return;

        tracked.KsefStatus = KsefSubmissionStatus.Error;
        tracked.KsefEnvironment = environment;
        tracked.KsefLastStatusCode = statusCode;
        tracked.KsefLastError = Truncate(errorMessage, 1000);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private KsefConfigSummaryDto BuildSummary(KsefConfig? config, string? rawCompanyNip, bool isDemo)
    {
        var env = config?.Environment ?? KsefEnvironment.Disabled;
        var baseUrl = env == KsefEnvironment.Disabled ? string.Empty : _apiClient.ResolveBaseUrl(env);
        var normalizedNip = NormalizeDigits(rawCompanyNip);
        var nipValid = PolishNipValidator.IsValid(normalizedNip);
        var maskedNip = nipValid ? $"{normalizedNip[..3]}••••{normalizedNip[^3..]}" : null;

        return new KsefConfigSummaryDto(
            Environment: env.ToString(),
            BaseUrl: baseUrl,
            HasToken: !string.IsNullOrWhiteSpace(config?.EncryptedToken),
            TokenMaskedPreview: config?.TokenMaskedPreview,
            AutoSendOnIssue: config?.AutoSendOnIssue ?? false,
            SellerNipValid: nipValid,
            SellerNipMasked: maskedNip,
            IsDemoTenant: isDemo,
            LastConnectionCheckUtc: config?.LastConnectionCheckUtc,
            LastConnectionOk: config?.LastConnectionOk,
            LastConnectionMessage: config?.LastConnectionMessage,
            UpdatedAtUtc: config?.UpdatedAtUtc);
    }

    private static KsefSubmissionResultDto ToResultDto(Invoice inv) =>
        new(
            InvoiceId: inv.Id,
            InvoiceNumber: inv.Number,
            Status: inv.KsefStatus.ToString(),
            Environment: inv.KsefEnvironment?.ToString(),
            KsefNumber: inv.KsefNumber,
            SessionReferenceNumber: inv.KsefSessionReferenceNumber,
            InvoiceReferenceNumber: inv.KsefInvoiceReferenceNumber,
            HasUpo: !string.IsNullOrWhiteSpace(inv.KsefUpoStoragePath),
            LastStatusCode: inv.KsefLastStatusCode,
            LastError: inv.KsefLastError,
            SubmittedAtUtc: inv.KsefSubmittedAtUtc,
            AcceptedAtUtc: inv.KsefAcceptedAtUtc);

    private string ProtectToken(Guid tenantId, string plainToken)
    {
        var protector = _dataProtection.CreateProtector($"{ProtectorPurposePrefix}{tenantId:N}");
        return EncryptedPrefix + protector.Protect(plainToken);
    }

    private string UnprotectToken(Guid tenantId, string storedToken)
    {
        // L1: fail-closed — nigdy nie zwracaj niezaszyfrowanej wartości z bazy jako tokenu KSeF
        if (!storedToken.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
        {
            throw new KsefBusinessRefusalException(
                "ksef.token_unreadable",
                "Zapisany token KSeF ma nieprawidłowy format szyfrowania — zapisz token ponownie w Ustawieniach firmy.",
                httpStatusCode: 422);
        }

        try
        {
            var protector = _dataProtection.CreateProtector($"{ProtectorPurposePrefix}{tenantId:N}");
            return protector.Unprotect(storedToken[EncryptedPrefix.Length..]);
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "Nie można odszyfrować tokenu KSeF dla tenanta {TenantId} (rotacja lub utrata klucza DataProtection).", tenantId);
            throw new KsefBusinessRefusalException(
                "ksef.token_unreadable",
                "Nie można odszyfrować zapisanego tokenu KSeF (zmieniony klucz szyfrowania) — wklej token ponownie w Ustawieniach firmy.",
                httpStatusCode: 422);
        }
    }

    private static string MaskToken(string token)
    {
        // L3: pokazujemy wyłącznie początek prefiksu, nigdy końcówki części tajnej tokenu
        if (token.Length <= 6)
            return "••••••••";

        return $"{token[..4]}••••••••";
    }

    private static string ResolveSellerNip(Invoice invoice, CompanyInfo? company)
    {
        var frozen = NormalizeDigits(invoice.SellerNip);
        return PolishNipValidator.IsValid(frozen) ? frozen : NormalizeDigits(company?.NIP);
    }

    private static string NormalizeDigits(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : new string(value.Where(char.IsDigit).ToArray());

    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength)
            return text ?? string.Empty;

        return text[..(maxLength - 3)] + "...";
    }
}
