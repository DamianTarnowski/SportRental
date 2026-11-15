using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services;

/// <summary>
/// Faza 9b — vouchery / karty podarunkowe.
/// </summary>
public interface IVoucherService
{
    Task<Voucher> CreateAsync(Guid tenantId, decimal balance, string? toName, string? toEmail,
        DateOnly? expires, Guid? createdByUserId, CancellationToken ct = default);
    Task<VoucherValidationResult> ValidateAsync(string code, CancellationToken ct = default, Guid? tenantId = null);
    Task<bool> RedeemAsync(Guid voucherId, Guid rentalId, Guid tenantId, decimal amount, CancellationToken ct = default);
    Task<bool> CancelAsync(Guid tenantId, Guid voucherId, CancellationToken ct = default);
    Task<IReadOnlyList<Voucher>> ListAsync(Guid tenantId, CancellationToken ct = default);
}

public sealed record VoucherValidationResult(
    bool IsValid,
    Guid? VoucherId,
    decimal RemainingBalance,
    string? Reason);

public sealed class VoucherService : IVoucherService
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly ILogger<VoucherService> _logger;

    public VoucherService(IDbContextFactory<ApplicationDbContext> dbFactory, ILogger<VoucherService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task<Voucher> CreateAsync(Guid tenantId, decimal balance, string? toName, string? toEmail,
        DateOnly? expires, Guid? createdByUserId, CancellationToken ct = default)
    {
        if (balance <= 0) throw new ArgumentException("Saldo musi być dodatnie.", nameof(balance));

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        string code;
        for (int attempt = 0; ; attempt++)
        {
            code = GenerateCode();
            var taken = await db.Vouchers.IgnoreQueryFilters().AnyAsync(v => v.Code == code, ct);
            if (!taken) break;
            if (attempt > 5) throw new InvalidOperationException("Nie udało się wygenerować unikalnego kodu.");
        }

        var voucher = new Voucher
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Code = code,
            IssuedToName = string.IsNullOrWhiteSpace(toName) ? null : toName.Trim(),
            IssuedToEmail = string.IsNullOrWhiteSpace(toEmail) ? null : toEmail.Trim(),
            InitialBalance = Math.Round(balance, 2, MidpointRounding.AwayFromZero),
            RemainingBalance = Math.Round(balance, 2, MidpointRounding.AwayFromZero),
            ExpiresAt = expires,
            Status = VoucherStatus.Active,
            CreatedAtUtc = DateTime.UtcNow,
            CreatedByUserId = createdByUserId
        };
        db.Vouchers.Add(voucher);
        await db.SaveChangesAsync(ct);

        _logger.LogInformation("Voucher {Code} created with balance {Balance}", code, balance);
        return voucher;
    }

    public async Task<VoucherValidationResult> ValidateAsync(string code, CancellationToken ct = default, Guid? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(code))
            return new VoucherValidationResult(false, null, 0, "Pusty kod.");

        if (tenantId.HasValue && tenantId.Value == Guid.Empty)
            return new VoucherValidationResult(false, null, 0, "Brak kontekstu wypożyczalni.");

        var normalized = code.Trim().ToUpperInvariant();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var voucher = await db.Vouchers
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.Code == normalized, ct);

        if (voucher == null || (tenantId.HasValue && voucher.TenantId != tenantId.Value))
            return new VoucherValidationResult(false, null, 0, "Voucher nieznany.");

        if (voucher.Status == VoucherStatus.Cancelled)
            return new VoucherValidationResult(false, null, 0, "Voucher anulowany.");
        if (voucher.Status == VoucherStatus.Expired)
            return new VoucherValidationResult(false, null, 0, "Voucher wygasł.");
        if (voucher.Status == VoucherStatus.FullyRedeemed)
            return new VoucherValidationResult(false, null, 0, "Voucher w pełni wykorzystany.");

        var today = DateOnly.FromDateTime(PolishTimeZone.Today);
        if (voucher.ExpiresAt.HasValue && today > voucher.ExpiresAt.Value)
            return new VoucherValidationResult(false, voucher.Id, 0,
                $"Voucher wygasł {voucher.ExpiresAt.Value:dd.MM.yyyy}.");

        if (voucher.RemainingBalance <= 0)
            return new VoucherValidationResult(false, voucher.Id, 0, "Saldo zerowe.");

        return new VoucherValidationResult(true, voucher.Id, voucher.RemainingBalance, null);
    }

    public async Task<bool> RedeemAsync(Guid voucherId, Guid rentalId, Guid tenantId, decimal amount, CancellationToken ct = default)
    {
        if (voucherId == Guid.Empty || rentalId == Guid.Empty || tenantId == Guid.Empty || amount <= 0m)
            return false;

        var today = DateOnly.FromDateTime(PolishTimeZone.Today);
        string? redeemedCode = null;
        decimal redeemedAmount = 0m;
        decimal remainingAfter = 0m;

        var redeemed = await PostgresSerializationRetry.ExecuteConditionalAsync(
            _dbFactory,
            async (db, isPostgres, innerCt) =>
            {
                var exists = await db.VoucherRedemptions
                    .AnyAsync(r => r.VoucherId == voucherId && r.RentalId == rentalId, innerCt);
                if (exists)
                    return (true, false);

                var voucher = isPostgres
                    ? await db.Vouchers
                        .FromSqlInterpolated($"SELECT * FROM \"Vouchers\" WHERE \"Id\" = {voucherId} AND \"TenantId\" = {tenantId} FOR UPDATE")
                        .FirstOrDefaultAsync(innerCt)
                    : await db.Vouchers
                        .FirstOrDefaultAsync(v => v.Id == voucherId && v.TenantId == tenantId, innerCt);

                if (voucher == null || voucher.TenantId != tenantId)
                    return (false, false);

                if (voucher.Status != VoucherStatus.Active)
                    return (false, false);

                if (voucher.ExpiresAt.HasValue && today > voucher.ExpiresAt.Value)
                    return (false, false);

                if (voucher.RemainingBalance <= 0m)
                    return (false, false);

                var applied = Math.Min(Math.Round(amount, 2, MidpointRounding.AwayFromZero), voucher.RemainingBalance);
                if (applied <= 0m)
                    return (false, false);

                db.VoucherRedemptions.Add(new VoucherRedemption
                {
                    Id = Guid.NewGuid(),
                    VoucherId = voucherId,
                    RentalId = rentalId,
                    TenantId = tenantId,
                    RedeemedAtUtc = DateTime.UtcNow,
                    Amount = applied
                });

                voucher.RemainingBalance = Math.Round(voucher.RemainingBalance - applied, 2, MidpointRounding.AwayFromZero);
                if (voucher.RemainingBalance <= 0.001m)
                {
                    voucher.RemainingBalance = 0m;
                    voucher.Status = VoucherStatus.FullyRedeemed;
                }

                redeemedCode = voucher.Code;
                redeemedAmount = applied;
                remainingAfter = voucher.RemainingBalance;

                await db.SaveChangesAsync(innerCt);
                return (true, true);
            },
            tenantId: tenantId,
            cancellationToken: ct);

        if (redeemed && redeemedCode is not null)
        {
            _logger.LogInformation(
                "Voucher {Code} redeemed {Amount} for rental {RentalId}, remaining {Balance}",
                redeemedCode,
                redeemedAmount,
                rentalId,
                remainingAfter);
        }

        return redeemed;
    }

    public async Task<bool> CancelAsync(Guid tenantId, Guid voucherId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        var voucher = await db.Vouchers.FirstOrDefaultAsync(v => v.Id == voucherId, ct);
        if (voucher == null || voucher.Status != VoucherStatus.Active)
            return false;

        voucher.Status = VoucherStatus.Cancelled;
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Voucher {Code} cancelled by tenant {TenantId}", voucher.Code, tenantId);
        return true;
    }

    public async Task<IReadOnlyList<Voucher>> ListAsync(Guid tenantId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);
        return await db.Vouchers
            .AsNoTracking()
            .OrderByDescending(v => v.CreatedAtUtc)
            .ToListAsync(ct);
    }

    /// <summary>VCH-XXXX-XXXX-XXXX (16 znaków alfanumerycznych z myślnikami)</summary>
    private static string GenerateCode()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // bez 0/O/I/1 dla czytelności
        var bytes = new byte[16];
        RandomNumberGenerator.Fill(bytes);
        var sb = new System.Text.StringBuilder("VCH-");
        for (int i = 0; i < 16; i++)
        {
            if (i > 0 && i % 4 == 0) sb.Append('-');
            sb.Append(chars[bytes[i] % chars.Length]);
        }
        return sb.ToString();
    }
}
