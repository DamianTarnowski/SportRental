using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Rentals;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Formatting;

namespace SportRental.Admin.Services.Guards;

/// Centralne reguły biznesowe pilnujące spójności wydań, płatności i dostępności sprzętu.
/// Używane zarówno przed zapisem wynajmu (conflict guard), w KPI finansowych, jak i przed wydaniem.
public static class RentalGuards
{
    /// Zwraca powód blokady wydania lub null gdy można wydać sprzęt.
    public static string? GetIssueBlockReason(Rental rental)
    {
        if (rental.PendingRefund is not null)
            return RentalRefunds.InProgress;
        if (!IsRentalPaid(rental))
            return (HasAnyPayment(rental) ? "Pozostało do zapłaty " : "Brak płatności za wynajem: ") + GetOutstandingAmount(rental).Pln() + "." +
                (IsDepositCollected(rental) ? $" Kaucja {rental.DepositAmount.Pln()} jest wpłacona." : string.Empty);
        if (string.IsNullOrEmpty(rental.ContractUrl))
            return "Brak wygenerowanej umowy — wygeneruj umowę przed wydaniem.";
        if (rental.Status == RentalStatus.Cancelled)
            return "Wynajem jest anulowany.";
        if (rental.Status == RentalStatus.Completed || rental.IssuedAtUtc.HasValue)
            return "Wynajem był już wydany.";
        return null;
    }

    public static bool CanIssue(Rental rental) => GetIssueBlockReason(rental) is null;

    /// <summary>Kwota do przyjęcia przy odbiorze. Zero, gdy rezerwacji nie da się teraz opłacić przy ladzie.</summary>
    public static decimal DueAtPickup(Rental rental) =>
        rental.PendingRefund is null && IsOpenBooking(rental) && !IsRentalPaid(rental) ? GetOutstandingAmount(rental) : 0m;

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

    public static decimal GetOutstandingAmount(Rental rental) => RentalCredit.Outstanding(rental);

    public static decimal GetPaidAmount(Rental rental) => RentalCredit.Credited(rental);

    public static bool IsDepositCollected(Rental rental) =>
        rental.DepositAmount > 0m &&
        !rental.ReturnDepositRefund.HasValue &&
        !string.Equals(rental.PaymentStatus?.Trim(), "DepositRefunded", StringComparison.OrdinalIgnoreCase) &&
        (rental.DepositPaidAtUtc.HasValue ||
         string.Equals(rental.PaymentStatus?.Trim(), "DepositPaid", StringComparison.OrdinalIgnoreCase));

    internal static string? CancellationBlock(
        Rental rental, decimal voucherRedeemed, bool byStaff, DateTime nowUtc)
    {
        if (rental.PendingRefund is { } pending)
        {
            if (pending.Key != RentalRefunds.CancellationKey(rental.Id))
                return RentalRefunds.InProgress;
            nowUtc = pending.StartedAtUtc;
        }
        if (!byStaff && (rental.Status is not (RentalStatus.Pending or RentalStatus.Confirmed) ||
            rental.StartDateUtc <= nowUtc || rental.IssuedAtUtc.HasValue || rental.ReturnedAtUtc.HasValue))
            return "Wypożyczenia nie można już anulować online.";
        if (rental.Status == RentalStatus.Completed || rental.ReturnedAtUtc.HasValue)
            return "Zakończonego wypożyczenia nie można anulować.";
        if (GetPaidAmount(rental) > Math.Max(0m, voucherRedeemed))
            return PaidCancellation(byStaff);
        if (IsDepositCollected(rental) && string.IsNullOrWhiteSpace(rental.PaymentIntentId))
            return byStaff
                ? "Depozyt przyjęto poza płatnością online. Oddaj go klientowi i zapisz zwrot na stronie „Płatności”, a potem anuluj rezerwację."
                : "Wpłaconego wynajmu nie można anulować automatycznie. Skontaktuj się z wypożyczalnią w sprawie zwrotu.";
        return null;
    }

    internal static string PaidCancellation(bool byStaff) => byStaff
        ? "Ten wynajem jest opłacony. Zwróć wpłatę na stronie „Płatności”, a potem anuluj rezerwację."
        : "Opłaconego wynajmu nie można anulować automatycznie. Skontaktuj się z wypożyczalnią w sprawie rozliczenia.";

    internal const string AlreadyIssued = "Sprzęt jest już wydany. Przyjmij zwrot, zamiast anulować rezerwację.";

    /// <summary>Rezerwacji z pieniędzmi klienta nie wolno usunąć, bo zniknąłby ślad, że trzeba je oddać.</summary>
    public static bool HoldsDeposit(Rental rental) => IsOpenBooking(rental) && IsDepositCollected(rental);

    /// <summary>Rezerwację można odwołać, dopóki sprzęt nie wyszedł z wypożyczalni.</summary>
    public static bool IsOpenBooking(Rental rental) =>
        rental is { Status: RentalStatus.Draft or RentalStatus.Pending or RentalStatus.Confirmed, IssuedAtUtc: null, ReturnedAtUtc: null };

    /// <summary>
    /// Wylicza kwotę faktycznie pobraną w zadanym oknie UTC [fromUtc, toUtc), rozbijając zaliczkę
    /// (<paramref name="depositPaidAtUtc"/>) od dopłaty końcowej (<paramref name="paidAtUtc"/>)
    /// z wykluczeniem anulowanych/szkicowych rezerwacji oraz nadpłat powyżej TotalAmount.
    /// Wspólne źródło prawdy dla Dashboardu i widoku /admin/payments.
    /// </summary>
    public static decimal GetCollectedInUtcWindow(Rental rental, DateTime fromUtc, DateTime toUtc) =>
        RentalReceipts.InWindow(rental, fromUtc, toUtc).Amount;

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

        var inventory = await InventoryAvailability.ForTenantAsync(
            db, tenantId, [productId], startUtc, endUtc, DateTime.UtcNow, ct, excludeRentalId);
        var availableQuantity = inventory.Free(productId, product.AvailableQuantity);
        if (requestedQuantity <= availableQuantity)
            return null;

        return $"Brak wystarczającej liczby sztuk produktu „{product.Name}”. " +
               $"Dostępne: {availableQuantity}, wybrano: {requestedQuantity}.";
    }
}
