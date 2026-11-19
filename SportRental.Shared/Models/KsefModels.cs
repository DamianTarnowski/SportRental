namespace SportRental.Shared.Models;

/// <summary>
/// Publiczny (bezsekretny) widok konfiguracji KSeF 2.0 wypożyczalni zwracany przez GET /api/ksef/config.
/// </summary>
public sealed record KsefConfigSummaryDto(
    string Environment,
    string BaseUrl,
    bool HasToken,
    string? TokenMaskedPreview,
    bool AutoSendOnIssue,
    bool SellerNipValid,
    string? SellerNipMasked,
    bool IsDemoTenant,
    DateTime? LastConnectionCheckUtc,
    bool? LastConnectionOk,
    string? LastConnectionMessage,
    DateTime? UpdatedAtUtc);

/// <summary>
/// Żądanie zapisu konfiguracji KSeF 2.0 (PUT /api/ksef/config).
/// Pole <see cref="Token"/> jest opcjonalne — gdy puste i <see cref="ClearToken"/>=false, dotychczasowy zaszyfrowany token zostaje zachowany.
/// </summary>
public sealed record SaveKsefConfigRequest(
    string Environment,
    string? Token = null,
    bool ClearToken = false,
    bool AutoSendOnIssue = false);

/// <summary>
/// Wynik testu łączności z bramką KSeF 2.0 (challenge + certyfikat MF + opcjonalne uwierzytelnienie tokenem).
/// </summary>
public sealed record KsefConnectionTestResultDto(
    bool Success,
    string Environment,
    string BaseUrl,
    bool PublicKeysLoaded,
    bool ChallengeReceived,
    bool TokenAuthenticated,
    string Message,
    DateTime CheckedAtUtc);

/// <summary>
/// Wynik wysyłki lub odświeżenia statusu pojedynczej faktury VAT w KSeF 2.0.
/// </summary>
public sealed record KsefSubmissionResultDto(
    Guid InvoiceId,
    string InvoiceNumber,
    string Status,
    string? Environment,
    string? KsefNumber,
    string? SessionReferenceNumber,
    string? InvoiceReferenceNumber,
    bool HasUpo,
    int? LastStatusCode,
    string? LastError,
    DateTime? SubmittedAtUtc,
    DateTime? AcceptedAtUtc);
