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
                .Select(t => t.IsDemo)
                .FirstOrDefaultAsync(ct);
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
                _ = await _apiClient.AuthenticateWithKsefTokenAsync(config.Environment, sellerNip, plainToken, ct);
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            success = false;
            message = Truncate(ex.Message, 480);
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
                .Select(t => t.IsDemo)
                .FirstOrDefaultAsync(ct);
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

        KsefAccessTokenResult accessToken;
        KsefOnlineSubmitResult submitResult;
        try
        {
            accessToken = await _apiClient.AuthenticateWithKsefTokenAsync(config.Environment, sellerNip, plainToken, ct);
            submitResult = await _apiClient.SubmitInvoiceOnlineAsync(config.Environment, accessToken.AccessToken, xmlBytes, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errMsg = Truncate(ex.Message, 950);
            await PersistSubmissionErrorAsync(invoiceId, tenantId, config.Environment, errMsg, (ex as KsefApiException)?.KsefStatusCode, ct);
            await _auditLogger.LogTenantActionAsync(
                tenantId: tenantId,
                action: "Ksef.InvoiceSubmitFailed",
                entityType: "Invoice",
                entityId: invoiceId,
                message: $"Błąd wysyłki faktury {invoiceNumber} do KSeF ({config.Environment}): {Truncate(errMsg, 300)}",
                actorUserId: actorUserId,
                actorName: actorName,
                cancellationToken: ct);
            throw;
        }

        var submittedAt = DateTime.UtcNow;
        await using (var saveDb = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct))
        {
            var tracked = await saveDb.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
                ?? throw new KeyNotFoundException("Nie znaleziono faktury VAT.");
            tracked.KsefStatus = KsefSubmissionStatus.Pending;
            tracked.KsefEnvironment = config.Environment;
            tracked.KsefSessionReferenceNumber = submitResult.SessionReferenceNumber;
            tracked.KsefInvoiceReferenceNumber = submitResult.InvoiceReferenceNumber;
            tracked.KsefSubmittedAtUtc = submittedAt;
            tracked.KsefLastStatusCode = 100;
            tracked.KsefLastError = null;
            await saveDb.SaveChangesAsync(ct);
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
            cancellationToken: ct);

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
        catch (Exception ex) when (ex is not OperationCanceledException)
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
                .Select(t => t.IsDemo)
                .FirstOrDefaultAsync(ct);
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
                .Select(t => t.IsDemo)
                .FirstOrDefaultAsync(ct);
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
        var plainToken = UnprotectToken(tenantId, config.EncryptedToken);
        var accessToken = await _apiClient.AuthenticateWithKsefTokenAsync(
            invoice.KsefEnvironment.Value,
            sellerNip,
            plainToken,
            ct);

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
        List<Invoice> pending;
        HashSet<Guid> demoTenantIds;

        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            db.EnableSystemCrossTenantAccess();
            demoTenantIds = (await db.Tenants.AsNoTracking()
                .IgnoreQueryFilters()
                .Where(t => t.IsDemo)
                .Select(t => t.Id)
                .ToListAsync(ct))
                .ToHashSet();

            var upoRecoveryCutoff = DateTime.UtcNow.AddDays(-7);
            pending = await db.Invoices.AsNoTracking()
                .IgnoreQueryFilters()
                .Where(i => (i.KsefStatus == KsefSubmissionStatus.Pending
                             || (i.KsefStatus == KsefSubmissionStatus.Accepted
                                 && i.KsefUpoStoragePath == null
                                 && i.KsefAcceptedAtUtc >= upoRecoveryCutoff))
                            && i.KsefEnvironment != null
                            && i.KsefEnvironment != KsefEnvironment.Disabled
                            && i.KsefSessionReferenceNumber != null
                            && i.KsefInvoiceReferenceNumber != null)
                .OrderBy(i => i.KsefSubmittedAtUtc)
                .Take(25)
                .ToListAsync(ct);
        }

        var filtered = pending.Where(i => !demoTenantIds.Contains(i.TenantId)).ToList();
        if (filtered.Count == 0)
        {
            return 0;
        }

        var updatedCount = 0;
        foreach (var group in filtered.GroupBy(i => (i.TenantId, Env: i.KsefEnvironment!.Value)))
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
                var accessToken = await _apiClient.AuthenticateWithKsefTokenAsync(group.Key.Env, sellerNip, plainToken, ct);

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
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Błąd pollingu statusu KSeF dla faktury {InvoiceId}", inv.Id);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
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

        if (status.StatusCode == 200)
        {
            try
            {
                upoBytes = await _apiClient.DownloadInvoiceUpoAsync(environment, accessToken, sessionRef, invoiceRef, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Faktura {InvoiceId} zaakceptowana w KSeF ({KsefNumber}), ale pobieranie UPO chwilowo nie powiodło się.", invoiceId, status.KsefNumber);
            }
        }

        string? savedUpoPath = null;
        if (upoBytes is { Length: > 0 })
        {
            savedUpoPath = await _fileStorage.SavePrivateAsync($"ksef-upo/{tenantId:N}/{invoiceId:N}.xml", upoBytes, ct);
        }

        Invoice updatedInvoice;
        string? auditAction = null;
        string? auditMessage = null;

        await using (var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct))
        {
            var tracked = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
                ?? throw new KeyNotFoundException("Nie znaleziono faktury VAT.");

            tracked.KsefLastStatusCode = status.StatusCode;

            if (status.StatusCode == 200)
            {
                tracked.KsefStatus = KsefSubmissionStatus.Accepted;
                tracked.KsefNumber = status.KsefNumber;
                tracked.KsefAcceptedAtUtc = status.AcquisitionDateUtc?.UtcDateTime ?? DateTime.UtcNow;
                tracked.KsefLastError = null;
                if (!string.IsNullOrWhiteSpace(savedUpoPath))
                {
                    tracked.KsefUpoStoragePath = savedUpoPath;
                }

                auditAction = "Ksef.InvoiceAccepted";
                auditMessage = $"Faktura {tracked.Number} zaakceptowana przez KSeF ({environment}), numer KSeF={tracked.KsefNumber}, UPO={(savedUpoPath is not null ? "zapisane" : "oczekuje")}";
            }
            else if (status.StatusCode >= 400)
            {
                var detailText = status.Details.Count > 0
                    ? $"{status.Description} ({string.Join("; ", status.Details)})"
                    : status.Description;
                tracked.KsefStatus = KsefSubmissionStatus.Rejected;
                tracked.KsefLastError = Truncate(detailText, 1000);

                auditAction = "Ksef.InvoiceRejected";
                auditMessage = $"Faktura {tracked.Number} odrzucona przez KSeF (kod {status.StatusCode}): {Truncate(detailText, 300)}";
            }
            else
            {
                tracked.KsefStatus = KsefSubmissionStatus.Pending;
            }

            await db.SaveChangesAsync(ct);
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
                cancellationToken: ct);
        }

        return ToResultDto(updatedInvoice);
    }

    private async Task PersistSubmissionErrorAsync(
        Guid invoiceId,
        Guid tenantId,
        KsefEnvironment environment,
        string errorMessage,
        int? statusCode,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var tracked = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct);
        if (tracked is null)
            return;

        tracked.KsefStatus = KsefSubmissionStatus.Error;
        tracked.KsefEnvironment = environment;
        tracked.KsefLastStatusCode = statusCode;
        tracked.KsefLastError = Truncate(errorMessage, 1000);
        await db.SaveChangesAsync(ct);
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
        if (!storedToken.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
        {
            return storedToken;
        }

        var protector = _dataProtection.CreateProtector($"{ProtectorPurposePrefix}{tenantId:N}");
        return protector.Unprotect(storedToken[EncryptedPrefix.Length..]);
    }

    private static string MaskToken(string token)
    {
        if (token.Length <= 8)
            return "••••••••";

        return $"{token[..4]}••••{token[^4..]}";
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
