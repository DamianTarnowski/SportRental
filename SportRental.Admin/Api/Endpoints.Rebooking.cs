using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Auth;
using SportRental.Admin.Services.Guards;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Admin.Api;

public static partial class Endpoints
{
    // Replace a shop's holds as a single transaction. A refused increase or
    // unavailable date must never cost the customer their previous booking.
    private static Task<IResult> RebookHoldsAsync(
        RebookHoldsRequest request, IDbContextFactory<ApplicationDbContext> factory,
        ClaimsPrincipal user, Kombajn.AspNetCore.KombajnErrorReporter errorReporter, CancellationToken ct)
    {
        if (request.Items is not { Length: > 0 } ||
            request.Items.Any(i => i is null || i.ProductId == Guid.Empty || i.Quantity <= 0) ||
            request.RentalType is not (RentalTypeDto.Daily or RentalTypeDto.Hourly) ||
            request.StartDateUtc.Kind != DateTimeKind.Utc || request.EndDateUtc.Kind != DateTimeKind.Utc ||
            request.StartDateUtc >= request.EndDateUtc ||
            request.EndDateUtc - request.StartDateUtc > TimeSpan.FromDays(365) ||
            (request.RentalType == RentalTypeDto.Hourly && request.EndDateUtc - request.StartDateUtc > TimeSpan.FromHours(24)))
            return Task.FromResult(Results.BadRequest(new { error = "Sprawdź pozycje i termin rezerwacji." }));

        var productIds = request.Items.Select(line => line.ProductId).Distinct().ToArray();
        var previousIds = request.Items.Where(line => line.PreviousHoldId.HasValue)
            .Select(line => line.PreviousHoldId!.Value).ToArray();
        if (productIds.Length != request.Items.Length || previousIds.Length == 0 ||
            previousIds.Distinct().Count() != previousIds.Length)
            return Task.FromResult(Results.BadRequest(new { error = "Wybierz każdą pozycję rezerwacji tylko raz." }));

        var customer = user.GetCustomerId();
        if (customer is null && request.SessionId is not { Length: >= 24 })
            return Task.FromResult(Results.NotFound());

        return PostgresSerializationRetry.ExecuteConditionalAsync<IResult>(
            factory,
            async (db, _, token) =>
            {
                var now = DateTime.UtcNow;
                if (!PolishRentalTime.IsStartSafelyInFuture(request.StartDateUtc, now))
                    return (Results.BadRequest(new { error = "Zaplanuj odbiór co najmniej 2 minuty od teraz." }), false);

                var previous = await db.ReservationHolds.IgnoreQueryFilters()
                    .Where(h => previousIds.Contains(h.Id) && h.ExpiresAtUtc > now)
                    .ToDictionaryAsync(h => h.Id, token);
                if (previous.Count != previousIds.Length)
                    return (Results.Conflict(new { error = "Rezerwacja zmieniła się lub wygasła. Odśwież koszyk." }), false);

                var tenantId = previous.Values.First().TenantId;
                foreach (var line in request.Items)
                {
                    if (line.PreviousHoldId is not Guid oldId)
                        continue;
                    var hold = previous[oldId];
                    if (hold.TenantId != tenantId || hold.ProductId != line.ProductId ||
                        (!(customer.HasValue && hold.CustomerId == customer) && !SessionIdEquals(hold.SessionId, request.SessionId)))
                        return (Results.NotFound(), false);
                }

                db.RequireTenant(tenantId);
                var products = await db.Products.AsNoTracking()
                    .Where(p => p.TenantId == tenantId && productIds.Contains(p.Id) && p.IsActive &&
                                p.Available && !p.Disabled && !p.IsDeleted &&
                                db.Tenants.Any(t => t.Id == p.TenantId && !t.IsDemo))
                    .Select(p => new { p.Id, p.Name, p.AvailableQuantity, p.HourlyPrice })
                    .ToDictionaryAsync(p => p.Id, token);
                if (products.Count != productIds.Length)
                    return (Results.NotFound(), false);
                if (request.RentalType == RentalTypeDto.Hourly && products.Values.Any(p => p.HourlyPrice is not > 0m))
                    return (Results.BadRequest(new { error = "Nie wszystkie produkty można wynająć godzinowo." }), false);

                var calendar = await ShopCalendar.LoadAsync(db, [tenantId], request.StartDateUtc, request.EndDateUtc, token);
                if (calendar.ClosedReason(tenantId, request.StartDateUtc, request.EndDateUtc) is { } reason)
                    return (Results.BadRequest(new { error = reason }), false);

                // A checkout already sent to the payment provider owns the original
                // hold set until settlement or expiry. Do not edit that set in place.
                if (await db.CheckoutSessions.Where(s => !s.IsProcessed && s.ExpiresAtUtc > now)
                        .AnyAsync(ReferencesAnyHold(previousIds), token))
                    return (Results.Conflict(new { error = "Trwa płatność za tę rezerwację. Sprawdź jej status przed zmianą." }), false);

                var inventory = await InventoryAvailability.ForTenantAsync(db, tenantId, productIds,
                    request.StartDateUtc, request.EndDateUtc, now, token, excludeHoldIds: previousIds);
                foreach (var line in request.Items)
                {
                    var product = products[line.ProductId];
                    var free = inventory.Free(product.Id, product.AvailableQuantity);
                    if (line.Quantity > free)
                    {
                        var message = $"Brakuje sztuk produktu „{product.Name}”. Dostępne: {free}. Poprzednia rezerwacja pozostaje bez zmian.";
                        errorReporter.ReportRefusal("hold.rebook.insufficient_stock", message);
                        return (Results.Conflict(new { error = message }), false);
                    }
                }

                var expiry = now.AddMinutes(10);
                var replacements = request.Items.Select(line => new ReservationHold
                {
                    Id = Guid.NewGuid(), ProductId = line.ProductId, Quantity = line.Quantity, TenantId = tenantId,
                    StartDateUtc = request.StartDateUtc, EndDateUtc = request.EndDateUtc,
                    CustomerId = customer, SessionId = customer.HasValue ? null : request.SessionId,
                    CreatedAtUtc = now, ExpiresAtUtc = expiry
                }).ToList();
                db.ReservationHolds.RemoveRange(previous.Values);
                db.ReservationHolds.AddRange(replacements);
                await db.SaveChangesAsync(token);
                return (Results.Ok(new RebookedHolds(expiry,
                    [.. replacements.Select(h => new RebookedLine(h.ProductId, h.Id))])), true);
            },
            cancellationToken: ct);
    }

    // PayloadJson is a text column. Translate the OR to SQL with a captured
    // parameter per hold. This avoids loading any customer payload into memory.
    private static Expression<Func<CheckoutSession, bool>> ReferencesAnyHold(Guid[] holdIds)
    {
        var session = Expression.Parameter(typeof(CheckoutSession), "session");
        var json = Expression.Property(session, nameof(CheckoutSession.PayloadJson));
        Expression match = Expression.Constant(false);
        foreach (var id in holdIds)
        {
            var quotedId = $"\"{id:D}\"";
            Expression<Func<string>> parameter = () => quotedId;
            match = Expression.OrElse(match,
                Expression.Call(json, nameof(string.Contains), null, parameter.Body));
        }
        return Expression.Lambda<Func<CheckoutSession, bool>>(match, session);
    }
}
