using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Rentals;

public enum RentalOperationErrorKind
{
    None = 0,
    NotFound = 1,
    ValidationError = 2,
    Conflict = 3,
    PaymentGatewayFailure = 4
}

public sealed record RentalIssueCommand(
    Guid TenantId,
    Guid RentalId,
    string? IssueNotes = null,
    Guid? ActorUserId = null,
    string? ActorName = null);

public sealed record RentalReturnCommand(
    Guid TenantId,
    Guid RentalId,
    string EquipmentCondition,
    string? ReturnNotes = null,
    decimal? DepositRefund = null,
    decimal? DamageCharge = null,
    int TimelinessScore = 0,
    int ConditionScore = 0,
    int CommunicationScore = 0,
    bool RateCustomer = false,
    bool RequireExplicitDepositSettlement = false,
    Guid? ActorUserId = null,
    string? ActorName = null,
    Guid? ExpectedAttempt = null);

/// <param name="Reason">Powód podany przez wypożyczalnię. Trafia do wiadomości dla klienta.</param>
/// <param name="BeforePickup">Odmawia, gdy ktoś w międzyczasie wydał sprzęt.</param>
public sealed record RentalCancelCommand(
    Guid RentalId,
    Guid? CallerCustomerId,
    bool CallerIsStaff,
    bool CallerIsSuperAdmin,
    Guid CallerStaffTenantId,
    Guid? ActorUserId = null,
    string? ActorName = null,
    Guid? ExpectedAttempt = null,
    string? Reason = null,
    bool BeforePickup = false);

public sealed record RentalRefundPaymentCommand(
    Guid TenantId,
    Guid RentalId,
    Guid? ActorUserId = null,
    string? ActorName = null,
    RefundQuote? Expected = null,
    RefundTarget? Requested = null,
    Guid? ExpectedAttempt = null);

public sealed record ResumeRefundCommand(
    Guid TenantId, Guid RentalId, Guid AttemptId, Guid? ActorUserId = null, string? ActorName = null);

public sealed record RentalDeleteCommand(
    Guid TenantId,
    Guid RentalId,
    Guid? ActorUserId = null,
    string? ActorName = null);

public sealed record RentalOperationResult(
    bool Succeeded,
    RentalOperationErrorKind ErrorKind = RentalOperationErrorKind.None,
    string? ErrorMessage = null,
    bool AlreadyProcessed = false,
    bool Refunded = false,
    RentalStatus? CurrentStatus = null,
    DateTime? TimestampUtc = null,
    Rental? RentalSnapshot = null)
{
    public static RentalOperationResult Ok(
        RentalStatus status,
        DateTime timestampUtc,
        bool alreadyProcessed = false,
        bool refunded = false,
        Rental? snapshot = null) =>
        new(true, RentalOperationErrorKind.None, null, alreadyProcessed, refunded, status, timestampUtc, snapshot);

    public static RentalOperationResult Fail(
        RentalOperationErrorKind kind,
        string message,
        RentalStatus? currentStatus = null) =>
        new(false, kind, message, false, false, currentStatus, null, null);
}

public interface IRentalLifecycleService
{
    Task<RentalOperationResult> IssueRentalAsync(RentalIssueCommand command, CancellationToken ct = default);
    Task<RentalOperationResult> ReturnRentalAsync(RentalReturnCommand command, CancellationToken ct = default);
    Task<RentalOperationResult> CancelRentalAsync(RentalCancelCommand command, CancellationToken ct = default);
    Task<RentalOperationResult> RefundPaymentAsync(RentalRefundPaymentCommand command, CancellationToken ct = default);
    Task<RentalOperationResult> ResumeRefundAsync(ResumeRefundCommand command, CancellationToken ct = default);
    Task<RentalOperationResult> DeleteRentalAsync(RentalDeleteCommand command, CancellationToken ct = default);
}
