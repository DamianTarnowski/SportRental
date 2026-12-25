using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;
using SportRental.Shared.Validation;

namespace SportRental.Admin.Payments;

internal union CheckoutBuyerResult(CheckoutCustomerSnapshot, ReservationRefused);

internal static class CheckoutBuyer
{
    internal static CheckoutBuyerResult ForOrder(Customer customer, CheckoutBilling? billing)
    {
        // Contact identity always comes from the current customer. A private
        // booking must not inherit saved business details or erase those defaults.
        var buyer = new CheckoutCustomerSnapshot
        {
            CustomerId = customer.Id,
            FullName = customer.FullName,
            Email = customer.Email,
            PhoneNumber = customer.PhoneNumber,
            Address = customer.Address,
            DocumentNumber = customer.DocumentNumber
        };
        if (billing is null)
            return buyer with { CompanyName = customer.CompanyName, Nip = customer.Nip };
        if (billing.Company is not { } company)
            return buyer;

        var name = company.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 200)
            return new ReservationRefused("Podaj nazwę firmy do faktury o długości do 200 znaków.");
        if (!PolishNipValidator.TryNormalize(company.Nip, out var nip) || nip is null)
            return new ReservationRefused("Podaj poprawny 10-cyfrowy numer NIP firmy.");
        return buyer with { CompanyName = name, Nip = nip };
    }
}
