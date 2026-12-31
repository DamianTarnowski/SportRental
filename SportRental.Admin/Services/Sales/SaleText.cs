using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Services.Sales;

/// <summary>Nazwy stanów zamówienia pokazywane obsłudze.</summary>
public static class SaleText
{
    public static string Status(SaleOrder order) => order.Status switch
    {
        SaleOrderStatus.Paid => order.Delivery == SaleDelivery.Shipping ? "Opłacone, do wysłania" : "Opłacone, do przygotowania",
        SaleOrderStatus.Ready => "Gotowe do odbioru",
        SaleOrderStatus.Shipped => "Wysłane",
        SaleOrderStatus.Completed => "Zakończone",
        SaleOrderStatus.Cancelled => "Anulowane, czeka na zwrot pieniędzy",
        SaleOrderStatus.Refunded => "Pieniądze zwrócone",
        _ => order.Status.ToString()
    };

    public static string Payment(string? method) => method switch
    {
        "Online" => "Online",
        "Cash" => "Gotówka",
        "Card" => "Karta",
        "Transfer" => "Przelew",
        _ => method ?? "—"
    };
}
