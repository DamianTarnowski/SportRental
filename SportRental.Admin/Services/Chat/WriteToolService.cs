using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Sms;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Chat;

/// <summary>
/// AI write-actions service with configurable per-tenant policy (<see cref="AiWriteMode.Suggest"/>
/// vs <see cref="AiWriteMode.AutoExecute"/>), server-side confirmation state in <see cref="IMemoryCache"/>,
/// unified <see cref="IRentalLifecycleService"/> execution, and full <see cref="IAuditLogger"/> audit trail.
/// </summary>
public sealed class WriteToolService
{
    private static readonly TimeSpan ProposalTtl = TimeSpan.FromMinutes(10);

    private sealed record PendingWriteProposal(string RequestId, string PayloadSha256);

    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly IRentalLifecycleService _rentalLifecycle;
    private readonly ISmsSender _sms;
    private readonly IAuditLogger _auditLogger;
    private readonly IMemoryCache _cache;
    private readonly ILogger<WriteToolService> _logger;

    public WriteToolService(
        IDbContextFactory<ApplicationDbContext> dbFactory,
        IRentalLifecycleService rentalLifecycle,
        ISmsSender sms,
        IAuditLogger auditLogger,
        IMemoryCache cache,
        ILogger<WriteToolService> logger)
    {
        _dbFactory = dbFactory;
        _rentalLifecycle = rentalLifecycle;
        _sms = sms;
        _auditLogger = auditLogger;
        _cache = cache;
        _logger = logger;
    }

    public async Task<string> UpdateCustomerNotesAsync(
        Guid tenantId,
        string customerIdOrEmail,
        string notes,
        string? mode,
        bool confirm,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default,
        string? requestId = null)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);

        var aiMode = await GetTenantAiWriteModeAsync(db, tenantId, ct);

        Customer? customer;
        if (Guid.TryParse(customerIdOrEmail, out var cid))
        {
            customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == cid, ct);
        }
        else
        {
            customer = await db.Customers.FirstOrDefaultAsync(
                c => c.Email == customerIdOrEmail || c.PhoneNumber == customerIdOrEmail, ct);
        }

        if (customer is null)
            return JsonSerializer.Serialize(new { error = "customer_not_found", query = customerIdOrEmail });

        var actualMode = (mode ?? "append").ToLowerInvariant();
        var stamp = $"[{PolishTimeZone.Now:dd.MM.yyyy HH:mm}] {notes}";
        var newNotes = actualMode switch
        {
            "replace" => stamp,
            _ => string.IsNullOrWhiteSpace(customer.Notes) ? stamp : customer.Notes + "\n" + stamp
        };

        var effectiveRequestId = NormalizeRequestId(requestId);
        var payloadSha256 = ComputePayloadHash($"{actualMode}\n{notes.Trim()}");
        var proposalKey = BuildProposalKey(tenantId, actorUserId, actorName, "update_customer_notes", customer.Id.ToString("N"));
        if (ShouldGateBehindConfirmation(aiMode, confirm, proposalKey, effectiveRequestId, payloadSha256))
        {
            _cache.Set(proposalKey, new PendingWriteProposal(effectiveRequestId, payloadSha256), ProposalTtl);
            await _auditLogger.LogTenantActionAsync(
                tenantId,
                "AiWrite.Suggest.UpdateCustomerNotes",
                nameof(Customer),
                customer.Id,
                $"Propozycja aktualizacji notatki klienta {customer.FullName} (tryb={actualMode})",
                actorUserId,
                actorName,
                cancellationToken: ct);

            return JsonSerializer.Serialize(new
            {
                awaiting_confirmation = true,
                mode = aiMode.ToString(),
                action = "update_customer_notes",
                preview = new
                {
                    customer = customer.FullName,
                    customerId = customer.Id,
                    mode = actualMode,
                    currentNotes = customer.Notes ?? "(brak)",
                    newNotesAfterChange = newNotes
                },
                hint = "Pokaż preview użytkownikowi i poproś o explicit zgodę. Wywołaj ponownie z confirm=true gdy potwierdzi."
            });
        }

        _cache.Remove(proposalKey);
        customer.Notes = newNotes;
        await db.SaveChangesAsync(ct);

        var auditAction = aiMode == AiWriteMode.AutoExecute
            ? "AiWrite.AutoExecute.UpdateCustomerNotes"
            : "AiWrite.Confirmed.UpdateCustomerNotes";

        await _auditLogger.LogTenantActionAsync(
            tenantId,
            auditAction,
            nameof(Customer),
            customer.Id,
            $"Zaktualizowano notatki klienta {customer.FullName} przez asystenta AI (tryb={actualMode})",
            actorUserId,
            actorName,
            cancellationToken: ct);

        _logger.LogInformation("WriteTool: notes updated for customer {Id} mode={Mode} aiMode={AiMode}", customer.Id, actualMode, aiMode);
        return JsonSerializer.Serialize(new { saved = true, mode = aiMode.ToString(), customerId = customer.Id, customer = customer.FullName });
    }

    public async Task<string> MarkRentalReturnedAsync(
        Guid tenantId,
        Guid rentalId,
        string? condition,
        string? returnNotes,
        bool confirm,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default,
        string? requestId = null)
    {
        Rental? rental;
        AiWriteMode aiMode;
        await using (var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct))
        {
            aiMode = await GetTenantAiWriteModeAsync(db, tenantId, ct);
            rental = await db.Rentals
                .AsNoTracking()
                .Include(r => r.Customer)
                .FirstOrDefaultAsync(r => r.Id == rentalId, ct);
        }

        if (rental is null)
            return JsonSerializer.Serialize(new { error = "rental_not_found", rentalId });

        if (rental.Status == RentalStatus.Completed || rental.ReturnedAtUtc.HasValue)
            return JsonSerializer.Serialize(new { error = "already_completed", rentalId });

        if (rental.Status == RentalStatus.Cancelled)
            return JsonSerializer.Serialize(new { error = "rental_cancelled", rentalId });

        if (!rental.IssuedAtUtc.HasValue)
            return JsonSerializer.Serialize(new { error = "rental_not_issued", details = "Sprzęt nie został jeszcze wydany klientowi.", rentalId });

        var normalizedCondition = (condition ?? "ok").Trim().ToLowerInvariant();
        var effectiveRequestId = NormalizeRequestId(requestId);
        var payloadSha256 = ComputePayloadHash($"{normalizedCondition}\n{returnNotes?.Trim() ?? string.Empty}");
        var proposalKey = BuildProposalKey(tenantId, actorUserId, actorName, "mark_rental_returned", rentalId.ToString("N"));

        if (ShouldGateBehindConfirmation(aiMode, confirm, proposalKey, effectiveRequestId, payloadSha256))
        {
            _cache.Set(proposalKey, new PendingWriteProposal(effectiveRequestId, payloadSha256), ProposalTtl);
            await _auditLogger.LogTenantActionAsync(
                tenantId,
                "AiWrite.Suggest.MarkRentalReturned",
                nameof(Rental),
                rentalId,
                $"Propozycja oznaczenia zwrotu wypożyczenia {rentalId} (stan={normalizedCondition})",
                actorUserId,
                actorName,
                cancellationToken: ct);

            return JsonSerializer.Serialize(new
            {
                awaiting_confirmation = true,
                mode = aiMode.ToString(),
                action = "mark_rental_returned",
                preview = new
                {
                    rentalId = rental.Id,
                    customer = rental.Customer?.FullName ?? "(nieznany)",
                    currentStatus = rental.Status.ToString(),
                    plannedEnd = rental.EndDateUtc.ToPolishTime(),
                    condition = normalizedCondition,
                    returnNotes,
                    afterChange = "Status → Completed, ReturnedAtUtc → teraz, zwolnienie stanu magazynowego"
                },
                hint = "Pokaż preview userowi. Po explicit zgodzie wywołaj z confirm=true."
            });
        }

        _cache.Remove(proposalKey);

        var formattedNotes = string.IsNullOrWhiteSpace(returnNotes)
            ? "Zwrot przez asystenta AI"
            : $"Zwrot przez asystenta AI: {returnNotes.Trim()}";

        var lifecycleResult = await _rentalLifecycle.ReturnRentalAsync(
            new RentalReturnCommand(
                TenantId: tenantId,
                RentalId: rentalId,
                EquipmentCondition: normalizedCondition,
                ReturnNotes: formattedNotes,
                DepositRefund: null,
                DamageCharge: null,
                RequireExplicitDepositSettlement: true,
                ActorUserId: actorUserId,
                ActorName: actorName),
            ct);

        if (!lifecycleResult.Succeeded)
        {
            return JsonSerializer.Serialize(new
            {
                error = lifecycleResult.ErrorKind.ToString().ToLowerInvariant(),
                details = lifecycleResult.ErrorMessage,
                rentalId
            });
        }

        var auditAction = aiMode == AiWriteMode.AutoExecute
            ? "AiWrite.AutoExecute.MarkRentalReturned"
            : "AiWrite.Confirmed.MarkRentalReturned";

        await _auditLogger.LogTenantActionAsync(
            tenantId,
            auditAction,
            nameof(Rental),
            rentalId,
            $"Oznaczono zwrot wypożyczenia {rentalId} przez asystenta AI (stan={normalizedCondition})",
            actorUserId,
            actorName,
            cancellationToken: ct);

        _logger.LogInformation("WriteTool: rental {Id} marked as returned via RentalLifecycleService (condition={Cond}, aiMode={AiMode})", rentalId, normalizedCondition, aiMode);

        return JsonSerializer.Serialize(new
        {
            saved = true,
            mode = aiMode.ToString(),
            rentalId,
            newStatus = "Completed",
            returnedAt = lifecycleResult.TimestampUtc
        });
    }

    public async Task<string> SendReminderSmsAsync(
        Guid tenantId,
        Guid rentalId,
        string? customMessage,
        bool confirm,
        Guid? actorUserId = null,
        string? actorName = null,
        CancellationToken ct = default,
        string? requestId = null)
    {
        await using var db = await _dbFactory.CreateTenantDbContextAsync(tenantId, ct);
        var aiMode = await GetTenantAiWriteModeAsync(db, tenantId, ct);

        var rental = await db.Rentals
            .AsNoTracking()
            .Include(r => r.Customer)
            .FirstOrDefaultAsync(r => r.Id == rentalId, ct);

        if (rental is null)
            return JsonSerializer.Serialize(new { error = "rental_not_found", rentalId });

        if (!rental.IssuedAtUtc.HasValue || rental.ReturnedAtUtc.HasValue)
        {
            return JsonSerializer.Serialize(new
            {
                error = "reminder_not_applicable",
                reason = !rental.IssuedAtUtc.HasValue ? "rental_not_issued" : "rental_already_returned",
                rentalId
            });
        }

        var phone = rental.Customer?.PhoneNumber;
        if (string.IsNullOrWhiteSpace(phone))
            return JsonSerializer.Serialize(new { error = "no_phone_number", rentalId });

        var fullName = rental.Customer?.FullName ?? "Klient";
        var msg = string.IsNullOrWhiteSpace(customMessage)
            ? $"SportRental: Cześć {fullName.Split(' ')[0]}, przypominamy o zwrocie sprzętu (planowany do {rental.EndDateUtc.ToPolishTime():dd.MM HH:mm})."
            : customMessage.Length > 320 ? customMessage[..320] : customMessage;

        var effectiveRequestId = NormalizeRequestId(requestId);
        var payloadSha256 = ComputePayloadHash($"{phone.Trim()}\n{msg}");
        var proposalKey = BuildProposalKey(tenantId, actorUserId, actorName, "send_reminder_sms", rentalId.ToString("N"));
        if (ShouldGateBehindConfirmation(aiMode, confirm, proposalKey, effectiveRequestId, payloadSha256))
        {
            _cache.Set(proposalKey, new PendingWriteProposal(effectiveRequestId, payloadSha256), ProposalTtl);
            await _auditLogger.LogTenantActionAsync(
                tenantId,
                "AiWrite.Suggest.SendReminderSms",
                nameof(Rental),
                rentalId,
                $"Propozycja wysłania SMS przypomnienia dla wypożyczenia {rentalId} do {phone}",
                actorUserId,
                actorName,
                cancellationToken: ct);

            return JsonSerializer.Serialize(new
            {
                awaiting_confirmation = true,
                mode = aiMode.ToString(),
                action = "send_reminder_sms",
                preview = new
                {
                    to = phone,
                    customer = fullName,
                    rentalId,
                    message = msg,
                    chars = msg.Length
                },
                hint = "Pokaż preview userowi. Wyślij dopiero po explicit zgodzie (confirm=true)."
            });
        }

        _cache.Remove(proposalKey);

        try
        {
            await _sms.SendReminderAsync(phone, fullName, msg, ct);

            var auditAction = aiMode == AiWriteMode.AutoExecute
                ? "AiWrite.AutoExecute.SendReminderSms"
                : "AiWrite.Confirmed.SendReminderSms";

            await _auditLogger.LogTenantActionAsync(
                tenantId,
                auditAction,
                nameof(Rental),
                rentalId,
                $"Wysłano SMS przypomnienia przez asystenta AI do {phone}",
                actorUserId,
                actorName,
                cancellationToken: ct);

            _logger.LogInformation("WriteTool: reminder SMS sent for rental {Id} to {Phone} (aiMode={AiMode})", rentalId, phone, aiMode);
            return JsonSerializer.Serialize(new { sent = true, mode = aiMode.ToString(), to = phone, rentalId });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "WriteTool: SMS send failed for {RentalId}", rentalId);
            return JsonSerializer.Serialize(new { error = "sms_send_failed", details = "Nie udało się wysłać wiadomości SMS." });
        }
    }

    private bool ShouldGateBehindConfirmation(
        AiWriteMode aiMode,
        bool confirmFlag,
        string proposalKey,
        string requestId,
        string payloadSha256)
    {
        if (aiMode == AiWriteMode.AutoExecute)
            return false;

        if (!confirmFlag)
            return true;

        // Suggest mode requires a prior server-side proposal from a DIFFERENT user turn (RequestId)
        // AND an identical canonical payload hash — preventing both single-turn prompt injection
        // ([confirm:false, confirm:true] in one turn) and payload-swap attacks.
        if (!_cache.TryGetValue(proposalKey, out PendingWriteProposal? proposal) || proposal is null)
            return true;

        if (string.Equals(proposal.RequestId, requestId, StringComparison.Ordinal))
            return true;

        if (!string.Equals(proposal.PayloadSha256, payloadSha256, StringComparison.Ordinal))
            return true;

        return false;
    }

    private static string NormalizeRequestId(string? requestId) =>
        string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("N") : requestId.Trim();

    private static string ComputePayloadHash(string canonicalPayload) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalPayload)));

    private static async Task<AiWriteMode> GetTenantAiWriteModeAsync(ApplicationDbContext db, Guid tenantId, CancellationToken ct)
    {
        var configured = await db.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => (AiWriteMode?)t.AiWriteMode)
            .FirstOrDefaultAsync(ct);

        return configured ?? AiWriteMode.Suggest;
    }

    private static string BuildProposalKey(Guid tenantId, Guid? actorUserId, string? actorName, string action, string targetKey)
    {
        var actor = actorUserId?.ToString("N")
            ?? (!string.IsNullOrWhiteSpace(actorName) ? actorName.Trim().ToLowerInvariant() : "anon");
        return $"ai-write-proposal:{tenantId:N}:{actor}:{action}:{targetKey}";
    }
}
