using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Email;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Formatting;

namespace SportRental.Admin.Services.Sales;

/// <summary>Maile o zamówieniu towarów. Sklep demonstracyjny nigdy ich nie wysyła.</summary>
public sealed class SaleMail(
    IDbContextFactory<ApplicationDbContext> factory, IEmailSender sender, IConfiguration configuration, ILogger<SaleMail> logger)
{
    /// <summary>Potwierdzenie zakupu dla klienta i wiadomość dla sklepu. Dwa równoległe wywołania wyślą je tylko raz.</summary>
    internal async Task ConfirmAsync(SaleOrder order, CancellationToken ct)
    {
        if (!await MarkConfirmedAsync(order, DateTime.UtcNow, ct))
            return;
        // Od tej chwili nikt inny nie wyśle tej wiadomości, więc zamknięta karta klienta nie może jej przerwać.
        ct = CancellationToken.None;
        if (await ShopAsync(order.TenantId, ct) is not { IsDemo: false } shop)
            return;

        var delivery = order.Delivery == SaleDelivery.Shipping
            ? "Wyślemy je na podany adres. Gdy nadamy paczkę, dostaniesz jej numer."
            : order.RentalId is not null
                ? "Odbierzesz je razem ze sprzętem."
                : "Damy znać, gdy będzie gotowe do odbioru.";
        var sent = await SendAsync(order, shop, $"Potwierdzenie zamówienia {order.Number}",
            "Dziękujemy za zakup", $"Zamówienie jest opłacone. {delivery}", ct);
        if (!sent)
            await MarkConfirmedAsync(order, null, ct);

        // Bez tej wiadomości sklep dowiedziałby się o zamówieniu dopiero po zajrzeniu do panelu.
        if (shop.Inbox is not { } inbox)
            return;
        try
        {
            var task = order.Delivery == SaleDelivery.Shipping ? "Do wysłania" : "Do przygotowania";
            await sender.SendEmailAsync(inbox, $"Nowe zamówienie {order.Number} ({order.TotalAmount.Pln()})",
                Body(order, shop, task,
                    $"Klient: {order.BuyerName ?? "—"}, {order.BuyerPhone ?? "brak telefonu"}, {order.BuyerEmail ?? "brak e-maila"}.",
                    MailFrame.Button(configuration, "/admin/sales", "Otwórz zamówienia"), forShop: true),
                MailFrame.ReplyTo(order.BuyerEmail));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Nie udało się powiadomić sklepu o zamówieniu {OrderId}", order.Id);
        }
    }

    /// <summary>Wiadomość o zmianie stanu. Zwraca false tylko wtedy, gdy klient ma adres, a wysyłka się nie udała.</summary>
    internal async Task<bool> StatusAsync(SaleOrder order, CancellationToken ct)
    {
        var (title, text) = order.Status switch
        {
            SaleOrderStatus.Ready => ("Zamówienie czeka na odbiór", "Możesz odebrać je w godzinach otwarcia wypożyczalni."),
            SaleOrderStatus.Shipped => ("Zamówienie jest w drodze", Parcel(order)),
            SaleOrderStatus.Refunded => ("Zwróciliśmy pieniądze za zamówienie",
                $"{(order.ClosedReason is { } reason ? $"Powód: {reason.TrimEnd('.')}. " : string.Empty)}Zwracamy {order.TotalAmount.Pln()}. "
                + "Pieniądze wrócą tą samą drogą, którą została wykonana płatność, zwykle w ciągu kilku dni."
                + (order.RentalId is null ? string.Empty : " Rezerwacja sprzętu pozostaje bez zmian.")),
            _ => (string.Empty, string.Empty)
        };
        if (title.Length == 0 || order.Source == SaleOrderSource.Counter || string.IsNullOrWhiteSpace(order.BuyerEmail) ||
            await ShopAsync(order.TenantId, ct) is not { IsDemo: false } shop)
            return true;

        SaleOrder full;
        await using (var db = factory.CreateSystemDbContext())
        {
            full = await db.SaleOrders.AsNoTracking().Include(o => o.Lines).SingleAsync(o => o.Id == order.Id, ct);
        }
        return await SendAsync(full, shop, $"{title} ({order.Number})", title, text, ct);
    }

    private static string Parcel(SaleOrder order) => (order.Carrier, order.TrackingNumber) switch
    {
        ({ } carrier, { } number) => $"Przewoźnik: {carrier}. Numer paczki: {number}.",
        (null, { } number) => $"Numer paczki: {number}.",
        ({ } carrier, null) => $"Przewoźnik: {carrier}.",
        _ => "Paczka została nadana."
    };

    private async Task<bool> SendAsync(SaleOrder order, MailShop shop, string subject, string title, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(order.BuyerEmail))
            return true;
        try
        {
            ct.ThrowIfCancellationRequested();
            await sender.SendEmailAsync(order.BuyerEmail, subject, Body(order, shop, title, text, MailFrame.Button(configuration, "/my-rentals", "Zobacz zamówienie")),
                MailFrame.ReplyTo(shop.Email));
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Nie udało się wysłać maila o zamówieniu {OrderId}", order.Id);
            return false;
        }
    }

    private static string Body(SaleOrder order, MailShop shop, string title, string text, string link, bool forShop = false)
    {
        var rows = order.Lines.OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(line => MailFrame.Row($"{line.Name} × {line.Quantity}", line.Subtotal.Pln())).ToList();
        if (order.ShippingAmount > 0m)
            rows.Add(MailFrame.Row("Wysyłka", order.ShippingAmount.Pln()));
        rows.Add(MailFrame.Row("Razem", order.TotalAmount.Pln(), strong: true));

        var address = order.Delivery == SaleDelivery.Shipping
            ? $"<p style=\"margin:16px 0 0;\"><strong>Adres wysyłki:</strong> {MailFrame.Encode(order.ShippingStreet)}, {MailFrame.Encode(order.ShippingPostalCode)} {MailFrame.Encode(order.ShippingCity)}</p>"
            : shop.Address is null || forShop ? string.Empty : $"<p style=\"margin:16px 0 0;\"><strong>Odbiór:</strong> {MailFrame.Encode(shop.Address)}</p>";
        return MailFrame.Html(shop.Name, title, text,
            $"<p style=\"margin:0 0 8px;font-size:13px;color:#5B6B82;\">Numer zamówienia: {MailFrame.Encode(order.Number)}</p>{MailFrame.Table(rows)}{address}{link}",
            forShop ? string.Empty : MailFrame.Contact("Pytania o zamówienie", shop));
    }

    private async Task<MailShop?> ShopAsync(Guid tenantId, CancellationToken ct)
    {
        await using var db = factory.CreateSystemDbContext();
        return await MailShop.ReadAsync(db, tenantId, ct);
    }

    private Task<bool> MarkConfirmedAsync(SaleOrder order, DateTime? at, CancellationToken ct) =>
        PostgresSerializationRetry.ExecuteConditionalAsync<bool>(factory, async (db, _, token) =>
        {
            var current = await db.SaleOrders.SingleOrDefaultAsync(o => o.Id == order.Id, token);
            if (current is null || at.HasValue == current.ConfirmationSentAtUtc.HasValue)
                return (false, false);
            current.ConfirmationSentAtUtc = at;
            await db.SaveChangesAsync(token);
            return (true, true);
        }, order.TenantId, cancellationToken: ct);
}
