using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Guards;

/// Centralne reguły biznesowe pilnujące spójności wydań, płatności i dostępności sprzętu.
/// Używane zarówno przed zapisem wynajmu (conflict guard), w KPI finansowych, jak i przed wydaniem.
public static class RentalGuards
{
    /// Zwraca powód blokady wydania lub null gdy można wydać sprzęt.
    public static string? GetIssueBlockReason(Rental rental)
    {
        if (string.IsNullOrEmpty(rental.ContractUrl))
            return "Brak wygenerowanej umowy — wygeneruj umowę przed wydaniem.";
        if (!IsRentalPaid(rental))
        {
            var paidAmount = GetPaidAmount(rental);
            return paidAmount > 0m
                ? $"Pozostało do zapłaty {GetOutstandingAmount(rental):0.00} zł."
                : $"Brak płatności — status: {(string.IsNullOrEmpty(rental.PaymentStatus) ? "nie pobrano" : rental.PaymentStatus)}.";
        }
        if (rental.Status == RentalStatus.Cancelled)
            return "Wynajem jest anulowany.";
        if (rental.Status == RentalStatus.Completed || rental.IssuedAtUtc.HasValue)
            return "Wynajem był już wydany.";
        return null;
    }

    public static bool CanIssue(Rental rental) => GetIssueBlockReason(rental) is null;

    /// Zwraca faktycznie zaksięgowaną kwotę. PaidAmount jest źródłem prawdy dla nowych
    /// rekordów; fallback utrzymuje poprawny odczyt danych sprzed migracji.
    public static bool IsRentalPaid(Rental rental)
    {
        if (rental.Status == RentalStatus.Cancelled)
            return false;

        if (rental.TotalAmount <= 0m)
            return true;

        return GetPaidAmount(rental) >= rental.TotalAmount;
    }

    public static bool HasAnyPayment(Rental rental) => GetPaidAmount(rental) > 0m;

    public static decimal GetOutstandingAmount(Rental rental)
    {
        var rentalFeeOutstanding = Math.Max(0m, rental.TotalAmount - GetPaidAmount(rental));
        var damageOutstanding = Math.Max(
            0m,
            Math.Max(0m, rental.DamageCharge ?? 0m) - GetRetainedDeposit(rental));
        return rentalFeeOutstanding + damageOutstanding;
    }

    private static decimal GetRetainedDeposit(Rental rental)
    {
        if (!rental.ReturnDepositRefund.HasValue)
            return 0m;

        var status = rental.PaymentStatus?.Trim() ?? string.Empty;
        var wasCollected = rental.DepositPaidAtUtc.HasValue ||
                           string.Equals(status, "DepositPaid", StringComparison.OrdinalIgnoreCase) ||
                           rental.ReturnDepositRefund.Value > 0m;
        return wasCollected
            ? Math.Max(0m, rental.DepositAmount - Math.Max(0m, rental.ReturnDepositRefund.Value))
            : 0m;
    }

    public static decimal GetPaidAmount(Rental rental)
    {
        var status = rental.PaymentStatus?.Trim() ?? string.Empty;
        if (status is "Refunded" or "refunded")
            return 0m;

        if (status is "DepositRefunded" or "depositrefunded")
        {
            if ((rental.ReturnDepositRefund.HasValue || rental.PaidAtUtc.HasValue) && rental.PaidAmount > 0m)
                return Math.Min(Math.Max(0m, rental.TotalAmount), rental.PaidAmount);

            return 0m;
        }

        if (rental.PaidAmount > 0m)
            return Math.Min(Math.Max(0m, rental.TotalAmount), rental.PaidAmount);

        return status is "succeeded" or "Succeeded" or "paid" or "Paid"
            ? Math.Max(0m, rental.TotalAmount)
            : 0m;
    }

    public static bool IsDepositCollected(Rental rental) =>
        rental.DepositAmount > 0m &&
        !rental.ReturnDepositRefund.HasValue &&
        !string.Equals(rental.PaymentStatus?.Trim(), "DepositRefunded", StringComparison.OrdinalIgnoreCase) &&
        (rental.DepositPaidAtUtc.HasValue ||
         string.Equals(rental.PaymentStatus?.Trim(), "DepositPaid", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Wylicza kwotę faktycznie pobraną w zadanym oknie UTC [fromUtc, toUtc), rozbijając zaliczkę
    /// (<paramref name="depositPaidAtUtc"/>) od dopłaty końcowej (<paramref name="paidAtUtc"/>)
    /// z wykluczeniem anulowanych/szkicowych rezerwacji oraz nadpłat powyżej TotalAmount.
    /// Wspólne źródło prawdy dla Dashboardu i widoku /admin/payments.
    /// </summary>
    public static decimal GetCollectedInUtcWindow(Rental rental, DateTime fromUtc, DateTime toUtc) =>
        GetCollectedInUtcWindow(
            rental.Status,
            GetPaidAmount(rental),
            rental.DepositAmount,
            rental.DepositPaidAtUtc,
            rental.PaidAtUtc,
            fromUtc,
            toUtc);

    public static decimal GetCollectedInUtcWindow(
        RentalStatus status,
        decimal effectivePaidAmount,
        decimal depositAmount,
        DateTime? depositPaidAtUtc,
        DateTime? paidAtUtc,
        DateTime fromUtc,
        DateTime toUtc)
    {
        if (status is RentalStatus.Cancelled or RentalStatus.Draft || effectivePaidAmount <= 0m)
            return 0m;

        if (!depositPaidAtUtc.HasValue)
            return IsInUtcWindow(paidAtUtc, fromUtc, toUtc) ? effectivePaidAmount : 0m;

        var depositPart = Math.Min(effectivePaidAmount, Math.Max(0m, depositAmount));
        var balancePart = Math.Max(0m, effectivePaidAmount - depositPart);

        var total = depositPart > 0m && IsInUtcWindow(depositPaidAtUtc, fromUtc, toUtc) ? depositPart : 0m;
        if (balancePart > 0m && IsInUtcWindow(paidAtUtc, fromUtc, toUtc))
            total += balancePart;

        return total;
    }

    public static int GetReceiptCountInUtcWindow(
        RentalStatus status,
        decimal effectivePaidAmount,
        decimal depositAmount,
        DateTime? depositPaidAtUtc,
        DateTime? paidAtUtc,
        DateTime fromUtc,
        DateTime toUtc)
    {
        if (status is RentalStatus.Cancelled or RentalStatus.Draft || effectivePaidAmount <= 0m)
            return 0;

        if (!depositPaidAtUtc.HasValue)
            return IsInUtcWindow(paidAtUtc, fromUtc, toUtc) ? 1 : 0;

        var depositPart = Math.Min(effectivePaidAmount, Math.Max(0m, depositAmount));
        var count = depositPart > 0m && IsInUtcWindow(depositPaidAtUtc, fromUtc, toUtc) ? 1 : 0;
        if (effectivePaidAmount > depositPart && IsInUtcWindow(paidAtUtc, fromUtc, toUtc))
            count++;

        return count;
    }

    private static bool IsInUtcWindow(DateTime? timestampUtc, DateTime fromUtc, DateTime toUtc) =>
        timestampUtc.HasValue && timestampUtc.Value >= fromUtc && timestampUtc.Value < toUtc;

    /// Sprawdza ilościową dostępność produktu w zadanym terminie.
    /// Zwraca null, gdy żądana ilość mieści się w stanie po odjęciu rezerwacji,
    /// albo czytelny powód blokady. Przy edycji można wykluczyć bieżący wynajem.
    public static async Task<string?> GetReservationConflictAsync(
        ApplicationDbContext db,
        Guid tenantId,
        Guid productId,
        int requestedQuantity,
        DateTime startUtc,
        DateTime endUtc,
        Guid? excludeRentalId = null,
        CancellationToken ct = default)
    {
        if (endUtc <= startUtc) return "Data końca musi być po dacie początku.";
        if (requestedQuantity <= 0) return "Ilość sprzętu musi być większa od zera.";

        var product = await db.Products
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(candidate => candidate.Id == productId && candidate.TenantId == tenantId)
            .Select(candidate => new { candidate.Name, candidate.AvailableQuantity })
            .SingleOrDefaultAsync(ct);

        if (product is null)
            return "Produkt nie istnieje albo nie należy do tej wypożyczalni.";

        var excludeId = excludeRentalId ?? Guid.Empty;

        var blockingRentals = db.Rentals
            .AsNoTracking()
            .IgnoreQueryFilters()
            .WhereInventoryBlocking()
            .Where(rental => rental.TenantId == tenantId
                && rental.StartDateUtc < endUtc
                && rental.EndDateUtc > startUtc);

        if (excludeId != Guid.Empty)
            blockingRentals = blockingRentals.Where(rental => rental.Id != excludeId);

        var reservedQuantity = await db.RentalItems
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(item => item.ProductId == productId)
            .Join(
                blockingRentals,
                item => item.RentalId,
                rental => rental.Id,
                (item, rental) => item.Quantity)
            .SumAsync(quantity => (int?)quantity, ct) ?? 0;

        var nowUtc = DateTime.UtcNow;
        var activeHoldQuantity = await db.ReservationHolds
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(hold => hold.TenantId == tenantId
                && hold.ProductId == productId
                && hold.ExpiresAtUtc > nowUtc
                && hold.StartDateUtc < endUtc
                && hold.EndDateUtc > startUtc)
            .SumAsync(hold => (int?)hold.Quantity, ct) ?? 0;

        var availableQuantity = Math.Max(0, product.AvailableQuantity - reservedQuantity - activeHoldQuantity);
        if (requestedQuantity <= availableQuantity)
            return null;

        return $"Brak wystarczającej liczby sztuk produktu „{product.Name}”. " +
               $"Dostępne: {availableQuantity}, wybrano: {requestedQuantity}.";
    }
}
