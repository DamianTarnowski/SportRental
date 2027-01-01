using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SportRental.Admin.Services.Email;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Services.Time;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Formatting;

namespace SportRental.Admin.Services.Rentals;

/// <summary>
/// Wiadomości o rezerwacjach: do wypożyczalni, gdy klient coś zrobił w internecie, i do klienta, gdy rezerwacja przepadła.
/// Sklep demonstracyjny nigdy ich nie wysyła.
/// </summary>
public sealed class BookingMail(
    IDbContextFactory<ApplicationDbContext> factory, IEmailSender sender, IConfiguration configuration, ILogger<BookingMail> logger)
{
    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");

    private sealed record Booking(Rental Rental, MailShop Shop, IReadOnlyDictionary<Guid, string> Names, bool HasGoods)
    {
        internal DateTime From { get; } = PolishTimeZone.FromUtc(Rental.StartDateUtc);
        internal DateTime To { get; } = PolishTimeZone.FromUtc(Rental.EndDateUtc);
        internal string? Buyer { get; } = string.IsNullOrWhiteSpace(Rental.Customer?.Email) ? null : Rental.Customer.Email;

        internal List<string> Rows() =>
        [
            MailFrame.Row("Odbiór", Moment(From)), MailFrame.Row("Zwrot", Moment(To)),
            .. Rental.Items.Select(item => MailFrame.Row(Names.GetValueOrDefault(item.ProductId, "Sprzęt"), $"{item.Quantity} szt."))
        ];

        private static string Moment(DateTime local) => local.ToString("ddd d MMM, HH:mm", Polish);
    }

    /// <summary>Nowa rezerwacja z internetu. Webhook i powrót klienta mogą wywołać to równocześnie, a wiadomość wyjdzie raz.</summary>
    internal async Task BookedAsync(Guid rentalId)
    {
        try
        {
            if (!await MarkAsync(rentalId, DateTime.UtcNow))
                return;
            try
            {
                if (await ReadAsync(rentalId) is { Shop.Inbox: { } inbox } booking)
                    await TellShopAsync(booking, inbox, cancelled: false);
            }
            catch
            {
                await MarkAsync(rentalId, null);
                throw;
            }
        }
        catch (Exception ex)
        {
            // Zapłacona rezerwacja jest ważniejsza niż wiadomość o niej.
            logger.LogWarning(ex, "Nie udało się powiadomić sklepu o rezerwacji {RentalId}", rentalId);
        }
    }

    /// <summary>O decyzji klienta dowiaduje się sklep, bo czeka z odłożonym sprzętem. Klient dostaje potwierdzenie w obu przypadkach.</summary>
    /// <param name="refunded">Czy depozyt wraca właśnie teraz. Mógł zostać oddany wcześniej, a wtedy klient już ma pieniądze.</param>
    internal async Task CancelledAsync(Guid rentalId, CancellationNote note, bool refunded)
    {
        try
        {
            if (await ReadAsync(rentalId) is not { } booking)
                return;
            if (!note.ByShop && booking.Shop.Inbox is { } inbox)
                await TryAsync(rentalId, () => TellShopAsync(booking, inbox, cancelled: true, refunded));
            // Porządkowanie dawnych rezerwacji nie powinno nikogo zaskoczyć mailem.
            if (booking is { Buyer: { } buyer } && booking.Rental.EndDateUtc > DateTime.UtcNow)
                await TryAsync(rentalId, () => TellBuyerAsync(booking, buyer, note, refunded));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Nie udało się przygotować wiadomości o anulowaniu {RentalId}", rentalId);
        }
    }

    private async Task TryAsync(Guid rentalId, Func<Task> send)
    {
        try
        {
            await send();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Nie udało się wysłać wiadomości o anulowaniu {RentalId}", rentalId);
        }
    }

    private Task TellShopAsync(Booking booking, string inbox, bool cancelled, bool refunded = false)
    {
        var rental = booking.Rental;
        var customer = rental.Customer;
        var rows = booking.Rows();
        if (cancelled && refunded)
            rows.Add(MailFrame.Row("Depozyt zwrócony klientowi", rental.DepositAmount.Pln()));
        else if (!cancelled)
        {
            if (RentalGuards.IsDepositCollected(rental))
                rows.Add(MailFrame.Row("Depozyt wpłacony przez internet", rental.DepositAmount.Pln()));
            rows.Add(MailFrame.Row("Do zapłaty za wynajem", RentalGuards.GetOutstandingAmount(rental).Pln(), strong: true));
        }

        var notes = string.Empty;
        if (!string.IsNullOrWhiteSpace(rental.Notes))
            notes += MailFrame.Paragraph($"Uwagi klienta: {rental.Notes.Trim()}");
        if (booking.HasGoods)
            notes += MailFrame.Paragraph(cancelled
                ? "Klient kupił też towary. To zamówienie zostaje i znajdziesz je w „Zamówieniach”."
                : "Klient kupił też towary. Ich lista jest w osobnej wiadomości.");

        var contact = customer is null ? "Dane klienta są w panelu."
            : $"{customer.FullName}, {(string.IsNullOrWhiteSpace(customer.PhoneNumber) ? "bez telefonu" : customer.PhoneNumber)}"
                + (booking.Buyer is null ? "." : $", {booking.Buyer}. Odpowiedz na tę wiadomość, żeby napisać do klienta.");
        return sender.SendEmailAsync(inbox,
            $"{(cancelled ? "Anulowana" : "Nowa")} rezerwacja na {booking.From.ToString("d.MM, HH:mm", Polish)}: {customer?.FullName ?? "klient"}",
            MailFrame.Html(booking.Shop.Name, cancelled ? "Klient anulował rezerwację" : "Nowa rezerwacja", contact,
                MailFrame.Table(rows) + notes + MailFrame.Button(configuration, $"/admin/rentals?highlight={rental.Id}", cancelled ? "Zobacz w panelu" : "Zobacz rezerwację")),
            MailFrame.ReplyTo(booking.Buyer));
    }

    private Task TellBuyerAsync(Booking booking, string buyer, CancellationNote note, bool refunded)
    {
        var text = note.ByShop ? "Wypożyczalnia odwołała tę rezerwację." : "Zgodnie z Twoją prośbą rezerwacja jest anulowana.";
        if (note is { ByShop: true, Reason: { } reason })
            text += $" Powód: {reason.TrimEnd('.')}.";
        if (refunded)
            text += $" Zwracamy depozyt {booking.Rental.DepositAmount.Pln()}. Pieniądze wrócą tą samą drogą, którą została wykonana płatność, zwykle w ciągu kilku dni.";
        var goods = booking.HasGoods ? MailFrame.Paragraph("Kupione towary zostają w osobnym zamówieniu.") : string.Empty;
        return sender.SendEmailAsync(buyer, $"Rezerwacja na {booking.From.ToString("d.MM, HH:mm", Polish)} jest anulowana",
            MailFrame.Html(booking.Shop.Name, "Rezerwacja anulowana", text,
                MailFrame.Table(booking.Rows()) + goods + MailFrame.Button(configuration, "/products", "Znajdź sprzęt na inny termin"),
                MailFrame.Contact("Pytania o rezerwację", booking.Shop)),
            MailFrame.ReplyTo(booking.Shop.Email));
    }

    private async Task<Booking?> ReadAsync(Guid rentalId)
    {
        await using var db = factory.CreateSystemDbContext();
        var rental = await db.Rentals.AsNoTracking().Include(r => r.Items).Include(r => r.Customer).SingleAsync(r => r.Id == rentalId);
        if (await MailShop.ReadAsync(db, rental.TenantId, CancellationToken.None) is not { IsDemo: false } shop)
            return null;
        var ids = rental.Items.Select(item => item.ProductId).ToList();
        return new(rental, shop, await db.Products.AsNoTracking().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name),
            (await db.SaleOrders.AsNoTracking().Where(o => o.RentalId == rentalId).ToListAsync()).Exists(o => o.Counts));
    }

    private async Task<bool> MarkAsync(Guid rentalId, DateTime? at)
    {
        await using var db = factory.CreateSystemDbContext();
        // Gdy rezerwację odwołano, zanim wiadomość wyszła, sklep już o tym wie.
        return await db.Rentals.Where(r => r.Id == rentalId && r.Source == RentalSource.Online && r.Status != RentalStatus.Cancelled
                && r.ShopNotifiedAtUtc.HasValue != at.HasValue)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.ShopNotifiedAtUtc, at)) == 1;
    }
}
