using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Sales;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Ai;

/// <summary>Osoba, w której imieniu działa asystent.</summary>
public sealed record AiActor(Guid? UserId, string? Name)
{
    public static AiActor From(ClaimsPrincipal? user) => new(
        Guid.TryParse(user?.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var id) ? id : null,
        user?.FindFirst(ClaimTypes.Name)?.Value ?? user?.FindFirst(ClaimTypes.Email)?.Value);
}

public sealed record AiUndone(string Summary);
public sealed record AiUndoRefused(string Message);
public union AiUndoResult(AiUndone, AiUndoRefused);

/// <summary>Historia zmian asystenta i ich cofanie. Cofa całość albo nic, a nowszej ręcznej zmiany nie nadpisuje.</summary>
public sealed class AiChanges(IDbContextFactory<ApplicationDbContext> factory, IAuditLogger audit)
{
    /// <summary>Wpis trzyma poprzednią treść notatek o kliencie, dlatego nie leży w bazie bez końca.</summary>
    internal static readonly TimeSpan Kept = TimeSpan.FromDays(30);

    /// <summary>Dopisuje zmianę do kontekstu, który ją zapisuje, więc jedno nie powstanie bez drugiego.</summary>
    internal static AiChange Add(ApplicationDbContext db, Guid tenantId, AiActor actor, string summary, IEnumerable<AiChangeStep> steps)
    {
        var change = new AiChange
        {
            Id = Guid.NewGuid(), TenantId = tenantId, AtUtc = DateTime.UtcNow, ActorUserId = actor.UserId, ActorName = SaleOrders.Clean(actor.Name, 256),
            Summary = SaleOrders.Clean(summary, 500) ?? "Zmiana asystenta", Steps = [.. steps]
        };
        db.AiChanges.Add(change);
        return change;
    }

    public async Task<IReadOnlyList<AiChange>> ReadRecentAsync(Guid tenantId, int count, CancellationToken ct = default)
    {
        await using var db = await factory.CreateTenantDbContextAsync(tenantId, ct);
        return await db.AiChanges.AsNoTracking().OrderByDescending(c => c.AtUtc).ThenBy(c => c.Id).Take(count).ToListAsync(ct);
    }

    public async Task<AiUndoResult> UndoAsync(Guid tenantId, Guid changeId, AiActor actor, CancellationToken ct = default)
    {
        var result = await PostgresSerializationRetry.ExecuteConditionalAsync<AiUndoResult>(factory, async (db, postgres, token) =>
        {
            var change = await db.AiChanges.SingleOrDefaultAsync(c => c.Id == changeId && c.TenantId == tenantId, token);
            if (change is null)
                return (new AiUndoRefused("Tej zmiany nie ma już w historii."), false);
            if (change.UndoneAtUtc is not null)
                return (new AiUndoRefused("Ta zmiana jest już cofnięta."), false);

            var now = DateTime.UtcNow;
            var goods = await SaleOrders.LockStockAsync(db, postgres, tenantId,
                [.. change.Steps.OfType<GoodsStep>().Select(s => s.ProductId).Distinct()], token);
            foreach (var step in change.Steps)
            {
                var problem = step switch
                {
                    CustomerNotesStep notes => await RevertNotesAsync(db, notes, token),
                    GearTextStep text => await RevertGearTextAsync(db, text, now, token),
                    GoodsStep product => RevertGoods(goods.GetValueOrDefault(product.ProductId), product, now),
                    _ => "Tej zmiany nie da się cofnąć."
                };
                if (problem is not null)
                    return (new AiUndoRefused(problem), false);
            }

            change.UndoneAtUtc = now;
            await db.SaveChangesAsync(token);
            return (new AiUndone(change.Summary), true);
        }, tenantId, cancellationToken: ct);

        if (result is AiUndone undone)
            await audit.LogTenantActionAsync(tenantId, "AiWrite.Undo", nameof(AiChange), changeId, $"Cofnięto zmianę asystenta: {undone.Summary}",
                actor.UserId, actor.Name, cancellationToken: ct);
        return result;
    }

    private static async Task<string?> RevertNotesAsync(ApplicationDbContext db, CustomerNotesStep step, CancellationToken ct)
    {
        var customer = await db.Customers.SingleOrDefaultAsync(c => c.Id == step.CustomerId, ct);
        if (customer is null)
            return "Tego klienta nie ma już w bazie.";
        if (customer.Notes != step.After)
            return $"Notatka klienta {customer.FullName} zmieniła się później. Popraw ją ręcznie.";
        customer.Notes = step.Before;
        return null;
    }

    private static async Task<string?> RevertGearTextAsync(ApplicationDbContext db, GearTextStep step, DateTime now, CancellationToken ct)
    {
        var product = await db.Products.SingleOrDefaultAsync(p => p.Id == step.ProductId && !p.IsDeleted, ct);
        // Usunięty sprzęt nie ma już opisu do cofnięcia, więc nie blokuje pozostałych.
        if (product is null)
            return null;
        if (product.Description != step.After)
            return $"Opis sprzętu „{product.Name}” zmienił się później. Popraw go ręcznie.";
        (product.Description, product.UpdatedAtUtc) = (step.Before, now);
        return null;
    }

    private static string? RevertGoods(SaleProduct? product, GoodsStep step, DateTime now)
    {
        if (product is null or { IsDeleted: true })
            return step.Created ? null : "Ten towar został w międzyczasie usunięty.";
        if (step.Created)
        {
            if ((product.StockQuantity, product.Price, product.IsActive) != (step.StockDelta, step.PriceAfter, step.ActiveAfter))
                return $"Towar „{product.Name}” zmienił się później. Jeśli chcesz, usuń go ręcznie.";
            (product.IsDeleted, product.IsActive, product.UpdatedAtUtc) = (true, false, now);
            return null;
        }

        if (product.StockQuantity - step.StockDelta < 0)
            return $"Część sztuk towaru „{product.Name}” jest już sprzedana. Popraw stan ręcznie.";
        if (step.PriceBefore != step.PriceAfter && product.Price != step.PriceAfter)
            return $"Cena towaru „{product.Name}” zmieniła się później. Popraw ją ręcznie.";
        if (step.ActiveBefore != step.ActiveAfter && product.IsActive != step.ActiveAfter)
            return $"Widoczność towaru „{product.Name}” zmieniła się później. Popraw ją ręcznie.";
        product.UpdatedAtUtc = now;
        product.StockQuantity -= step.StockDelta;
        if (step.PriceBefore != step.PriceAfter)
            product.Price = step.PriceBefore;
        if (step.ActiveBefore != step.ActiveAfter)
            product.IsActive = step.ActiveBefore;
        return null;
    }
}
