using System.ComponentModel.DataAnnotations;

namespace SportRental.Infrastructure.Domain;

/// <summary>
/// Zamówienie towarów w jednej wypożyczalni. Może towarzyszyć wynajmowi z tej samej płatności, ale kwota wynajmu,
/// kaucja, rabaty i zwrot sprzętu nigdy z niego nie korzystają. Kupujący i nazwy towarów są zapisane z chwili zakupu.
/// </summary>
public class SaleOrder
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }

    [Required, MaxLength(40)]
    public string Number { get; set; } = string.Empty;

    public SaleOrderSource Source { get; set; }
    public SaleOrderStatus Status { get; set; }
    public SaleDelivery Delivery { get; set; }

    public Guid? CustomerId { get; set; }
    public Customer? Customer { get; set; }

    /// <summary>Wynajem kupiony razem z towarem albo ten, do którego obsługa dopisała towar.</summary>
    public Guid? RentalId { get; set; }
    public Rental? Rental { get; set; }

    /// <summary>Płatność online, z której powstało zamówienie. Jedna płatność daje najwyżej jedno zamówienie na wypożyczalnię.</summary>
    public Guid? CheckoutSessionId { get; set; }

    [MaxLength(200)]
    public string? BuyerName { get; set; }
    [MaxLength(256)]
    public string? BuyerEmail { get; set; }
    [MaxLength(32)]
    public string? BuyerPhone { get; set; }
    [MaxLength(256)]
    public string? BuyerCompanyName { get; set; }
    [MaxLength(16)]
    public string? BuyerNip { get; set; }
    [MaxLength(512)]
    public string? BuyerAddress { get; set; }

    [MaxLength(200)]
    public string? ShippingStreet { get; set; }
    [MaxLength(6)]
    public string? ShippingPostalCode { get; set; }
    [MaxLength(100)]
    public string? ShippingCity { get; set; }

    [MaxLength(60)]
    public string? Carrier { get; set; }
    [MaxLength(80)]
    public string? TrackingNumber { get; set; }

    public decimal ItemsAmount { get; set; }
    public decimal ShippingAmount { get; set; }
    public decimal TotalAmount { get; set; }

    /// <summary>Online, Cash, Card albo Transfer.</summary>
    [MaxLength(20)]
    public string PaymentMethod { get; set; } = "Online";
    public DateTime PaidAtUtc { get; set; }
    [MaxLength(64)]
    public string? PaymentIntentId { get; set; }

    /// <summary>Zlecony, jeszcze niepotwierdzony zwrot. Trwały, żeby restart nie wysłał pieniędzy drugi raz.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public PendingRentalRefund? PendingRefund { get; set; }
    public DateTime? RefundedAtUtc { get; set; }

    /// <summary>Dlaczego zamówienie anulowano lub zwrócono, pokazywane kupującemu i obsłudze.</summary>
    [MaxLength(300)]
    public string? ClosedReason { get; set; }

    [MaxLength(1000)]
    public string? Notes { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
    public DateTime? ReadyAtUtc { get; set; }
    public DateTime? ShippedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }

    /// <summary>Kiedy wysłano potwierdzenie zakupu. Zapis przed wysyłką chroni przed drugim mailem z webhooka.</summary>
    public DateTime? ConfirmationSentAtUtc { get; set; }

    public List<SaleOrderLine> Lines { get; set; } = [];

    /// <summary>Sprzedaż, która się utrzymała. Anulowane i zwrócone zamówienia nie są przychodem.</summary>
    public bool Counts => Status is not (SaleOrderStatus.Cancelled or SaleOrderStatus.Refunded);
}

public class SaleOrderLine
{
    public Guid Id { get; set; }
    public Guid SaleOrderId { get; set; }
    public SaleOrder? SaleOrder { get; set; }
    public Guid SaleProductId { get; set; }
    public SaleProduct? SaleProduct { get; set; }

    [Required, MaxLength(200)]
    public string Name { get; set; } = string.Empty;
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Subtotal { get; set; }

    /// <summary>Czy sztuki zeszły ze stanu i nie zostały jeszcze oddane. Chroni przed podwójnym oddaniem.</summary>
    public bool StockTaken { get; set; }
}

public enum SaleOrderSource
{
    Online = 0,
    Counter = 1
}

public enum SaleDelivery
{
    Pickup = 0,
    Shipping = 1
}

public enum SaleOrderStatus
{
    /// <summary>Opłacone, czeka na przygotowanie.</summary>
    Paid = 0,
    /// <summary>Przygotowane, klient może odebrać.</summary>
    Ready = 1,
    /// <summary>Nadane do klienta.</summary>
    Shipped = 2,
    /// <summary>Odebrane albo doręczone.</summary>
    Completed = 3,
    /// <summary>Anulowane, pieniądze jeszcze nie wróciły.</summary>
    Cancelled = 4,
    /// <summary>Pieniądze zwrócone.</summary>
    Refunded = 5
}
