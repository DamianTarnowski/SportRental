using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Payments;
using SportRental.Admin.Services.Logging;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Formatting;

namespace SportRental.Admin.Services.Sales;

/// <summary>Udana zmiana zamówienia. Uwaga mówi, co obsługa musi jeszcze zrobić.</summary>
public sealed record SaleDone(SaleOrder Order, string? Warning = null);
public sealed record SaleRefused(string Message);
public union SaleResult(SaleDone, SaleRefused);

/// <summary>Następny krok w realizacji zamówienia.</summary>
public closed record class SaleStep
{
    public sealed record Ready : SaleStep;
    public sealed record Ship(string? Carrier, string? TrackingNumber) : SaleStep;
    public sealed record Complete : SaleStep;
}

public sealed record CounterSaleLine(Guid ProductId, int Quantity);

/// <summary>Sprzedaż przy ladzie: zapłacona i wydana od razu.</summary>
public sealed record CounterSale(Guid TenantId, IReadOnlyList<CounterSaleLine> Lines, string PaymentMethod, Guid? RentalId = null, string? Notes = null);

/// <summary>
/// Zamówienia towarów po zapłacie. Stan magazynu zmienia się tylko tutaj i w <see cref="SaleCheckout"/>,
/// zawsze pod blokadą wiersza towaru, żeby dwie sprzedaże nie wydały tej samej sztuki.
/// </summary>
public sealed class SaleOrders(
    IDbContextFactory<ApplicationDbContext> factory, IPaymentGateway gateway, SaleMail mail, IAuditLogger audit, ILogger<SaleOrders> logger)
{
    public static readonly string[] CounterMethods = ["Cash", "Card", "Transfer"];

    public async Task<SaleResult> AdvanceAsync(Guid tenantId, Guid orderId, SaleStep step, CancellationToken ct = default)
    {
        var result = await PostgresSerializationRetry.ExecuteConditionalAsync<SaleResult>(
            factory, async (db, postgres, token) =>
            {
                if (await LockAsync(db, postgres, tenantId, orderId, token) is not { } order)
                    return (new SaleRefused("Nie znaleziono zamówienia. Odśwież listę."), false);

                var now = DateTime.UtcNow;
                switch (step)
                {
                    case SaleStep.Ready:
                        if (order is not { Delivery: SaleDelivery.Pickup, Status: SaleOrderStatus.Paid })
                            return (Moved(order), false);
                        (order.Status, order.ReadyAtUtc) = (SaleOrderStatus.Ready, now);
                        break;
                    case SaleStep.Ship ship:
                        // Numer paczki można poprawić także po nadaniu.
                        if (order is not { Delivery: SaleDelivery.Shipping, Status: SaleOrderStatus.Paid or SaleOrderStatus.Shipped })
                            return (Moved(order), false);
                        order.Carrier = Clean(ship.Carrier, 60);
                        order.TrackingNumber = Clean(ship.TrackingNumber, 80);
                        order.Status = SaleOrderStatus.Shipped;
                        order.ShippedAtUtc ??= now;
                        break;
                    case SaleStep.Complete:
                        var expected = order.Delivery == SaleDelivery.Pickup
                            ? order.Status is SaleOrderStatus.Paid or SaleOrderStatus.Ready
                            : order.Status is SaleOrderStatus.Shipped;
                        if (!expected)
                            return (Moved(order), false);
                        (order.Status, order.CompletedAtUtc) = (SaleOrderStatus.Completed, now);
                        break;
                }

                order.UpdatedAtUtc = now;
                await db.SaveChangesAsync(token);
                return (new SaleDone(order), true);
            }, tenantId, cancellationToken: ct);

        if (result is not SaleDone done)
            return result;
        await audit.LogTenantActionAsync(tenantId, "SaleOrderStatus", nameof(SaleOrder), orderId,
            $"Zamówienie {done.Order.Number}: {SaleText.Status(done.Order)}", cancellationToken: ct);
        if (step is SaleStep.Complete)
            return result;
        var sent = await mail.StatusAsync(done.Order, ct);
        return sent ? result : done with { Warning = "Zapisano, ale mail do klienta nie wyszedł. Zadzwoń albo napisz do klienta." };
    }

    public async Task<SaleResult> SellAsync(CounterSale sale, CancellationToken ct = default)
    {
        if (sale.Lines.Count is 0 or > SaleCatalog.MaxLines || sale.Lines.Any(l => l.Quantity is < 1 or > SaleCatalog.MaxQuantity) ||
            sale.Lines.Select(l => l.ProductId).Distinct().Count() != sale.Lines.Count)
            return new SaleRefused("Wybierz towar i liczbę sztuk od 1 do 99.");
        if (!CounterMethods.Contains(sale.PaymentMethod))
            return new SaleRefused("Wybierz sposób zapłaty.");

        var result = await PostgresSerializationRetry.ExecuteConditionalAsync<SaleResult>(
            factory, async (db, postgres, token) =>
            {
                var now = DateTime.UtcNow;
                Customer? buyer = null;
                if (sale.RentalId is { } rentalId)
                {
                    var rental = await db.Rentals.AsNoTracking().Where(r => r.Id == rentalId)
                        .Select(r => new { r.CustomerId, r.Status }).SingleOrDefaultAsync(token);
                    if (rental is null || rental.Status == RentalStatus.Cancelled)
                        return (new SaleRefused("Do anulowanego wynajmu nie można dopisać towaru."), false);
                    // Klient z marketplace nie należy do wypożyczalni, dlatego odczyt po samym identyfikatorze z jej wynajmu.
                    buyer = await db.Customers.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(c => c.Id == rental.CustomerId, token);
                }

                var ids = sale.Lines.Select(l => l.ProductId).ToList();
                var stock = await LockStockAsync(db, postgres, sale.TenantId, ids, token);
                var order = new SaleOrder
                {
                    Id = Guid.NewGuid(),
                    TenantId = sale.TenantId,
                    Source = SaleOrderSource.Counter,
                    Status = SaleOrderStatus.Completed,
                    Delivery = SaleDelivery.Pickup,
                    CustomerId = buyer?.Id,
                    RentalId = sale.RentalId,
                    PaymentMethod = sale.PaymentMethod,
                    PaidAtUtc = now,
                    CompletedAtUtc = now,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    Notes = Clean(sale.Notes, 1000)
                };
                order.Number = NumberFor(order.Id, now);
                if (buyer is not null)
                    SetBuyer(order, buyer.FullName, buyer.Email, buyer.PhoneNumber, buyer.CompanyName, buyer.Nip, buyer.Address);
                foreach (var line in sale.Lines)
                {
                    if (!stock.TryGetValue(line.ProductId, out var product) || product.IsDeleted)
                        return (new SaleRefused("Jeden z towarów został usunięty. Odśwież listę."), false);
                    if (product.StockQuantity < line.Quantity)
                        return (new SaleRefused($"Na stanie jest {product.StockQuantity} szt. towaru „{product.Name}”."), false);
                    order.Lines.Add(Take(product, line.Quantity, product.Price, now));
                }

                order.ItemsAmount = order.TotalAmount = order.Lines.Sum(l => l.Subtotal);
                db.SaleOrders.Add(order);
                await db.SaveChangesAsync(token);
                return (new SaleDone(order), true);
            }, sale.TenantId, cancellationToken: ct);

        if (result is SaleDone done)
            await audit.LogTenantActionAsync(sale.TenantId, "SaleCounter", nameof(SaleOrder), done.Order.Id,
                $"Sprzedaż {done.Order.Number}: {done.Order.TotalAmount.Pln()}", cancellationToken: ct);
        return result;
    }

    /// <summary>
    /// Anuluje zamówienie i oddaje pieniądze. Anulowanie jest zapisane przed zleceniem przelewu, dlatego po awarii
    /// zostaje widoczne jako „anulowane, czeka na zwrot” i można je dokończyć <see cref="ResumeRefundAsync"/>.
    /// </summary>
    public async Task<SaleResult> CancelAsync(Guid tenantId, Guid orderId, string? reason, bool restock, CancellationToken ct = default)
    {
        string? warning = null;
        var result = await PostgresSerializationRetry.ExecuteConditionalAsync<SaleResult>(
            factory, async (db, postgres, token) =>
            {
                warning = null;
                if (await LockAsync(db, postgres, tenantId, orderId, token) is not { } order)
                    return (new SaleRefused("Nie znaleziono zamówienia. Odśwież listę."), false);
                if (!order.Counts)
                    return (Moved(order), false);

                var now = DateTime.UtcNow;
                await db.Entry(order).Collection(o => o.Lines).LoadAsync(token);
                if (restock)
                {
                    var stock = await LockStockAsync(db, postgres, tenantId, [.. order.Lines.Select(l => l.SaleProductId)], token);
                    foreach (var line in order.Lines.Where(l => l.StockTaken))
                    {
                        if (stock.TryGetValue(line.SaleProductId, out var product))
                        {
                            product.StockQuantity += line.Quantity;
                            product.UpdatedAtUtc = now;
                        }
                        line.StockTaken = false;
                    }
                }

                var invoice = await db.Invoices.SingleOrDefaultAsync(i => i.SaleOrderId == orderId, token);
                if (invoice is { Status: not InvoiceStatus.Cancelled })
                {
                    // Faktura widoczna w KSeF istnieje w obrocie. Program nie wystawia korekt, więc nie udaje, że ją cofnął.
                    if (invoice.KsefStatus is KsefSubmissionStatus.NotSent or KsefSubmissionStatus.Rejected)
                    {
                        invoice.Status = InvoiceStatus.Cancelled;
                        warning = $"Faktura {invoice.Number} jest anulowana w programie. Jeśli klient już ją dostał, wystaw korektę.";
                    }
                    else
                    {
                        warning = $"Faktura {invoice.Number} trafiła do KSeF. Wystaw do niej korektę.";
                    }
                }

                var online = !string.IsNullOrWhiteSpace(order.PaymentIntentId);
                order.Status = online ? SaleOrderStatus.Cancelled : SaleOrderStatus.Refunded;
                order.RefundedAtUtc = online ? null : now;
                order.ClosedReason = Clean(reason, 300);
                order.UpdatedAtUtc = now;
                await db.SaveChangesAsync(token);
                return (new SaleDone(order), true);
            }, tenantId, cancellationToken: ct);

        if (result is not SaleDone done)
            return result;
        await audit.LogTenantActionAsync(tenantId, "SaleOrderCancel", nameof(SaleOrder), orderId,
            $"Anulowano zamówienie {done.Order.Number} na {done.Order.TotalAmount.Pln()}{(restock ? ", towar wrócił na stan" : string.Empty)}",
            cancellationToken: ct);
        if (done.Order.Status == SaleOrderStatus.Cancelled)
        {
            var refund = await ResumeRefundAsync(tenantId, orderId, ct);
            if (refund is SaleRefused waiting)
                return done with { Warning = Join($"Zamówienie anulowane, ale pieniądze jeszcze nie wróciły. {waiting.Message}", warning) };
            if (refund is SaleDone refunded)
                return refunded with { Warning = Join(refunded.Warning, warning) };
        }

        return done with { Warning = warning };
    }

    /// <summary>Zleca zwrot anulowanego zamówienia albo sprawdza wynik poprzedniego zlecenia. Bezpieczne do powtarzania.</summary>
    public async Task<SaleResult> ResumeRefundAsync(Guid tenantId, Guid orderId, CancellationToken ct = default)
    {
        var first = false;
        PendingRentalRefund? claim = null;
        var reserved = await PostgresSerializationRetry.ExecuteConditionalAsync<SaleResult>(
            factory, async (db, postgres, token) =>
            {
                if (await LockAsync(db, postgres, tenantId, orderId, token) is not { } order)
                    return (new SaleRefused("Nie znaleziono zamówienia. Odśwież listę."), false);
                if (order.Status == SaleOrderStatus.Refunded)
                    return (new SaleDone(order), false);
                if (order.Status != SaleOrderStatus.Cancelled || order.PaymentIntentId is not { Length: > 0 } payment)
                    return (Moved(order), false);

                var now = DateTime.UtcNow;
                var pending = order.PendingRefund;
                if (pending is not null && now - pending.AttemptedAtUtc < RentalRefunds.RetryAfter)
                    return (new SaleRefused(RentalRefunds.NeedsReconciliation(pending) ? RentalRefunds.Reconcile : RentalRefunds.Pending), false);

                first = pending is null;
                claim = new PendingRentalRefund(Guid.NewGuid(), pending?.OperationId ?? Guid.NewGuid(), $"goods-refund:{orderId:N}",
                    order.TotalAmount, payment, pending?.StartedAtUtc ?? now, now, pending?.ProviderReference);
                order.PendingRefund = claim;
                await db.SaveChangesAsync(token);
                return (new SaleDone(order), true);
            }, tenantId, cancellationToken: ct);
        if (reserved is not SaleDone { Order.Status: SaleOrderStatus.Cancelled } || claim is not { } ticket)
            return reserved;

        // Odpowiedź operatora zapisujemy także wtedy, gdy przeglądarka już się rozłączyła.
        var reply = await RentalRefunds.TransferAsync(gateway, logger, tenantId, orderId, ticket, first);
        using var saving = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var settled = await PostgresSerializationRetry.ExecuteConditionalAsync<SaleResult>(
            factory, async (db, postgres, token) =>
            {
                var order = await LockAsync(db, postgres, tenantId, orderId, token);
                if (order?.PendingRefund?.AttemptId != ticket.AttemptId)
                    return (new SaleRefused(RentalRefunds.InProgress), false);

                order.PendingRefund = reply is RefundAnswer.Waiting waiting ? ticket with { ProviderReference = waiting.Reference } : null;
                if (reply is RefundAnswer.Approved)
                    (order.Status, order.RefundedAtUtc) = (SaleOrderStatus.Refunded, DateTime.UtcNow);
                order.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(token);
                return (reply switch
                {
                    RefundAnswer.Approved => new SaleDone(order),
                    RefundAnswer.Rejected rejected => new SaleRefused(rejected.Reason),
                    RefundAnswer.Waiting => new SaleRefused(order.PendingRefund is { } open && RentalRefunds.NeedsReconciliation(open)
                        ? RentalRefunds.Reconcile : RentalRefunds.Pending)
                }, true);
            }, tenantId, cancellationToken: saving.Token);

        if (settled is SaleDone done)
        {
            await audit.LogTenantActionAsync(tenantId, "SaleOrderRefund", nameof(SaleOrder), orderId,
                $"Zwrócono {done.Order.TotalAmount.Pln()} za zamówienie {done.Order.Number}", cancellationToken: CancellationToken.None);
            await mail.StatusAsync(done.Order, CancellationToken.None);
        }
        return settled;
    }

    /// <summary>
    /// Domyka zamówienia z właśnie potwierdzonej płatności: oddaje pieniądze za wyprzedany towar i wysyła potwierdzenia.
    /// Webhook i powrót klienta wywołują to niezależnie, więc każdy krok sprawdza, czy został już wykonany.
    /// </summary>
    internal async Task FollowUpAsync(IReadOnlyList<Guid> orderIds, CancellationToken ct)
    {
        if (orderIds.Count == 0)
            return;
        List<SaleOrder> orders;
        await using (var db = factory.CreateSystemDbContext())
        {
            orders = await db.SaleOrders.AsNoTracking().Include(o => o.Lines).Where(o => orderIds.Contains(o.Id)).ToListAsync(ct);
        }

        foreach (var order in orders)
        {
            try
            {
                if (order.Status == SaleOrderStatus.Cancelled)
                    await ResumeRefundAsync(order.TenantId, order.Id, ct);
                else if (order.Status == SaleOrderStatus.Paid && order.ConfirmationSentAtUtc is null)
                    await mail.ConfirmAsync(order, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Nie udało się domknąć zamówienia towarów {OrderId}", order.Id);
            }
        }
    }

    internal static string NumberFor(Guid id, DateTime createdAtUtc) =>
        $"TW-{PolishTimeZone.FromUtc(createdAtUtc):yyyyMMdd}-{id.ToString("N")[..8].ToUpperInvariant()}";

    internal static SaleOrderLine Take(SaleProduct product, int quantity, decimal unitPrice, DateTime now)
    {
        product.StockQuantity -= quantity;
        product.UpdatedAtUtc = now;
        return new()
        {
            Id = Guid.NewGuid(),
            SaleProductId = product.Id,
            Name = product.Name,
            Quantity = quantity,
            UnitPrice = unitPrice,
            Subtotal = unitPrice * quantity,
            StockTaken = true
        };
    }

    internal static void SetBuyer(SaleOrder order, string? name, string? email, string? phone, string? company, string? nip, string? address)
    {
        order.BuyerName = Clean(name, 200);
        order.BuyerEmail = Clean(email, 256);
        order.BuyerPhone = Clean(phone, 32);
        order.BuyerCompanyName = Clean(company, 256);
        order.BuyerNip = Clean(nip, 16);
        order.BuyerAddress = Clean(address, 512);
    }

    /// <summary>Blokuje towary zawsze w tej samej kolejności, żeby dwa zamówienia nie czekały na siebie nawzajem.</summary>
    internal static async Task<Dictionary<Guid, SaleProduct>> LockStockAsync(
        ApplicationDbContext db, bool postgres, Guid tenantId, List<Guid> ids, CancellationToken ct)
    {
        var products = postgres
            ? await db.SaleProducts.FromSqlInterpolated(
                    $"SELECT * FROM \"SaleProducts\" WHERE \"TenantId\" = {tenantId} AND \"Id\" = ANY({ids}) ORDER BY \"Id\" FOR UPDATE")
                .IgnoreQueryFilters().ToListAsync(ct)
            : await db.SaleProducts.IgnoreQueryFilters().Where(p => p.TenantId == tenantId && ids.Contains(p.Id)).ToListAsync(ct);
        return products.ToDictionary(p => p.Id);
    }

    private static Task<SaleOrder?> LockAsync(ApplicationDbContext db, bool postgres, Guid tenantId, Guid id, CancellationToken ct) =>
        postgres
            ? db.SaleOrders.FromSqlInterpolated($"SELECT * FROM \"SaleOrders\" WHERE \"Id\" = {id} AND \"TenantId\" = {tenantId} FOR UPDATE")
                .SingleOrDefaultAsync(ct)
            : db.SaleOrders.SingleOrDefaultAsync(o => o.Id == id && o.TenantId == tenantId, ct);

    private static SaleRefused Moved(SaleOrder order) =>
        new($"Zamówienie {order.Number} ma już inny stan: {SaleText.Status(order).ToLowerInvariant()}. Odśwież listę.");

    private static string? Join(string? first, string? second) =>
        string.Join(' ', new[] { first, second }.Where(s => !string.IsNullOrWhiteSpace(s))) is { Length: > 0 } text ? text : null;

    internal static string? Clean(string? value, int max) =>
        value?.Trim() is { Length: > 0 } text ? text.Length <= max ? text : text[..max] : null;
}
