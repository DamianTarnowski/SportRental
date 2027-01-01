using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using SportRental.Admin.Services.Ai;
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
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly IRentalLifecycleService _rentalLifecycle;
    private readonly ISmsSender _sms;
    private readonly IAuditLogger _auditLogger;
    private readonly AiProposals _proposals;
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
        _proposals = new AiProposals(cache);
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
        // Notatka jest jedna na całe konto. Zapis na wspólnym koncie zobaczyłyby też inne wypożyczalnie.
        if (customer.TenantId != tenantId || await db.IsSharedCustomerAsync(tenantId, customer.Id, ct))
            return JsonSerializer.Serialize(new { error = "shared_customer", message = Customers.CustomerEditor.SharedMessage });

        var actualMode = (mode ?? "append").ToLowerInvariant();
        var stamp = $"[{PolishTimeZone.Now:dd.MM.yyyy HH:mm}] {notes}";
        var newNotes = actualMode switch
        {
            "replace" => stamp,
            _ => string.IsNullOrWhiteSpace(customer.Notes) ? stamp : customer.Notes + "\n" + stamp
        };

        var actor = new AiActor(actorUserId, actorName);
        var summary = actualMode == "replace"
            ? $"Notatka klienta {customer.FullName} zmieni się na: „{notes.Trim()}”"
            : $"Do notatki klienta {customer.FullName} dopiszę: „{notes.Trim()}”";
        var proposal = new AiProposal("update_customer_notes", customer.Id.ToString("N"), summary,
            new JsonObject { ["customer_id_or_email"] = customer.Id.ToString(), ["notes"] = notes, ["mode"] = actualMode },
            $"{actualMode}\n{notes.Trim()}\n{customer.Notes}", NormalizeRequestId(requestId));
        if (_proposals.MustAsk(aiMode, confirm, tenantId, actor, proposal))
        {
            await _auditLogger.LogTenantActionAsync(
                tenantId,
                "AiWrite.Suggest.UpdateCustomerNotes",
                nameof(Customer),
                customer.Id,
                $"Propozycja aktualizacji notatki klienta {customer.FullName} (tryb={actualMode})",
                actorUserId,
                actorName,
                cancellationToken: ct);

            return AiProposals.Preview(proposal, aiMode, new
            {
                customer = customer.FullName,
                customerId = customer.Id,
                mode = actualMode,
                currentNotes = customer.Notes ?? "(brak)",
                newNotesAfterChange = newNotes
            });
        }

        AiChanges.Add(db, tenantId, actor, $"Notatka klienta {customer.FullName}: „{notes.Trim()}”",
            [new CustomerNotesStep(customer.Id, customer.Notes, newNotes)]);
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
        var proposal = new AiProposal("mark_rental_returned", rentalId.ToString("N"),
            $"Oznaczę zwrot sprzętu od klienta {rental.Customer?.FullName ?? "(nieznany)"}, stan: {normalizedCondition}",
            new JsonObject { ["rental_id"] = rentalId.ToString(), ["condition"] = normalizedCondition, ["return_notes"] = returnNotes },
            $"{normalizedCondition}\n{returnNotes?.Trim() ?? string.Empty}", NormalizeRequestId(requestId));

        if (_proposals.MustAsk(aiMode, confirm, tenantId, new AiActor(actorUserId, actorName), proposal))
        {
            await _auditLogger.LogTenantActionAsync(
                tenantId,
                "AiWrite.Suggest.MarkRentalReturned",
                nameof(Rental),
                rentalId,
                $"Propozycja oznaczenia zwrotu wypożyczenia {rentalId} (stan={normalizedCondition})",
                actorUserId,
                actorName,
                cancellationToken: ct);

            return AiProposals.Preview(proposal, aiMode, new
            {
                rentalId = rental.Id,
                customer = rental.Customer?.FullName ?? "(nieznany)",
                currentStatus = rental.Status.ToString(),
                plannedEnd = rental.EndDateUtc.ToPolishTime(),
                condition = normalizedCondition,
                returnNotes,
                afterChange = "Status → Completed, ReturnedAtUtc → teraz, zwolnienie stanu magazynowego"
            });
        }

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

        var proposal = new AiProposal("send_reminder_sms", rentalId.ToString("N"), $"Wyślę SMS do klienta {fullName} ({phone}): „{msg}”",
            new JsonObject { ["rental_id"] = rentalId.ToString(), ["custom_message"] = msg }, $"{phone.Trim()}\n{msg}", NormalizeRequestId(requestId));
        if (_proposals.MustAsk(aiMode, confirm, tenantId, new AiActor(actorUserId, actorName), proposal))
        {
            await _auditLogger.LogTenantActionAsync(
                tenantId,
                "AiWrite.Suggest.SendReminderSms",
                nameof(Rental),
                rentalId,
                $"Propozycja wysłania SMS przypomnienia dla wypożyczenia {rentalId} do {phone}",
                actorUserId,
                actorName,
                cancellationToken: ct);

            return AiProposals.Preview(proposal, aiMode, new
            {
                to = phone,
                customer = fullName,
                rentalId,
                message = msg,
                chars = msg.Length
            });
        }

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

    internal static string NormalizeRequestId(string? requestId) =>
        string.IsNullOrWhiteSpace(requestId) ? Guid.NewGuid().ToString("N") : requestId.Trim();

    internal static async Task<AiWriteMode> GetTenantAiWriteModeAsync(ApplicationDbContext db, Guid tenantId, CancellationToken ct)
    {
        var configured = await db.Tenants
            .AsNoTracking()
            .Where(t => t.Id == tenantId)
            .Select(t => (AiWriteMode?)t.AiWriteMode)
            .FirstOrDefaultAsync(ct);

        return configured ?? AiWriteMode.Suggest;
    }
}
