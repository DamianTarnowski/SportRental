using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Hubs;
using SportRental.Admin.Payments;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Logging;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Rentals;

/// <summary>
/// Single source of truth for equipment issue, equipment return, and rental cancellation.
/// Guarantees tenant isolation, PostgreSQL 40001 serialization retry, stock counter
/// (<see cref="Product.HowManyRented"/>) consistency, and executes external Stripe refunds
/// strictly outside database row/transaction locks.
/// </summary>
public sealed partial class RentalLifecycleService : IRentalLifecycleService
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly IPaymentGateway _paymentGateway;
    private readonly ICustomerTrustCalculator _trustCalculator;
    private readonly IAuditLogger _auditLogger;
    private readonly IRentalNotificationService _notifications;
    private readonly ILogger<RentalLifecycleService> _logger;
    private readonly IGoogleCalendarService? _googleCalendar;
    private readonly BookingMail? _bookingMail;

    public RentalLifecycleService(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        IPaymentGateway paymentGateway,
        ICustomerTrustCalculator trustCalculator,
        IAuditLogger auditLogger,
        IRentalNotificationService notifications,
        ILogger<RentalLifecycleService> logger,
        IGoogleCalendarService? googleCalendar = null,
        BookingMail? bookingMail = null)
    {
        _dbFactory = dbFactory;
        _paymentGateway = paymentGateway;
        _trustCalculator = trustCalculator;
        _auditLogger = auditLogger;
        _notifications = notifications;
        _logger = logger;
        _googleCalendar = googleCalendar;
        _bookingMail = bookingMail;
    }

    public async Task<RentalOperationResult> IssueRentalAsync(RentalIssueCommand command, CancellationToken ct = default)
    {
        if (command.TenantId == Guid.Empty)
            throw new UnauthorizedAccessException("Wymagany aktywny kontekst wypożyczalni (TenantId).");

        var now = DateTime.UtcNow;

        var result = await PostgresSerializationRetry.ExecuteConditionalAsync(
            _dbFactory,
            async (db, isPostgres, innerCt) =>
            {
                var rental = isPostgres
                    ? await db.Rentals
                        .FromSqlInterpolated($"SELECT * FROM \"Rentals\" WHERE \"Id\" = {command.RentalId} AND \"TenantId\" = {command.TenantId} FOR UPDATE")
                        .SingleOrDefaultAsync(innerCt)
                    : await db.Rentals
                        .FirstOrDefaultAsync(r => r.Id == command.RentalId && r.TenantId == command.TenantId, innerCt);

                if (rental is null)
                {
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.NotFound, "Nie znaleziono wypożyczenia."), false);
                }

                var block = RentalGuards.GetIssueBlockReason(rental);
                if (block is not null)
                {
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.Conflict, block, rental.Status), false);
                }

                var issue = await StockCustody.IssueAsync(db, isPostgres, rental, now, innerCt);
                if (issue is StockNotIssued shortage)
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.Conflict, shortage.Reason, rental.Status), false);

                rental.IssuedAtUtc = now;
                rental.IssueNotes = command.IssueNotes;
                rental.Status = RentalStatus.Active;

                await db.SaveChangesAsync(innerCt);

                return (RentalOperationResult.Ok(rental.Status, now, snapshot: rental), true);
            },
            tenantId: command.TenantId,
            cancellationToken: ct);

        if (result.Succeeded && result.RentalSnapshot is not null)
        {
            await _auditLogger.LogTenantActionAsync(
                command.TenantId,
                "RentalIssued",
                nameof(Rental),
                command.RentalId,
                $"Wydano sprzęt dla wypożyczenia {command.RentalId}",
                command.ActorUserId,
                command.ActorName,
                cancellationToken: ct);

            await _notifications.NotifyRentalStatusChangedAsync(
                command.TenantId,
                new RentalStatusChangedEvent(
                    command.RentalId,
                    RentalStatus.Active.ToString(),
                    result.RentalSnapshot.IsSmsConfirmed,
                    result.RentalSnapshot.IsSmsConfirmationSent,
                    now),
                ct);

            await TrySyncGoogleCalendarAsync(command.RentalId);
        }

        return result;
    }

    public async Task<RentalOperationResult> ReturnRentalAsync(RentalReturnCommand command, CancellationToken ct = default)
    {
        if (command.TenantId == Guid.Empty)
            throw new UnauthorizedAccessException("Wymagany aktywny kontekst wypożyczalni (TenantId).");

        // Phase 1: Pre-flight validation outside DB locks
        Rental? preflightRental;
        await using (var preDb = await _dbFactory.CreateTenantDbContextAsync(command.TenantId, ct))
        {
            preflightRental = await preDb.Rentals
                .AsNoTracking()
                .Include(r => r.Customer)
                .FirstOrDefaultAsync(r => r.Id == command.RentalId, ct);
        }

        if (preflightRental is null)
        {
            return RentalOperationResult.Fail(RentalOperationErrorKind.NotFound, "Nie znaleziono wypożyczenia.");
        }

        if (preflightRental.ReturnedAtUtc.HasValue || preflightRental.Status == RentalStatus.Completed)
        {
            return RentalOperationResult.Ok(
                RentalStatus.Completed,
                preflightRental.ReturnedAtUtc ?? DateTime.UtcNow,
                alreadyProcessed: true,
                snapshot: preflightRental);
        }

        if (preflightRental.Status == RentalStatus.Cancelled)
        {
            return RentalOperationResult.Fail(
                RentalOperationErrorKind.Conflict,
                "Anulowanego wypożyczenia nie można oznaczyć jako zwrócone.",
                preflightRental.Status);
        }

        if (!preflightRental.IssuedAtUtc.HasValue)
        {
            return RentalOperationResult.Fail(
                RentalOperationErrorKind.Conflict,
                "Sprzęt nie został jeszcze wydany klientowi — nie można przyjąć zwrotu niewydanego sprzętu.",
                preflightRental.Status);
        }

        if (command.ExpectedAttempt is Guid expected && preflightRental.PendingRefund?.AttemptId != expected)
            return new RefundBlocked(RefundQuote.Changed).For(preflightRental);

        var preflightCollectedDeposit = RentalGuards.IsDepositCollected(preflightRental)
            ? Math.Max(0m, preflightRental.DepositAmount)
            : 0m;

        if (command.RequireExplicitDepositSettlement && preflightCollectedDeposit > 0m && !command.DepositRefund.HasValue)
        {
            return RentalOperationResult.Fail(
                RentalOperationErrorKind.Conflict,
                $"Wypożyczenie posiada pobraną kaucję ({preflightCollectedDeposit:0.00} zł) — rozlicz zwrot kaucji w oknie Wydania/Zwroty.",
                preflightRental.Status);
        }

        var requestedRefund = command.DepositRefund ?? 0m;
        if (command.DamageCharge is { } damage &&
            (damage < 0m || damage > 9_999_999_999_999_999.99m || damage != decimal.Round(damage, 2)))
            return RentalOperationResult.Fail(RentalOperationErrorKind.ValidationError,
                "Podaj nieujemną kwotę szkody z dokładnością do grosza.", preflightRental.Status);
        if (requestedRefund < 0m || requestedRefund > preflightCollectedDeposit || requestedRefund != decimal.Round(requestedRefund, 2))
        {
            return RentalOperationResult.Fail(
                RentalOperationErrorKind.ValidationError,
                "Kwota zwrotu depozytu jest nieprawidłowa. Odśwież wynajem i spróbuj ponownie.",
                preflightRental.Status);
        }

        Guid? refundAttempt = null;
        if (requestedRefund > 0m && !string.IsNullOrWhiteSpace(preflightRental.PaymentIntentId))
        {
            var admission = await RentalRefunds.SendAsync(_dbFactory, _paymentGateway, _logger,
                preflightRental, requestedRefund, RentalRefunds.ReturnKey(preflightRental.Id), ct,
                equipment: new PendingReturnDetails(command.EquipmentCondition, command.ReturnNotes, command.DamageCharge,
                    command.TimelinessScore, command.ConditionScore, command.CommunicationScore, command.RateCustomer));
            if (admission is not RefundApproved approved)
                return admission is RefundBlocked refusal ? refusal.For(preflightRental)
                    : new RefundBlocked(RentalRefunds.InProgress).For(preflightRental);
            refundAttempt = approved.AttemptId;
        }
        var stripeRefunded = refundAttempt.HasValue;

        // Once Stripe refund succeeded, persistence must finish even if caller disconnects.
        var persistenceCt = stripeRefunded ? CancellationToken.None : ct;
        var now = DateTime.UtcNow;
        var createdCustomerReview = false;

        // Phase 3: Atomic Serializable DB commit with 40001 retry
        var txResult = await PostgresSerializationRetry.ExecuteConditionalAsync(
            _dbFactory,
            async (db, isPostgres, innerCt) =>
            {
                createdCustomerReview = false;

                var rental = isPostgres
                    ? await db.Rentals
                        .FromSqlInterpolated($"SELECT * FROM \"Rentals\" WHERE \"Id\" = {command.RentalId} AND \"TenantId\" = {command.TenantId} FOR UPDATE")
                        .Include(r => r.Customer)
                        .SingleOrDefaultAsync(innerCt)
                    : await db.Rentals
                        .Include(r => r.Customer)
                        .FirstOrDefaultAsync(r => r.Id == command.RentalId && r.TenantId == command.TenantId, innerCt);

                if (rental is null)
                {
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.NotFound, "Nie znaleziono wypożyczenia."), false);
                }

                if (!RentalRefunds.MayCommit(rental, refundAttempt))
                    return (new RefundBlocked(RentalRefunds.InProgress).For(rental), false);

                if (rental.ReturnedAtUtc.HasValue || rental.Status == RentalStatus.Completed)
                {
                    return (RentalOperationResult.Ok(
                        RentalStatus.Completed,
                        rental.ReturnedAtUtc ?? now,
                        alreadyProcessed: true,
                        refunded: stripeRefunded,
                        snapshot: rental), false);
                }

                if (!rental.IssuedAtUtc.HasValue || rental.Status == RentalStatus.Cancelled)
                {
                    return (RentalOperationResult.Fail(
                        RentalOperationErrorKind.Conflict,
                        rental.Status == RentalStatus.Cancelled
                            ? "Wypożyczenie zostało wcześniej anulowane."
                            : "Sprzęt nie został jeszcze wydany klientowi.",
                        rental.Status), false);
                }

                MarketplaceOrder? marketplaceOrder = null;
                if (rental.MarketplaceOrderId.HasValue)
                {
                    marketplaceOrder = isPostgres
                        ? await db.MarketplaceOrders
                            .FromSqlInterpolated($"SELECT * FROM \"MarketplaceOrders\" WHERE \"Id\" = {rental.MarketplaceOrderId.Value} FOR UPDATE")
                            .IgnoreQueryFilters()
                            .SingleOrDefaultAsync(innerCt)
                        : await db.MarketplaceOrders
                            .IgnoreQueryFilters()
                            .FirstOrDefaultAsync(o => o.Id == rental.MarketplaceOrderId.Value, innerCt);
                }

                var collectedDeposit = RentalGuards.IsDepositCollected(rental)
                    ? Math.Max(0m, rental.DepositAmount)
                    : 0m;

                if (!stripeRefunded && (requestedRefund < 0m || requestedRefund > collectedDeposit))
                {
                    return (RentalOperationResult.Fail(
                        RentalOperationErrorKind.ValidationError,
                        "Kwota zwrotu depozytu jest nieprawidłowa. Odśwież wynajem i spróbuj ponownie.",
                        rental.Status), false);
                }

                rental.PendingRefund = null;
                rental.ReturnedAtUtc = now;
                if (requestedRefund > 0m || collectedDeposit > 0m)
                    rental.PaidAmount = RentalGuards.GetPaidAmount(rental);
                rental.ReturnDepositRefund = requestedRefund;
                if (requestedRefund > 0m)
                {
                    rental.PaymentStatus = requestedRefund >= rental.DepositAmount
                        ? "DepositRefunded"
                        : "DepositPartiallyRefunded";
                    if (requestedRefund >= rental.DepositAmount)
                        rental.DepositPaidAtUtc = null;
                }
                else if (collectedDeposit > 0m)
                {
                    rental.PaymentStatus = "DepositRetained";
                }

                rental.DamageCharge = command.DamageCharge > 0m ? command.DamageCharge : null;
                rental.DepositAppliedToDamage = rental.DamageCharge is decimal charge
                    ? Math.Min(charge, Math.Max(0m, collectedDeposit - requestedRefund))
                    : null;
                rental.Status = RentalStatus.Completed;

                var conditionText = FormatConditionLabel(command.EquipmentCondition);
                rental.ReturnNotes = CombineNotes(conditionText, command.ReturnNotes);

                if (marketplaceOrder is not null)
                {
                    if (requestedRefund > 0m)
                    {
                        MarketplaceOrderAccounting.ApplyRefund(marketplaceOrder, requestedRefund, now);
                    }

                    var hasOpenRental = await db.Rentals.IgnoreQueryFilters()
                        .AnyAsync(other =>
                            other.MarketplaceOrderId == marketplaceOrder.Id &&
                            other.Id != rental.Id &&
                            other.Status != RentalStatus.Completed &&
                            other.Status != RentalStatus.Cancelled, innerCt);
                    MarketplaceOrderAccounting.MarkRentalCompleted(marketplaceOrder, hasOpenRental, now);
                }

                await StockCustody.ReleaseAsync(db, isPostgres, rental.TenantId, rental.Id, innerCt);

                var hasAnyRating = command.TimelinessScore > 0 || command.ConditionScore > 0 || command.CommunicationScore > 0;
                if (command.RateCustomer && hasAnyRating)
                {
                    var alreadyExists = await db.CustomerReviews.IgnoreQueryFilters()
                        .AnyAsync(cr => cr.RentalId == rental.Id, innerCt);
                    if (!alreadyExists)
                    {
                        db.CustomerReviews.Add(new CustomerReview
                        {
                            Id = Guid.NewGuid(),
                            TenantId = rental.TenantId,
                            CustomerId = rental.CustomerId,
                            RentalId = rental.Id,
                            TimelinessScore = Math.Clamp(command.TimelinessScore, 0, 10),
                            ConditionScore = Math.Clamp(command.ConditionScore, 0, 10),
                            CommunicationScore = Math.Clamp(command.CommunicationScore, 0, 10),
                            CreatedAtUtc = now
                        });
                        createdCustomerReview = true;
                    }
                }

                await db.SaveChangesAsync(innerCt);
                return (RentalOperationResult.Ok(
                    RentalStatus.Completed,
                    now,
                    alreadyProcessed: false,
                    refunded: requestedRefund > 0m,
                    snapshot: rental), true);
            },
            tenantId: command.TenantId,
            cancellationToken: persistenceCt);

        // Phase 4: Post-commit side effects outside locks
        if (txResult.Succeeded && !txResult.AlreadyProcessed && txResult.RentalSnapshot is not null)
        {
            if (createdCustomerReview)
            {
                try
                {
                    await _trustCalculator.RecalculateAsync(txResult.RentalSnapshot.CustomerId, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Trust recalculation failed for customer {CustomerId}", txResult.RentalSnapshot.CustomerId);
                }
            }

            await _auditLogger.LogTenantActionAsync(
                command.TenantId,
                "RentalReturned",
                nameof(Rental),
                command.RentalId,
                $"Przyjęto zwrot sprzętu dla wypożyczenia {command.RentalId} (stan={command.EquipmentCondition}, zwrotKaucji={requestedRefund:0.00})",
                command.ActorUserId,
                command.ActorName,
                cancellationToken: CancellationToken.None);

            await _notifications.NotifyRentalStatusChangedAsync(
                command.TenantId,
                new RentalStatusChangedEvent(
                    command.RentalId,
                    RentalStatus.Completed.ToString(),
                    txResult.RentalSnapshot.IsSmsConfirmed,
                    txResult.RentalSnapshot.IsSmsConfirmationSent,
                    now),
                CancellationToken.None);

            await TrySyncGoogleCalendarAsync(command.RentalId);
        }

        return txResult;
    }

    public async Task<RentalOperationResult> CancelRentalAsync(RentalCancelCommand command, CancellationToken ct = default)
    {
        // Phase 1: Pre-flight authorization & payment checks outside DB locks
        Rental? preflight;
        decimal voucherRedeemedPreflight;
        await using (var preDb = await _dbFactory.CreateDbContextAsync(ct))
        {
            preflight = await preDb.Rentals
                .AsNoTracking()
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(r => r.Id == command.RentalId, ct);
            voucherRedeemedPreflight = preflight is null
                ? 0m
                : await preDb.VoucherRedemptions
                    .AsNoTracking()
                    .IgnoreQueryFilters()
                    .Where(vr => vr.RentalId == preflight.Id && vr.TenantId == preflight.TenantId)
                    .SumAsync(vr => (decimal?)vr.Amount, ct) ?? 0m;
        }

        if (preflight is null)
        {
            return RentalOperationResult.Fail(RentalOperationErrorKind.NotFound, "Nie znaleziono wypożyczenia.");
        }

        var ownedByCustomer = command.CallerCustomerId.HasValue && preflight.CustomerId == command.CallerCustomerId.Value;
        var managedByStaff = command.CallerIsStaff &&
            (command.CallerIsSuperAdmin || (command.CallerStaffTenantId != Guid.Empty && command.CallerStaffTenantId == preflight.TenantId));

        if (!ownedByCustomer && !managedByStaff)
        {
            return RentalOperationResult.Fail(RentalOperationErrorKind.NotFound, "Nie znaleziono wypożyczenia.");
        }

        if (preflight.Status == RentalStatus.Cancelled)
        {
            return RentalOperationResult.Ok(
                RentalStatus.Cancelled,
                DateTime.UtcNow,
                alreadyProcessed: true,
                refunded: false,
                snapshot: preflight);
        }

        if (command.ExpectedAttempt is Guid expected && preflight.PendingRefund?.AttemptId != expected)
            return new RefundBlocked(RefundQuote.Changed).For(preflight);

        var cancelKey = RentalRefunds.CancellationKey(preflight.Id);
        if (RentalGuards.CancellationBlock(preflight, voucherRedeemedPreflight, managedByStaff, DateTime.UtcNow) is { } reason)
            return RentalOperationResult.Fail(RentalOperationErrorKind.Conflict, reason, preflight.Status);
        if (command.BeforePickup && !RentalGuards.IsOpenBooking(preflight))
            return RentalOperationResult.Fail(RentalOperationErrorKind.Conflict, RentalGuards.AlreadyIssued, preflight.Status);

        var note = new CancellationNote(ByShop: managedByStaff && !ownedByCustomer, string.IsNullOrWhiteSpace(command.Reason) ? null : command.Reason.Trim());
        Guid? refundAttempt = null;
        if (RentalGuards.IsDepositCollected(preflight))
        {
            var admission = await RentalRefunds.SendAsync(_dbFactory, _paymentGateway, _logger, preflight,
                preflight.DepositAmount, cancelKey, ct, RefundQuote.Capture(preflight, voucherRedeemedPreflight),
                beforePickup: !managedByStaff, cancellation: note);
            if (admission is not RefundApproved approved)
                return admission is RefundBlocked refusal ? refusal.For(preflight)
                    : new RefundBlocked(RentalRefunds.InProgress).For(preflight);
            refundAttempt = approved.AttemptId;
        }
        var refunded = refundAttempt.HasValue;

        var persistenceCt = refunded ? CancellationToken.None : ct;
        var now = DateTime.UtcNow;

        // Phase 3: Atomic Serializable DB commit with 40001 retry
        var txResult = await PostgresSerializationRetry.ExecuteConditionalAsync(
            _dbFactory,
            async (db, isPostgres, innerCt) =>
            {
                var rental = isPostgres
                    ? await db.Rentals
                        .FromSqlInterpolated($"SELECT * FROM \"Rentals\" WHERE \"Id\" = {command.RentalId} FOR UPDATE")
                        .IgnoreQueryFilters()
                        .SingleOrDefaultAsync(innerCt)
                    : await db.Rentals
                        .IgnoreQueryFilters()
                        .FirstOrDefaultAsync(r => r.Id == command.RentalId, innerCt);

                if (rental is null)
                {
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.NotFound, "Nie znaleziono wypożyczenia."), false);
                }

                if (!RentalRefunds.MayCommit(rental, refundAttempt))
                    return (new RefundBlocked(RentalRefunds.InProgress).For(rental), false);

                if (rental.Status == RentalStatus.Cancelled)
                {
                    return (RentalOperationResult.Ok(
                        RentalStatus.Cancelled,
                        now,
                        alreadyProcessed: true,
                        refunded: refunded,
                        snapshot: rental), false);
                }

                if (rental.Status == RentalStatus.Completed || rental.ReturnedAtUtc.HasValue)
                {
                    if (refunded)
                    {
                        _logger.LogWarning(
                            "Reconciliation alert: concurrent CancelRentalAsync observed already-Completed rental {RentalId} after deposit refund; preserving Completed state.",
                            rental.Id);
                    }

                    return (RentalOperationResult.Fail(
                        RentalOperationErrorKind.Conflict,
                        "Zakończonego wypożyczenia nie można anulować.",
                        rental.Status), false);
                }

                // Po zwrocie pieniędzy wydanie jest zablokowane, więc ten wyścig dotyczy tylko rezerwacji bez depozytu.
                if (command.BeforePickup && !refunded && !RentalGuards.IsOpenBooking(rental))
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.Conflict, RentalGuards.AlreadyIssued, rental.Status), false);

                if (ownedByCustomer && !managedByStaff &&
                    (rental.Status is not (RentalStatus.Pending or RentalStatus.Confirmed) ||
                     rental.IssuedAtUtc.HasValue ||
                     rental.StartDateUtc <= (rental.PendingRefund?.StartedAtUtc ?? DateTime.UtcNow)))
                {
                    if (refunded)
                    {
                        _logger.LogWarning(
                            "Reconciliation alert: customer CancelRentalAsync raced with issuance/start for rental {RentalId} (status={Status}); preserving active state.",
                            rental.Id,
                            rental.Status);
                    }

                    return (RentalOperationResult.Fail(
                        RentalOperationErrorKind.Conflict,
                        "Wypożyczenia nie można już anulować online.",
                        rental.Status), false);
                }

                var voucherRedemptions = await db.VoucherRedemptions
                    .IgnoreQueryFilters()
                    .Where(vr => vr.RentalId == rental.Id)
                    .ToListAsync(innerCt);
                var totalVoucherRedeemed = voucherRedemptions.Sum(vr => vr.Amount);
                var txPaidAmount = RentalGuards.GetPaidAmount(rental);
                if (Math.Max(0m, txPaidAmount - totalVoucherRedeemed) > 0m)
                {
                    if (refunded)
                    {
                        _logger.LogWarning(
                            "Reconciliation alert: CancelRentalAsync observed concurrent non-voucher payment on rental {RentalId} after deposit refund; preserving rental state.",
                            rental.Id);
                    }

                    return (RentalOperationResult.Fail(
                        RentalOperationErrorKind.Conflict,
                        RentalGuards.PaidCancellation(managedByStaff),
                        rental.Status), false);
                }

                MarketplaceOrder? marketplaceOrder = null;
                if (rental.MarketplaceOrderId.HasValue)
                {
                    marketplaceOrder = isPostgres
                        ? await db.MarketplaceOrders
                            .FromSqlInterpolated($"SELECT * FROM \"MarketplaceOrders\" WHERE \"Id\" = {rental.MarketplaceOrderId.Value} FOR UPDATE")
                            .IgnoreQueryFilters()
                            .SingleOrDefaultAsync(innerCt)
                        : await db.MarketplaceOrders
                            .IgnoreQueryFilters()
                            .FirstOrDefaultAsync(o => o.Id == rental.MarketplaceOrderId.Value, innerCt);
                }

                var today = DateOnly.FromDateTime(SportRental.Admin.Services.Time.PolishTimeZone.Today);
                foreach (var vr in voucherRedemptions)
                {
                    var voucher = isPostgres
                        ? await db.Vouchers
                            .FromSqlInterpolated($"SELECT * FROM \"Vouchers\" WHERE \"Id\" = {vr.VoucherId} AND \"TenantId\" = {rental.TenantId} FOR UPDATE")
                            .IgnoreQueryFilters()
                            .SingleOrDefaultAsync(innerCt)
                        : await db.Vouchers
                            .IgnoreQueryFilters()
                            .FirstOrDefaultAsync(v => v.Id == vr.VoucherId && v.TenantId == rental.TenantId, innerCt);

                    if (voucher is not null)
                    {
                        voucher.RemainingBalance = Math.Min(
                            voucher.InitialBalance,
                            Math.Round(voucher.RemainingBalance + vr.Amount, 2, MidpointRounding.AwayFromZero));
                        if (voucher.Status == VoucherStatus.FullyRedeemed &&
                            voucher.RemainingBalance > 0m &&
                            (!voucher.ExpiresAt.HasValue || today <= voucher.ExpiresAt.Value))
                        {
                            voucher.Status = VoucherStatus.Active;
                        }
                    }

                    rental.PaidAmount = Math.Max(
                        0m,
                        Math.Round(rental.PaidAmount - vr.Amount, 2, MidpointRounding.AwayFromZero));
                }
                if (voucherRedemptions.Count > 0)
                {
                    db.VoucherRedemptions.RemoveRange(voucherRedemptions);
                }

                var discountRedemptions = await db.DiscountRedemptions
                    .IgnoreQueryFilters()
                    .Where(dr => dr.RentalId == rental.Id)
                    .ToListAsync(innerCt);
                foreach (var dr in discountRedemptions)
                {
                    var disc = isPostgres
                        ? await db.DiscountCodes
                            .FromSqlInterpolated($"SELECT * FROM \"DiscountCodes\" WHERE \"Id\" = {dr.DiscountCodeId} AND \"TenantId\" = {rental.TenantId} FOR UPDATE")
                            .IgnoreQueryFilters()
                            .SingleOrDefaultAsync(innerCt)
                        : await db.DiscountCodes
                            .IgnoreQueryFilters()
                            .FirstOrDefaultAsync(d => d.Id == dr.DiscountCodeId && d.TenantId == rental.TenantId, innerCt);

                    if (disc is not null && disc.UsedCount > 0)
                    {
                        disc.UsedCount--;
                    }
                }
                if (discountRedemptions.Count > 0)
                {
                    db.DiscountRedemptions.RemoveRange(discountRedemptions);
                }

                if (refunded)
                {
                    rental.PaidAmount = Math.Max(0m, rental.PaidAmount - rental.DepositAmount);
                    rental.DepositPaidAtUtc = null;
                    if (rental.PaidAmount <= 0m)
                    {
                        rental.PaymentStatus = "DepositRefunded";
                    }
                }
                else if (totalVoucherRedeemed > 0m && rental.PaidAmount <= 0m)
                {
                    rental.PaymentStatus = "Cancelled";
                }

                // Release physical stock counter if staff cancels an already-issued rental!
                if (rental.IssuedAtUtc.HasValue && !rental.ReturnedAtUtc.HasValue)
                {
                    await StockCustody.ReleaseAsync(db, isPostgres, rental.TenantId, rental.Id, innerCt);
                    rental.ReturnedAtUtc = now;
                }

                note = rental.PendingRefund?.Cancellation ?? note;
                rental.PendingRefund = null;
                rental.Status = RentalStatus.Cancelled;

                if (marketplaceOrder is not null)
                {
                    if (refunded)
                    {
                        MarketplaceOrderAccounting.ApplyRefund(marketplaceOrder, rental.DepositAmount, now);
                    }

                    var hasUncancelledRental = await db.Rentals.IgnoreQueryFilters()
                        .AnyAsync(other =>
                            other.MarketplaceOrderId == marketplaceOrder.Id &&
                            other.Id != rental.Id &&
                            other.Status != RentalStatus.Cancelled,
                            innerCt);
                    MarketplaceOrderAccounting.MarkRentalCancelled(marketplaceOrder, hasUncancelledRental, now);
                }

                await db.SaveChangesAsync(innerCt);
                return (RentalOperationResult.Ok(
                    RentalStatus.Cancelled,
                    now,
                    alreadyProcessed: false,
                    refunded: refunded,
                    snapshot: rental), true);
            },
            tenantId: null,
            cancellationToken: persistenceCt);

        if (txResult.Succeeded && !txResult.AlreadyProcessed && txResult.RentalSnapshot is not null)
        {
            await _auditLogger.LogTenantActionAsync(
                txResult.RentalSnapshot.TenantId,
                "RentalCancelled",
                nameof(Rental),
                command.RentalId,
                $"Anulowano wypożyczenie {command.RentalId} (zwrotKaucji={refunded}){(note.Reason is null ? "" : $": {note.Reason}")}",
                command.ActorUserId,
                command.ActorName,
                cancellationToken: CancellationToken.None);

            await _notifications.NotifyRentalStatusChangedAsync(
                txResult.RentalSnapshot.TenantId,
                new RentalStatusChangedEvent(
                    command.RentalId,
                    RentalStatus.Cancelled.ToString(),
                    txResult.RentalSnapshot.IsSmsConfirmed,
                    txResult.RentalSnapshot.IsSmsConfirmationSent,
                    now),
                CancellationToken.None);

            await TrySyncGoogleCalendarAsync(command.RentalId);
            if (_bookingMail is not null)
                await _bookingMail.CancelledAsync(command.RentalId, note, refunded);
        }

        return txResult;
    }

    public async Task<RentalOperationResult> RefundPaymentAsync(RentalRefundPaymentCommand command, CancellationToken ct = default)
    {
        if (command.TenantId == Guid.Empty)
            throw new UnauthorizedAccessException("Wymagany aktywny kontekst wypożyczalni (TenantId).");

        Rental? preflight;
        RefundQuote quote;
        await using (var preDb = await _dbFactory.CreateTenantDbContextAsync(command.TenantId, ct))
        {
            preflight = await preDb.Rentals
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == command.RentalId, ct);
            if (preflight is null)
                return RentalOperationResult.Fail(RentalOperationErrorKind.NotFound, "Nie znaleziono wypożyczenia.");
            quote = await RefundQuote.ReadAsync(preDb, preflight, ct);
        }

        if ((command.Expected is { } expected && quote != expected) ||
            (command.ExpectedAttempt is Guid attempt && preflight.PendingRefund?.AttemptId != attempt))
            return RentalOperationResult.Fail(RentalOperationErrorKind.Conflict, RefundQuote.Changed, preflight.Status);

        if (string.Equals(preflight.PaymentStatus?.Trim(), "Refunded", StringComparison.OrdinalIgnoreCase))
        {
            return RentalOperationResult.Ok(
                preflight.Status,
                DateTime.UtcNow,
                alreadyProcessed: true,
                snapshot: preflight);
        }

        if (!quote.CanRefund)
            return RentalOperationResult.Fail(RentalOperationErrorKind.Conflict, RefundQuote.NothingToReturn, preflight.Status);

        var target = command.Requested is RefundTarget.SecurityDeposit ? quote.DepositTarget : quote.Target;
        if (target.Amount <= 0m || command.Requested is { } choice && choice != target)
            return new RefundBlocked(RefundQuote.Changed).For(preflight);
        Guid? refundAttempt = null;
        if (target.Online)
        {
            var key = RefundQuote.ProviderKey(preflight.Id, target);
            var admission = await RentalRefunds.SendAsync(_dbFactory, _paymentGateway, _logger, preflight,
                target.Amount, key, ct, quote);
            if (admission is not RefundApproved approved)
                return admission is RefundBlocked refusal ? refusal.For(preflight)
                    : new RefundBlocked(RentalRefunds.InProgress).For(preflight);
            refundAttempt = approved.AttemptId;
        }
        var gatewayRefunded = refundAttempt.HasValue;

        var persistenceCt = gatewayRefunded ? CancellationToken.None : ct;
        var now = DateTime.UtcNow;
        decimal persistedRefundAmount = 0m;

        var txResult = await PostgresSerializationRetry.ExecuteConditionalAsync(
            _dbFactory,
            async (db, isPostgres, innerCt) =>
            {
                persistedRefundAmount = 0m;

                var rental = isPostgres
                    ? await db.Rentals
                        .FromSqlInterpolated($"SELECT * FROM \"Rentals\" WHERE \"Id\" = {command.RentalId} AND \"TenantId\" = {command.TenantId} FOR UPDATE")
                        .SingleOrDefaultAsync(innerCt)
                    : await db.Rentals
                        .FirstOrDefaultAsync(r => r.Id == command.RentalId && r.TenantId == command.TenantId, innerCt);

                if (rental is null)
                {
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.NotFound, "Nie znaleziono wypożyczenia."), false);
                }

                if (string.Equals(rental.PaymentStatus?.Trim(), "Refunded", StringComparison.OrdinalIgnoreCase))
                {
                    return (RentalOperationResult.Ok(
                        rental.Status,
                        now,
                        alreadyProcessed: true,
                        refunded: gatewayRefunded,
                        snapshot: rental), false);
                }

                if (!RentalRefunds.MayCommit(rental, refundAttempt))
                    return (new RefundBlocked(RentalRefunds.InProgress).For(rental), false);

                var current = await RefundQuote.ReadAsync(db, rental, innerCt);
                if (current != quote || rental.PaymentIntentId != preflight.PaymentIntentId)
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.Conflict, RefundQuote.Changed, rental.Status), false);

                MarketplaceOrder? marketplaceOrder = null;
                if (rental.MarketplaceOrderId.HasValue)
                {
                    marketplaceOrder = isPostgres
                        ? await db.MarketplaceOrders
                            .FromSqlInterpolated($"SELECT * FROM \"MarketplaceOrders\" WHERE \"Id\" = {rental.MarketplaceOrderId.Value} FOR UPDATE")
                            .IgnoreQueryFilters()
                            .SingleOrDefaultAsync(innerCt)
                        : await db.MarketplaceOrders
                            .IgnoreQueryFilters()
                            .FirstOrDefaultAsync(o => o.Id == rental.MarketplaceOrderId.Value, innerCt);
                }

                rental.PendingRefund = null;
                persistedRefundAmount = target.Amount;
                if (target is RefundTarget.RentalFee)
                {
                    // A cash/card refund excludes redeemed voucher credit. The
                    // original redemption stays on the booking until cancellation.
                    rental.PaidAmount = quote.VoucherAmount;
                    if (quote.VoucherAmount > 0m)
                    {
                        rental.PaidAtUtc = await db.VoucherRedemptions.AsNoTracking()
                            .Where(v => v.TenantId == rental.TenantId && v.RentalId == rental.Id)
                            .MaxAsync(v => (DateTime?)v.RedeemedAtUtc, innerCt);
                        rental.PaymentMethod = quote.Deposit > 0m && quote.DepositOnline ? "Voucher+Online" : "Voucher";
                        rental.PaymentStatus = quote.Deposit > 0m ? "DepositPaid" : "PartiallyPaid";
                    }
                    else
                    {
                        rental.PaidAtUtc = null;
                        rental.PaymentStatus = quote.Deposit > 0m ? "DepositPaid" : "Refunded";
                    }
                }
                else
                {
                    // Materialize a status-only legacy payment before replacing
                    // the status with the deposit settlement.
                    rental.PaidAmount = RentalGuards.GetPaidAmount(rental);
                    rental.DepositPaidAtUtc = null;
                    rental.ReturnDepositRefund = rental.DepositAmount;
                    rental.PaymentStatus = "DepositRefunded";

                    if (marketplaceOrder is not null)
                    {
                        MarketplaceOrderAccounting.ApplyRefund(marketplaceOrder, rental.DepositAmount, now);
                    }
                }

                await db.SaveChangesAsync(innerCt);
                return (RentalOperationResult.Ok(
                    rental.Status,
                    now,
                    alreadyProcessed: false,
                    refunded: gatewayRefunded,
                    snapshot: rental), true);
            },
            tenantId: command.TenantId,
            cancellationToken: persistenceCt);

        if (txResult.Succeeded && !txResult.AlreadyProcessed && txResult.RentalSnapshot is not null)
        {
            await _auditLogger.LogTenantActionAsync(
                command.TenantId,
                "PaymentRefunded",
                nameof(Rental),
                command.RentalId,
                $"Zwrócono płatność {persistedRefundAmount:0.00} zł dla wypożyczenia {command.RentalId} (stripe={gatewayRefunded})",
                command.ActorUserId,
                command.ActorName,
                cancellationToken: CancellationToken.None);
        }

        return txResult;
    }

    public async Task<RentalOperationResult> DeleteRentalAsync(RentalDeleteCommand command, CancellationToken ct = default)
    {
        if (command.TenantId == Guid.Empty)
            throw new UnauthorizedAccessException("Wymagany aktywny kontekst wypożyczalni (TenantId).");

        // Precheck poza transakcją Serializable: jeśli wynajem kwalifikuje się do usunięcia
        // i ma zsynchronizowane wydarzenie w Google Calendar, usuń je po stronie Google przed usunięciem rekordów DB.
        if (_googleCalendar is not null)
        {
            bool shouldDeleteCalendarEvent = false;
            await using (var precheckDb = await _dbFactory.CreateTenantDbContextAsync(command.TenantId, ct))
            {
                var precheckRental = await precheckDb.Rentals
                    .AsNoTracking()
                    .FirstOrDefaultAsync(r => r.Id == command.RentalId && r.TenantId == command.TenantId, ct);

                if (precheckRental is not null && precheckRental.PendingRefund is null && precheckRental.DamagePayment is null
                    && !(precheckRental.Status == RentalStatus.Active && !precheckRental.ReturnedAtUtc.HasValue)
                    && !RentalGuards.HoldsDeposit(precheckRental)
                    && !(precheckRental.MarketplaceOrderId.HasValue && RentalGuards.IsRentalPaid(precheckRental))
                    && !await precheckDb.Invoices.AnyAsync(i => i.RentalId == command.RentalId, ct)
                    && !(precheckRental.Status == RentalStatus.Completed
                         && await precheckDb.VoucherRedemptions.AnyAsync(vr => vr.RentalId == command.RentalId, ct))
                    && await precheckDb.GoogleCalendarEvents.AnyAsync(e => e.RentalId == command.RentalId, ct))
                {
                    shouldDeleteCalendarEvent = true;
                }
            }

            if (shouldDeleteCalendarEvent)
            {
                try
                {
                    await _googleCalendar.DeleteRentalEventAsync(command.TenantId, command.RentalId, ct);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Usunięcie wydarzenia z Google Calendar nie powiodło się dla usuwanego wynajmu {RentalId}", command.RentalId);
                }
            }
        }

        var now = DateTime.UtcNow;
        RentalStatus? deletedFromStatus = null;

        var result = await PostgresSerializationRetry.ExecuteConditionalAsync(
            _dbFactory,
            async (db, isPostgres, innerCt) =>
            {
                var tracked = isPostgres
                    ? await db.Rentals
                        .FromSqlInterpolated($"SELECT * FROM \"Rentals\" WHERE \"Id\" = {command.RentalId} AND \"TenantId\" = {command.TenantId} FOR UPDATE")
                        .SingleOrDefaultAsync(innerCt)
                    : await db.Rentals
                        .FirstOrDefaultAsync(r => r.Id == command.RentalId && r.TenantId == command.TenantId, innerCt);

                if (tracked is null)
                {
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.NotFound, "Wynajem nie istnieje lub został już usunięty."), false);
                }

                if (tracked.PendingRefund is not null)
                    return (new RefundBlocked(RentalRefunds.InProgress).For(tracked), false);
                if (tracked.DamagePayment is not null)
                    return (new RefundBlocked("Wynajem ma zapisaną wpłatę za szkodę. Zachowaj historię rozliczenia.").For(tracked), false);
                if (tracked.Status == RentalStatus.Active && !tracked.ReturnedAtUtc.HasValue)
                {
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.Conflict, "Nie można usunąć aktywnego wynajmu z wydanym sprzętem.", tracked.Status), false);
                }

                if (await db.Invoices.AnyAsync(i => i.RentalId == command.RentalId, innerCt))
                {
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.Conflict, "Nie można usunąć wynajmu z wystawioną fakturą VAT.", tracked.Status), false);
                }

                if (RentalGuards.HoldsDeposit(tracked))
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.Conflict, "Klient wpłacił depozyt. Najpierw anuluj rezerwację, żeby go oddać.", tracked.Status), false);

                if (tracked.MarketplaceOrderId.HasValue && RentalGuards.IsRentalPaid(tracked))
                {
                    return (RentalOperationResult.Fail(RentalOperationErrorKind.Conflict, "Nie można usunąć opłaconego zamówienia marketplace — użyj anulowania ze zwrotem płatności.", tracked.Status), false);
                }

                var voucherRedemptions = await db.VoucherRedemptions
                    .IgnoreQueryFilters()
                    .Where(vr => vr.RentalId == command.RentalId && vr.TenantId == command.TenantId)
                    .ToListAsync(innerCt);

                if (tracked.Status == RentalStatus.Completed && voucherRedemptions.Count > 0)
                {
                    return (RentalOperationResult.Fail(
                        RentalOperationErrorKind.Conflict,
                        "Nie można trwale usunąć zakończonego wynajmu rozliczonego voucherem — zachowaj rekord do rozliczeń salda karty podarunkowej.",
                        tracked.Status), false);
                }

                var discountRedemptions = await db.DiscountRedemptions
                    .IgnoreQueryFilters()
                    .Where(dr => dr.RentalId == command.RentalId && dr.TenantId == command.TenantId)
                    .ToListAsync(innerCt);

                // Dla niezrealizowanych wynajmów (Pending / Confirmed) przywróć saldo vouchera i licznik użyć kodu rabatowego
                if (tracked.Status != RentalStatus.Completed)
                {
                    var today = DateOnly.FromDateTime(SportRental.Admin.Services.Time.PolishTimeZone.Today);
                    foreach (var vr in voucherRedemptions)
                    {
                        var voucher = isPostgres
                            ? await db.Vouchers
                                .FromSqlInterpolated($"SELECT * FROM \"Vouchers\" WHERE \"Id\" = {vr.VoucherId} AND \"TenantId\" = {command.TenantId} FOR UPDATE")
                                .IgnoreQueryFilters()
                                .SingleOrDefaultAsync(innerCt)
                            : await db.Vouchers
                                .IgnoreQueryFilters()
                                .FirstOrDefaultAsync(v => v.Id == vr.VoucherId && v.TenantId == command.TenantId, innerCt);

                        if (voucher is not null)
                        {
                            voucher.RemainingBalance = Math.Min(
                                voucher.InitialBalance,
                                Math.Round(voucher.RemainingBalance + vr.Amount, 2, MidpointRounding.AwayFromZero));
                            if (voucher.Status == VoucherStatus.FullyRedeemed &&
                                voucher.RemainingBalance > 0m &&
                                (!voucher.ExpiresAt.HasValue || today <= voucher.ExpiresAt.Value))
                            {
                                voucher.Status = VoucherStatus.Active;
                            }
                        }
                    }

                    foreach (var dr in discountRedemptions)
                    {
                        var disc = isPostgres
                            ? await db.DiscountCodes
                                .FromSqlInterpolated($"SELECT * FROM \"DiscountCodes\" WHERE \"Id\" = {dr.DiscountCodeId} AND \"TenantId\" = {command.TenantId} FOR UPDATE")
                                .IgnoreQueryFilters()
                                .SingleOrDefaultAsync(innerCt)
                            : await db.DiscountCodes
                                .IgnoreQueryFilters()
                                .FirstOrDefaultAsync(d => d.Id == dr.DiscountCodeId && d.TenantId == command.TenantId, innerCt);

                        if (disc is not null && disc.UsedCount > 0)
                        {
                            disc.UsedCount--;
                        }
                    }
                }

                var itemIds = await db.RentalItems
                    .Where(i => i.RentalId == command.RentalId)
                    .Select(i => i.Id)
                    .ToListAsync(innerCt);
                if (itemIds.Count > 0)
                {
                    var itemReviews = await db.RentalItemReviews
                        .IgnoreQueryFilters()
                        .Where(rir => itemIds.Contains(rir.RentalItemId))
                        .ToListAsync(innerCt);
                    if (itemReviews.Count > 0)
                        db.RentalItemReviews.RemoveRange(itemReviews);
                }

                db.RentalReviews.RemoveRange(await db.RentalReviews.Where(rr => rr.RentalId == command.RentalId).ToListAsync(innerCt));
                db.CustomerReviews.RemoveRange(await db.CustomerReviews.Where(cr => cr.RentalId == command.RentalId).ToListAsync(innerCt));
                db.RentalReminderDeliveries.RemoveRange(await db.RentalReminderDeliveries.Where(d => d.RentalId == command.RentalId).ToListAsync(innerCt));
                db.RentalConfirmations.RemoveRange(await db.RentalConfirmations.Where(c => c.RentalId == command.RentalId).ToListAsync(innerCt));
                db.SmsConfirmations.RemoveRange(await db.SmsConfirmations.Where(s => s.RentalId == command.RentalId).ToListAsync(innerCt));
                db.GoogleCalendarEvents.RemoveRange(await db.GoogleCalendarEvents.Where(e => e.RentalId == command.RentalId).ToListAsync(innerCt));

                if (voucherRedemptions.Count > 0)
                    db.VoucherRedemptions.RemoveRange(voucherRedemptions);
                if (discountRedemptions.Count > 0)
                    db.DiscountRedemptions.RemoveRange(discountRedemptions);

                var items = await db.RentalItems.Where(i => i.RentalId == command.RentalId).ToListAsync(innerCt);
                if (items.Count > 0)
                    db.RentalItems.RemoveRange(items);

                deletedFromStatus = tracked.Status;
                db.Rentals.Remove(tracked);
                await db.SaveChangesAsync(innerCt);

                return (RentalOperationResult.Ok(deletedFromStatus.Value, now), true);
            },
            tenantId: command.TenantId,
            cancellationToken: ct);

        if (result.Succeeded)
        {
            await _auditLogger.LogTenantActionAsync(
                command.TenantId,
                "DeleteRental",
                nameof(Rental),
                command.RentalId,
                $"Trwale usunięto wypożyczenie {command.RentalId} (poprzedni status: {deletedFromStatus})",
                command.ActorUserId,
                command.ActorName,
                cancellationToken: CancellationToken.None);
        }

        return result;
    }

    private static string FormatConditionLabel(string? condition) =>
        (condition ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "good" or "ok" => "Stan: dobry",
            "minor" => "Stan: drobne uszkodzenia",
            "damaged" => "Stan: poważne uszkodzenia",
            "lost" => "Stan: zagubiony",
            _ => string.Empty
        };

    private static string? CombineNotes(string prefix, string? userNotes)
    {
        if (string.IsNullOrWhiteSpace(prefix))
            return string.IsNullOrWhiteSpace(userNotes) ? null : userNotes.Trim();

        return string.IsNullOrWhiteSpace(userNotes)
            ? prefix
            : $"{prefix}. {userNotes.Trim()}";
    }

    private async Task TrySyncGoogleCalendarAsync(Guid rentalId)
    {
        if (_googleCalendar is null)
            return;

        try
        {
            await _googleCalendar.SyncRentalAsync(rentalId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Synchronizacja Google Calendar nie powiodła się dla wynajmu {RentalId}", rentalId);
        }
    }
}
