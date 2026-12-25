using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Guards;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Rentals;

internal sealed record CounterRentalSaved(Guid Id, bool Changed);
internal sealed record CounterRentalRefused(string Message);
internal sealed record CounterStockConflict(string Message);
internal union CounterRentalResult(CounterRentalSaved, CounterRentalRefused, CounterStockConflict);

/// <summary>Only value types and immutable strings cross the asynchronous save boundary.</summary>
internal sealed record CounterRentalHeader(
    Guid Id, Guid TenantId, Guid CustomerId, DateTime StartDateUtc, DateTime EndDateUtc,
    RentalType RentalType, int? HoursRented, decimal TotalAmount, RentalStatus Status,
    decimal PaidAmount, string PaymentStatus, DateTime? PaidAtUtc, DateTime? IssuedAtUtc, DateTime? ReturnedAtUtc);

internal sealed record CounterRentalLine(
    Guid Id, Guid ProductId, int Quantity, decimal PricePerDay, decimal? PricePerHour, decimal Subtotal);

internal sealed record CounterRentalSnapshot(CounterRentalHeader Header, ImmutableArray<CounterRentalLine> Lines)
{
    internal static CounterRentalSnapshot Capture(Rental rental, IEnumerable<RentalItem> items) => new(
        new(rental.Id, rental.TenantId, rental.CustomerId, rental.StartDateUtc, rental.EndDateUtc,
            rental.RentalType, rental.HoursRented, rental.TotalAmount, rental.Status,
            rental.PaidAmount, rental.PaymentStatus, rental.PaidAtUtc, rental.IssuedAtUtc, rental.ReturnedAtUtc),
        [.. items.OrderBy(i => i.Id).Select(i =>
            new CounterRentalLine(i.Id, i.ProductId, i.Quantity, i.PricePerDay, i.PricePerHour, i.Subtotal))]);

    internal bool Matches(CounterRentalSnapshot other) =>
        Header == other.Header && Lines.SequenceEqual(other.Lines);

    internal bool SameEquipment(CounterRentalSnapshot other) =>
        Quantities().SequenceEqual(other.Quantities());

    private IEnumerable<(Guid ProductId, long Units)> Quantities() =>
        Lines.GroupBy(i => i.ProductId).OrderBy(g => g.Key)
            .Select(g => (g.Key, g.Sum(i => (long)i.Quantity)));
}

internal static class CounterRentalWriter
{
    internal static Task<CounterRentalResult> SaveAsync(
        IDbContextFactory<ApplicationDbContext> factory,
        Guid tenantId,
        CounterRentalSnapshot draft,
        CounterRentalSnapshot? original,
        CancellationToken ct = default)
    {
        var header = draft.Header;
        var create = header.Id == Guid.Empty;
        if (tenantId == Guid.Empty || header.TenantId != tenantId || create != (original is null)
            || header.CustomerId == Guid.Empty || header.EndDateUtc <= header.StartDateUtc
            || draft.Lines.IsDefaultOrEmpty || draft.Lines.Any(i => i.Quantity <= 0))
            return Refuse("Uzupełnij klienta, termin oraz pozycje wynajmu.");

        if (header.RentalType == RentalType.Hourly &&
            (!RentalPeriod.MatchesHourlyCharge(header.StartDateUtc, header.EndDateUtc, header.HoursRented)
              || draft.Lines.Any(i => i.PricePerHour is null or <= 0m)))
            return Refuse("Sprawdź liczbę godzin i ceny godzinowe sprzętu.");

        if (header.RentalType == RentalType.Daily && header.HoursRented is not null)
            return Refuse("Wynajem dzienny nie może zawierać liczby godzin.");

        const decimal maxAmount = 9999999999999999.99m;
        if (header.TotalAmount is < 0 or > maxAmount
            || draft.Lines.Any(i => i.Subtotal is < 0 or > maxAmount || i.PricePerDay is < 0 or > maxAmount
                || i.PricePerHour is < 0 or > maxAmount))
            return Refuse("Sprawdź kwoty w koszyku. Cena jest poza dopuszczalnym zakresem.");

        var requested = draft.Lines.GroupBy(item => item.ProductId)
            .Select(group => new
            {
                ProductId = group.Key,
                Quantity = group.Sum(item => (long)item.Quantity)
            }).ToArray();
        var ids = requested.Select(i => i.ProductId).ToArray();
        var target = create ? Guid.NewGuid() : header.Id;

        return PostgresSerializationRetry.ExecuteConditionalAsync<CounterRentalResult>(
            factory, async (db, postgres, token) =>
            {
                Rental rental;
                if (create)
                {
                    rental = new Rental
                    {
                        Id = target,
                        TenantId = tenantId,
                        CreatedAtUtc = DateTime.UtcNow,
                        Source = RentalSource.InStore,
                        Status = header.TotalAmount == 0m ? RentalStatus.Confirmed : RentalStatus.Pending
                    };
                }
                else
                {
                    var existing = await db.Rentals.Include(r => r.Items)
                        .SingleOrDefaultAsync(r => r.Id == target, token);
                    if (existing is null || existing.MarketplaceOrderId.HasValue
                        || !RentalInventoryAvailability.BlocksInventory(existing))
                        return (new CounterRentalRefused("Nie można edytować tego wynajmu."), false);
                    if (existing.PendingRefund is not null)
                        return (new CounterRentalRefused(RentalRefunds.InProgress), false);

                    // A retry starts with a fresh context. Check the original version on every attempt.
                    if (!original!.Matches(CounterRentalSnapshot.Capture(existing, existing.Items)))
                        return (new CounterRentalRefused(
                            "Ktoś zmienił ten wynajem. Zamknij formularz i otwórz go ponownie. Twoje zmiany nie zostały zapisane."), false);
                    if (original.Matches(draft))
                        return (new CounterRentalSaved(target, Changed: false), false);

                    if ((existing.IssuedAtUtc.HasValue || existing.Status == RentalStatus.Active)
                        && (existing.CustomerId != header.CustomerId || existing.StartDateUtc != header.StartDateUtc
                            || !original.SameEquipment(draft)))
                        return (new CounterRentalRefused(
                            "Sprzęt został wydany. Przed zmianą klienta, początku lub wyposażenia zarejestruj zwrot."), false);

                    if (existing.TotalAmount != header.TotalAmount)
                    {
                        var collected = RentalGuards.GetPaidAmount(existing);
                        if (header.TotalAmount < collected)
                            return (new CounterRentalRefused(
                                "Nowa cena jest niższa od pobranej kwoty. Najpierw rozlicz zwrot płatności."), false);

                        // Old paid rows may carry only a status. Materialize the old
                        // amount before a price increase, otherwise it appears paid too.
                        if (collected > existing.PaidAmount)
                            existing.PaidAmount = collected;
                        if (header.TotalAmount > collected &&
                            existing.PaymentStatus?.Trim() is "Paid" or "paid" or "succeeded" or "Succeeded")
                            existing.PaymentStatus = collected > 0m ? "PartiallyPaid" : "";
                        if (existing.Status is RentalStatus.Pending or RentalStatus.Confirmed)
                            existing.Status = collected >= header.TotalAmount ? RentalStatus.Confirmed : RentalStatus.Pending;
                    }

                    rental = existing;
                }

                if (!await db.Customers.AsNoTracking().AnyAsync(c => c.Id == header.CustomerId, token))
                    return (new CounterRentalRefused("Klient jest niedostępny. Wybierz klienta ponownie."), false);

                // Lock in a consistent order, then check peak demand once for the whole basket.
                var stock = (await StockCustody.LockAsync(db, postgres, tenantId, ids, token))
                    .ToDictionary(p => p.Id);
                var now = DateTime.UtcNow;
                var immediate = header.StartDateUtc <= now && now < header.EndDateUtc && rental.IssuedAtUtc is null
                    ? await CurrentInventory.Query(db, tenantId, now, excludeRentalId: create ? null : target)
                        .Where(s => ids.Contains(s.Product.Id))
                        .Select(s => new { s.Product.Id, s.Free })
                        .ToDictionaryAsync(s => s.Id, s => s.Free, token)
                    : null;

                var availability = await InventoryAvailability.ForTenantAsync(db, tenantId, ids,
                    header.StartDateUtc, header.EndDateUtc, now, token,
                    excludeRentalId: create ? null : target);

                foreach (var item in requested)
                {
                    if (!stock.TryGetValue(item.ProductId, out var product))
                        return (new CounterRentalRefused("Nie znaleziono sprzętu w tej wypożyczalni."), false);
                    if (!StockCustody.CanRent(product))
                        return (new CounterRentalRefused($"„{product.Name}” nie jest już dostępny w ofercie."), false);
                    var free = availability.Free(item.ProductId, product.AvailableQuantity);
                    if (immediate is not null)
                        free = Math.Min(free, immediate.GetValueOrDefault(item.ProductId));
                    if (item.Quantity > free)
                        return (new CounterStockConflict(
                            $"„{product.Name}” — dostępnych jest {free} szt., wybrano {item.Quantity} szt."), false);
                }

                rental.CustomerId = header.CustomerId;
                rental.StartDateUtc = header.StartDateUtc;
                rental.EndDateUtc = header.EndDateUtc;
                rental.TotalAmount = header.TotalAmount;
                rental.RentalType = header.RentalType;
                rental.HoursRented = header.HoursRented;
                if (create)
                    db.Rentals.Add(rental);
                else
                    db.RentalItems.RemoveRange(rental.Items);

                foreach (var item in draft.Lines)
                {
                    db.RentalItems.Add(new RentalItem
                    {
                        Id = Guid.NewGuid(), RentalId = target, ProductId = item.ProductId,
                        Quantity = item.Quantity, PricePerDay = item.PricePerDay,
                        PricePerHour = item.PricePerHour, Subtotal = item.Subtotal
                    });
                }

                await db.SaveChangesAsync(token);
                return (new CounterRentalSaved(target, Changed: true), true);
            }, tenantId: tenantId, cancellationToken: ct);
    }

    private static Task<CounterRentalResult> Refuse(string message) =>
        Task.FromResult<CounterRentalResult>(new CounterRentalRefused(message));
}
