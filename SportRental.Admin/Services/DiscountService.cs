using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services;

/// <summary>
/// Faza 9a — walidacja + naliczenie zniżki + atomowa rejestracja redemption.
/// </summary>
public interface IDiscountService
{
    Task<DiscountValidationResult> ValidateAsync(Guid tenantId, string code, decimal orderAmount, CancellationToken ct = default);
    Task<bool> RedeemAsync(Guid tenantId, Guid discountCodeId, Guid rentalId, decimal appliedAmount, CancellationToken ct = default);
}

public sealed record DiscountValidationResult(
    bool IsValid,
    Guid? DiscountCodeId,
    decimal DiscountAmount,
    string? Reason);

public sealed class DiscountService : IDiscountService
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbFactory;
    private readonly ILogger<DiscountService> _logger;

    public DiscountService(IDbContextFactory<ApplicationDbContext> dbFactory, ILogger<DiscountService> logger)
    {
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public async Task<DiscountValidationResult> ValidateAsync(Guid tenantId, string code, decimal orderAmount, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        db.RequireTenant(tenantId);

        if (string.IsNullOrWhiteSpace(code))
            return new DiscountValidationResult(false, null, 0, "Pusty kod.");
        if (orderAmount < 0m)
            return new DiscountValidationResult(false, null, 0, "Nieprawidłowa kwota zamówienia.");

        var normalized = code.Trim().ToUpperInvariant();

        var disc = await db.DiscountCodes
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Code == normalized, ct);

        if (disc == null)
            return new DiscountValidationResult(false, null, 0, "Kod nieznany.");

        if (!disc.IsActive)
            return new DiscountValidationResult(false, null, 0, "Kod nieaktywny.");

        var today = DateOnly.FromDateTime(PolishTimeZone.Today);
        if (disc.ValidFrom.HasValue && today < disc.ValidFrom.Value)
            return new DiscountValidationResult(false, null, 0, $"Kod aktywny od {disc.ValidFrom.Value:dd.MM.yyyy}.");
        if (disc.ValidTo.HasValue && today > disc.ValidTo.Value)
            return new DiscountValidationResult(false, null, 0, $"Kod wygasł {disc.ValidTo.Value:dd.MM.yyyy}.");

        if (disc.MaxUses.HasValue && disc.UsedCount >= disc.MaxUses.Value)
            return new DiscountValidationResult(false, null, 0, "Limit użyć kodu wyczerpany.");

        if (disc.MinOrderAmount.HasValue && orderAmount < disc.MinOrderAmount.Value)
            return new DiscountValidationResult(false, null, 0,
                $"Min. wartość zamówienia dla tego kodu: {disc.MinOrderAmount.Value:N2} zł.");

        var amount = disc.Type switch
        {
            DiscountType.Percentage => Math.Min(orderAmount, Math.Round(orderAmount * (disc.Value / 100m), 2, MidpointRounding.AwayFromZero)),
            DiscountType.FixedAmount => Math.Min(disc.Value, orderAmount),
            _ => 0m
        };

        return new DiscountValidationResult(true, disc.Id, amount, null);
    }

    public async Task<bool> RedeemAsync(Guid tenantId, Guid discountCodeId, Guid rentalId, decimal appliedAmount, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            throw new UnauthorizedAccessException("Wymagany aktywny kontekst wypożyczalni (TenantId).");

        if (discountCodeId == Guid.Empty || rentalId == Guid.Empty || appliedAmount <= 0m)
            return false;

        var today = DateOnly.FromDateTime(PolishTimeZone.Today);
        string? redeemedCode = null;

        var redeemed = await PostgresSerializationRetry.ExecuteConditionalAsync(
            _dbFactory,
            async (db, isPostgres, innerCt) =>
            {
                var exists = await db.DiscountRedemptions
                    .AnyAsync(r => r.DiscountCodeId == discountCodeId && r.RentalId == rentalId, innerCt);
                if (exists)
                    return (true, false);

                var disc = isPostgres
                    ? await db.DiscountCodes
                        .FromSqlInterpolated($"SELECT * FROM \"DiscountCodes\" WHERE \"Id\" = {discountCodeId} AND \"TenantId\" = {tenantId} FOR UPDATE")
                        .SingleOrDefaultAsync(innerCt)
                    : await db.DiscountCodes
                        .FirstOrDefaultAsync(d => d.Id == discountCodeId && d.TenantId == tenantId, innerCt);

                if (disc == null || !disc.IsActive)
                    return (false, false);

                if (disc.ValidFrom.HasValue && today < disc.ValidFrom.Value)
                    return (false, false);
                if (disc.ValidTo.HasValue && today > disc.ValidTo.Value)
                    return (false, false);
                if (disc.MaxUses.HasValue && disc.UsedCount >= disc.MaxUses.Value)
                    return (false, false);

                db.DiscountRedemptions.Add(new DiscountRedemption
                {
                    Id = Guid.NewGuid(),
                    DiscountCodeId = discountCodeId,
                    RentalId = rentalId,
                    TenantId = tenantId,
                    RedeemedAtUtc = DateTime.UtcNow,
                    AppliedAmount = Math.Round(appliedAmount, 2, MidpointRounding.AwayFromZero)
                });
                disc.UsedCount++;
                redeemedCode = disc.Code;

                await db.SaveChangesAsync(innerCt);
                return (true, true);
            },
            tenantId: tenantId,
            cancellationToken: ct);

        if (redeemed && redeemedCode is not null)
        {
            _logger.LogInformation(
                "Discount {Code} redeemed for rental {RentalId} (amount {Amount})",
                redeemedCode,
                rentalId,
                appliedAmount);
        }

        return redeemed;
    }
}
