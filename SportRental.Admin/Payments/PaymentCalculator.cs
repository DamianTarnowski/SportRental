using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Admin.Payments;

internal static class PaymentCalculator
{
    public static async Task<PaymentComputationResult> ComputeAsync(
        Guid tenantId,
        PaymentQuoteRequest req,
        ApplicationDbContext db,
        CancellationToken ct,
        bool allowMixedTenants = true)
    {
        ArgumentNullException.ThrowIfNull(req);

        if (req.RentalGroups is { Count: > 0 })
            return await ComputeGroupedAsync(req.RentalGroups, db, ct);

        return await ComputeFlatAsync(tenantId, req, db, ct, allowMixedTenants);
    }

    internal static decimal ComputeDiscountAmount(DiscountCode disc, decimal orderAmount)
    {
        if (orderAmount <= 0m)
            return 0m;

        return disc.Type switch
        {
            DiscountType.Percentage => Math.Min(
                orderAmount,
                Math.Round(orderAmount * (disc.Value / 100m), 2, MidpointRounding.AwayFromZero)),
            DiscountType.FixedAmount => Math.Min(
                Math.Round(disc.Value, 2, MidpointRounding.AwayFromZero),
                orderAmount),
            _ => 0m
        };
    }

    private static async Task<PaymentComputationResult> ComputeGroupedAsync(
        IReadOnlyList<RentalGroupQuoteRequest> groups,
        ApplicationDbContext db,
        CancellationToken ct)
    {
        if (groups.Count == 0)
            throw new InvalidOperationException("Koszyk jest pusty.");
        if (groups.Count > 10)
            throw new InvalidOperationException("Jedno zamówienie może obejmować maksymalnie 10 wypożyczalni.");
        if (groups.Any(group => group.TenantId == Guid.Empty))
            throw new InvalidOperationException("Każda grupa musi wskazywać wypożyczalnię.");
        if (groups.GroupBy(group => group.TenantId).Any(group => group.Count() > 1))
            throw new InvalidOperationException("Jedna wypożyczalnia może wystąpić tylko raz w zamówieniu.");

        var allProductIds = groups.SelectMany(group => group.Items).Select(item => item.ProductId).ToList();
        if (allProductIds.Count == 0)
            throw new InvalidOperationException("Koszyk jest pusty.");
        if (allProductIds.Count > 50)
            throw new InvalidOperationException("Jedno zamówienie może zawierać maksymalnie 50 produktów.");
        if (allProductIds.Distinct().Count() != allProductIds.Count)
            throw new InvalidOperationException("Produkt może należeć tylko do jednej grupy rezerwacji.");

        var results = new List<PaymentComputationResult>(groups.Count);
        foreach (var group in groups)
        {
            var flatRequest = new PaymentQuoteRequest
            {
                StartDateUtc = group.StartDateUtc,
                EndDateUtc = group.EndDateUtc,
                Items = group.Items,
                RentalType = group.RentalType,
                HoursRented = group.HoursRented,
                DiscountCode = group.DiscountCode,
                VoucherCode = group.VoucherCode
            };
            results.Add(await ComputeFlatAsync(
                group.TenantId,
                flatRequest,
                db,
                ct,
                allowMixedTenants: false));
        }

        return new PaymentComputationResult(
            results.Sum(result => result.TotalAmount),
            results.Sum(result => result.DepositAmount),
            results.Max(result => result.RentalDays),
            results.SelectMany(result => result.ProductPrices).ToDictionary(pair => pair.Key, pair => pair.Value),
            results.SelectMany(result => result.ProductTenants).ToDictionary(pair => pair.Key, pair => pair.Value),
            results.SelectMany(result => result.Tenants).OrderBy(group => group.TenantId).ToList(),
            SubtotalBeforeDiscounts: results.Sum(result => result.SubtotalBeforeDiscounts),
            DiscountAmount: results.Sum(result => result.DiscountAmount),
            VoucherAmount: results.Sum(result => result.VoucherAmount),
            AmountDueAtPickup: results.Sum(result => result.AmountDueAtPickup));
    }

    private static async Task<PaymentComputationResult> ComputeFlatAsync(
        Guid tenantId,
        PaymentQuoteRequest req,
        ApplicationDbContext db,
        CancellationToken ct,
        bool allowMixedTenants)
    {
        if (!PolishRentalTime.IsStartSafelyInFuture(req.StartDateUtc, DateTime.UtcNow))
            throw new InvalidOperationException("Data rozpoczęcia musi być co najmniej 2 minuty w przyszłości.");
        if (req.EndDateUtc <= req.StartDateUtc)
            throw new InvalidOperationException("Data zakończenia musi być późniejsza od rozpoczęcia.");

        var duration = req.EndDateUtc - req.StartDateUtc;
        if (duration > TimeSpan.FromDays(365))
            throw new InvalidOperationException("Maksymalny okres wynajmu to 365 dni.");
        if (req.Items.Count == 0)
            throw new InvalidOperationException("Koszyk jest pusty.");
        if (req.Items.Any(i => i.Quantity <= 0))
            throw new InvalidOperationException("Ilość każdego produktu musi być większa od zera.");
        if (req.Items.GroupBy(i => i.ProductId).Any(g => g.Count() > 1))
            throw new InvalidOperationException("Koszyk zawiera zduplikowane produkty.");

        var isHourly = req.RentalType == RentalTypeDto.Hourly;
        if (isHourly && req.HoursRented is not (>= 1 and <= 24))
            throw new InvalidOperationException("Wynajem godzinowy musi trwać od 1 do 24 godzin.");
        if (isHourly)
        {
            var billedHours = (int)Math.Ceiling(duration.TotalHours);
            if (duration > TimeSpan.FromHours(24) || billedHours != req.HoursRented)
            {
                throw new InvalidOperationException(
                    "Liczba godzin wynajmu nie odpowiada wybranemu terminowi.");
            }
        }

        var productIds = req.Items.Select(i => i.ProductId).ToList();
        var products = await db.Products
            .IgnoreQueryFilters()
            .Where(p => productIds.Contains(p.Id) && p.IsActive && p.Available && !p.Disabled && !p.IsDeleted &&
                        p.AvailableQuantity > 0 &&
                        db.Tenants.IgnoreQueryFilters().Any(t => t.Id == p.TenantId && !t.IsDemo))
            .Select(p => new
            {
                p.Id,
                p.TenantId,
                p.DailyPrice,
                p.HourlyPrice,
                p.AvailableQuantity
            })
            .ToListAsync(ct);

        if (products.Count != productIds.Count)
            throw new InvalidOperationException("Co najmniej jeden produkt jest nieaktywny lub niedostępny.");

        if (!allowMixedTenants && tenantId == Guid.Empty)
            throw new InvalidOperationException("TenantId jest wymagany, gdy mieszanie wypożyczalni jest wyłączone.");
        if (!allowMixedTenants && products.Any(p => p.TenantId != tenantId))
            throw new InvalidOperationException("Produkty muszą należeć do wybranej wypożyczalni.");
        if (isHourly && products.Any(p => !p.HourlyPrice.HasValue || p.HourlyPrice <= 0))
            throw new InvalidOperationException("Co najmniej jeden produkt nie jest dostępny w wynajmie godzinowym.");

        foreach (var item in req.Items)
        {
            var product = products.Single(p => p.Id == item.ProductId);
            if (item.Quantity > product.AvailableQuantity)
                throw new InvalidOperationException("Wybrana ilość przekracza stan magazynowy.");
        }

        // Daily rentals and DateOnly price rules are defined in the shop's local
        // calendar. Counting the UTC interval directly overcharges a rental that
        // spans the autumn DST change (09:00 -> 09:00 is 25 elapsed UTC hours, but
        // still one rental day in Europe/Warsaw).
        var startLocal = PolishTimeZone.FromUtc(req.StartDateUtc);
        var endLocal = PolishTimeZone.FromUtc(req.EndDateUtc);
        var rentalDays = Math.Max(1, (int)Math.Ceiling((endLocal - startLocal).TotalDays));
        var firstRentalDay = DateOnly.FromDateTime(startLocal);
        var rules = isHourly
            ? new List<PriceRule>()
            : await LoadApplicableRulesAsync(db, productIds, firstRentalDay, rentalDays, ct);

        var computedItems = new List<(Guid TenantId, ComputedRentalItem Item)>();
        foreach (var requestItem in req.Items)
        {
            var product = products.Single(p => p.Id == requestItem.ProductId);
            decimal subtotal;
            if (isHourly)
            {
                subtotal = product.HourlyPrice!.Value * requestItem.Quantity * req.HoursRented!.Value;
            }
            else
            {
                subtotal = 0m;
                for (var dayOffset = 0; dayOffset < rentalDays; dayOffset++)
                {
                    var day = firstRentalDay.AddDays(dayOffset);
                    var dayRule = rules
                        .Where(r => r.ProductId == product.Id && r.FromDate <= day && r.ToDate >= day)
                        .OrderByDescending(r => r.Priority)
                        .ThenByDescending(r => r.CreatedAtUtc)
                        .FirstOrDefault();
                    subtotal += ResolveDailyPrice(product.DailyPrice, dayRule) * requestItem.Quantity;
                }
            }

            computedItems.Add((product.TenantId, new ComputedRentalItem(
                product.Id,
                requestItem.Quantity,
                product.DailyPrice,
                product.HourlyPrice,
                Math.Round(subtotal, 2, MidpointRounding.AwayFromZero))));
        }

        var subtotalBeforeDiscounts = computedItems.Sum(x => x.Item.Subtotal);
        if (subtotalBeforeDiscounts <= 0)
            throw new InvalidOperationException("Wartość zamówienia musi być większa od zera.");

        // Kaucja zabezpiecza fizyczną wartość sprzętu niezależnie od rabatów promocyjnych na usługę najmu.
        var deposit = Math.Round(subtotalBeforeDiscounts * 0.3m, 2, MidpointRounding.AwayFromZero);
        var tenantGroups = computedItems
            .GroupBy(x => x.TenantId)
            .OrderBy(g => g.Key)
            .ToList();

        if (tenantGroups.Count > 1 &&
            (!string.IsNullOrWhiteSpace(req.DiscountCode) || !string.IsNullOrWhiteSpace(req.VoucherCode)))
        {
            throw new InvalidOperationException(
                "Kod rabatowy oraz voucher w zamówieniu wielopunktowym należy przypisać do wybranej wypożyczalni.");
        }

        var tenantBreakdowns = new List<TenantPaymentBreakdown>(tenantGroups.Count);
        decimal allocatedDeposit = 0m;

        for (var index = 0; index < tenantGroups.Count; index++)
        {
            var group = tenantGroups[index];
            var tenantSubtotal = group.Sum(x => x.Item.Subtotal);
            var tenantDeposit = index == tenantGroups.Count - 1
                ? deposit - allocatedDeposit
                : Math.Round(deposit * (tenantSubtotal / subtotalBeforeDiscounts), 2, MidpointRounding.AwayFromZero);
            allocatedDeposit += tenantDeposit;

            var (appliedDiscountCode, discountAmount) = await ResolveDiscountAsync(
                db,
                group.Key,
                req.DiscountCode,
                tenantSubtotal,
                ct);
            var tenantTotal = Math.Max(
                0m,
                Math.Round(tenantSubtotal - discountAmount, 2, MidpointRounding.AwayFromZero));

            var (appliedVoucherCode, voucherAmount) = await ResolveVoucherAsync(
                db,
                group.Key,
                req.VoucherCode,
                tenantTotal,
                ct);
            var amountDueAtPickup = Math.Max(
                0m,
                Math.Round(tenantTotal - voucherAmount, 2, MidpointRounding.AwayFromZero));

            tenantBreakdowns.Add(new TenantPaymentBreakdown(
                group.Key,
                req.StartDateUtc,
                req.EndDateUtc,
                req.RentalType,
                req.HoursRented,
                rentalDays,
                tenantTotal,
                tenantDeposit,
                group.Select(x => x.Item).ToList(),
                SubtotalBeforeDiscounts: tenantSubtotal,
                AppliedDiscountCode: appliedDiscountCode,
                DiscountAmount: discountAmount,
                AppliedVoucherCode: appliedVoucherCode,
                VoucherAmount: voucherAmount,
                AmountDueAtPickup: amountDueAtPickup));
        }

        var totalAfterDiscounts = tenantBreakdowns.Sum(x => x.TotalAmount);
        var totalDiscountAmount = tenantBreakdowns.Sum(x => x.DiscountAmount);
        var totalVoucherAmount = tenantBreakdowns.Sum(x => x.VoucherAmount);
        var totalDueAtPickup = tenantBreakdowns.Sum(x => x.AmountDueAtPickup);

        return new PaymentComputationResult(
            totalAfterDiscounts,
            deposit,
            rentalDays,
            products.ToDictionary(p => p.Id, p => p.DailyPrice),
            products.ToDictionary(p => p.Id, p => p.TenantId),
            tenantBreakdowns,
            SubtotalBeforeDiscounts: subtotalBeforeDiscounts,
            DiscountAmount: totalDiscountAmount,
            VoucherAmount: totalVoucherAmount,
            AmountDueAtPickup: totalDueAtPickup);
    }

    private static async Task<(string? Code, decimal Amount)> ResolveDiscountAsync(
        ApplicationDbContext db,
        Guid tenantId,
        string? rawCode,
        decimal orderSubtotal,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawCode))
            return (null, 0m);

        var normalized = rawCode.Trim().ToUpperInvariant();
        var disc = await db.DiscountCodes
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.TenantId == tenantId && d.Code == normalized, ct);

        if (disc is null)
            throw new InvalidOperationException($"Kod rabatowy „{normalized}” jest nieznany dla tej wypożyczalni.");
        if (!disc.IsActive)
            throw new InvalidOperationException($"Kod rabatowy „{normalized}” jest nieaktywny.");

        var today = DateOnly.FromDateTime(PolishTimeZone.Today);
        if (disc.ValidFrom.HasValue && today < disc.ValidFrom.Value)
            throw new InvalidOperationException($"Kod rabatowy „{normalized}” będzie aktywny od {disc.ValidFrom.Value:dd.MM.yyyy}.");
        if (disc.ValidTo.HasValue && today > disc.ValidTo.Value)
            throw new InvalidOperationException($"Kod rabatowy „{normalized}” wygasł {disc.ValidTo.Value:dd.MM.yyyy}.");
        if (disc.MaxUses.HasValue && disc.UsedCount >= disc.MaxUses.Value)
            throw new InvalidOperationException($"Limit użyć kodu rabatowego „{normalized}” został wyczerpany.");
        if (disc.MinOrderAmount.HasValue && orderSubtotal < disc.MinOrderAmount.Value)
            throw new InvalidOperationException(
                $"Minimalna wartość zamówienia dla kodu „{normalized}” wynosi {disc.MinOrderAmount.Value:N2} zł.");

        var amount = ComputeDiscountAmount(disc, orderSubtotal);
        if (amount <= 0m)
            throw new InvalidOperationException($"Kod rabatowy „{normalized}” nie obniża kwoty tego zamówienia.");

        return (normalized, amount);
    }

    private static async Task<(string? Code, decimal Amount)> ResolveVoucherAsync(
        ApplicationDbContext db,
        Guid tenantId,
        string? rawCode,
        decimal amountAfterDiscount,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawCode))
            return (null, 0m);

        var normalized = rawCode.Trim().ToUpperInvariant();
        if (amountAfterDiscount <= 0m)
            throw new InvalidOperationException("Cena wynajmu wynosi już 0,00 zł — voucher nie jest potrzebny.");

        var voucher = await db.Vouchers
            .IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.TenantId == tenantId && v.Code == normalized, ct);

        if (voucher is null)
            throw new InvalidOperationException($"Voucher „{normalized}” jest nieznany dla tej wypożyczalni.");
        if (voucher.Status == VoucherStatus.Cancelled)
            throw new InvalidOperationException($"Voucher „{normalized}” został anulowany.");
        if (voucher.Status == VoucherStatus.Expired)
            throw new InvalidOperationException($"Voucher „{normalized}” wygasł.");
        if (voucher.Status == VoucherStatus.FullyRedeemed)
            throw new InvalidOperationException($"Voucher „{normalized}” został już w pełni wykorzystany.");

        var today = DateOnly.FromDateTime(PolishTimeZone.Today);
        if (voucher.ExpiresAt.HasValue && today > voucher.ExpiresAt.Value)
            throw new InvalidOperationException($"Voucher „{normalized}” wygasł {voucher.ExpiresAt.Value:dd.MM.yyyy}.");
        if (voucher.RemainingBalance <= 0m)
            throw new InvalidOperationException($"Voucher „{normalized}” ma zerowe saldo.");

        var applied = Math.Min(
            amountAfterDiscount,
            Math.Round(voucher.RemainingBalance, 2, MidpointRounding.AwayFromZero));

        return (normalized, applied);
    }

    private static async Task<List<PriceRule>> LoadApplicableRulesAsync(
        ApplicationDbContext db,
        List<Guid> productIds,
        DateOnly firstDay,
        int rentalDays,
        CancellationToken ct)
    {
        var lastDay = firstDay.AddDays(rentalDays - 1);
        return await db.PriceRules
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(r => productIds.Contains(r.ProductId) && r.IsActive &&
                        r.FromDate <= lastDay && r.ToDate >= firstDay)
            .ToListAsync(ct);
    }

    private static decimal ResolveDailyPrice(decimal basePrice, PriceRule? rule)
    {
        if (rule is null)
            return basePrice;

        var resolved = rule.Type switch
        {
            PriceRuleType.Multiplier => basePrice * rule.Value,
            PriceRuleType.FixedAdd => basePrice + rule.Value,
            PriceRuleType.FixedReplace => rule.Value,
            _ => basePrice
        };
        return Math.Max(0m, Math.Round(resolved, 2, MidpointRounding.AwayFromZero));
    }
}
