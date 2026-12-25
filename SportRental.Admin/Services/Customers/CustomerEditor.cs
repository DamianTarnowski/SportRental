using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Services;
using SportRental.Shared.Validation;

namespace SportRental.Admin.Services.Customers;

public sealed record CustomerSaved(Customer Customer);
public sealed record CustomerEditRefused(string Reason);
public union CustomerEditResult(CustomerSaved, CustomerEditRefused);

/// <summary>Fields an operator can change. Reviews and consent are managed separately.</summary>
internal sealed record CustomerDetails(
    string FullName, string? Email, string? Phone, string? DocumentNumber,
    string? Address, string? CompanyName, string? Nip, string? Notes, string? Tags)
{
    internal static CustomerDetails Read(Customer c) => new(c.FullName, c.Email, c.PhoneNumber, c.DocumentNumber,
        c.Address, c.CompanyName, c.Nip, c.Notes, c.Tags);

    internal void Apply(Customer customer)
    {
        customer.FullName = FullName;
        customer.Email = Email;
        customer.PhoneNumber = Phone;
        customer.DocumentNumber = DocumentNumber;
        customer.Address = Address;
        customer.CompanyName = CompanyName;
        customer.Nip = Nip;
        customer.Notes = Notes;
        customer.Tags = Tags;
    }
}

internal static class CustomerEditor
{
    internal const string SharedMessage = "To wspólne konto klienta. Dane osobowe można zmienić tylko w jego profilu.";

    internal static Customer Copy(Customer original)
    {
        var copy = new Customer { Id = original.Id, TenantId = original.TenantId, CreatedAtUtc = original.CreatedAtUtc };
        CustomerDetails.Read(original).Apply(copy);
        return copy;
    }

    internal static async Task<bool> IsSharedAsync(
        ApplicationDbContext db, Guid customerId, Guid tenantId, CancellationToken ct = default) =>
        await db.MarketplaceOrders.IgnoreQueryFilters().AnyAsync(o => o.CustomerId == customerId, ct)
        || await db.Rentals.IgnoreQueryFilters().AnyAsync(r => r.CustomerId == customerId && r.TenantId != tenantId, ct);

    internal static async Task<CustomerEditResult> SaveAsync(
        IDbContextFactory<ApplicationDbContext> factory, Guid tenantId, Customer draft, Customer? original,
        CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty)
            return new CustomerEditRefused("Wybierz wypożyczalnię przed zapisem klienta.");
        if (original is not null && (original.TenantId != tenantId || draft.Id != original.Id))
            return new CustomerEditRefused(SharedMessage);

        var name = draft.FullName?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 256)
            return new CustomerEditRefused("Podaj imię i nazwisko o długości do 256 znaków.");
        var email = Clean(draft.Email);
        if (email is not null && (email.Length > 256 || !new EmailAddressAttribute().IsValid(email)))
            return new CustomerEditRefused("Sprawdź adres e-mail klienta.");
        if (!PolishNipValidator.TryNormalize(draft.Nip, out var nip))
            return new CustomerEditRefused("Podaj poprawny NIP firmy albo pozostaw pole puste.");

        var phone = Clean(draft.PhoneNumber);
        if (phone is not null && phone != original?.PhoneNumber)
        {
            phone = PhoneValidationService.Normalize(phone);
            if (phone is null)
                return new CustomerEditRefused("Sprawdź numer telefonu i kierunkowy kraju.");
        }
        var values = new CustomerDetails(name, email, phone, Clean(draft.DocumentNumber), Clean(draft.Address),
            Clean(draft.CompanyName), nip, Clean(draft.Notes), Clean(draft.Tags));
        if (values.Phone is { Length: > 32 } || values.Address is { Length: > 512 }
            || values.DocumentNumber is { Length: > 128 } || values.CompanyName is { Length: > 256 })
            return new CustomerEditRefused("Sprawdź długość telefonu, adresu, dokumentu i nazwy firmy.");
        if (values.Tags is { Length: > 500 })
            return new CustomerEditRefused("Tagi mogą mieć łącznie do 500 znaków. Usuń część tagów.");
        if (values.Notes is { Length: > 1024 })
            return new CustomerEditRefused("Notatki mogą mieć maksymalnie 1024 znaki.");

        var previous = original is null ? null : CustomerDetails.Read(original);
        var id = original?.Id ?? Guid.NewGuid();
        return await PostgresSerializationRetry.ExecuteConditionalAsync<CustomerEditResult>(
            factory, async (db, _, token) =>
            {
                Customer target;
                if (previous is null)
                {
                    target = new Customer { Id = id, TenantId = tenantId, CreatedAtUtc = DateTime.UtcNow };
                    db.Customers.Add(target);
                }
                else
                {
                    var existing = await db.Customers.SingleOrDefaultAsync(c => c.Id == id, token);
                    if (existing is null)
                        return (new CustomerEditRefused("Klient nie jest już dostępny. Odśwież listę."), false);
                    if (existing.TenantId != tenantId || await IsSharedAsync(db, id, tenantId, token))
                        return (new CustomerEditRefused(SharedMessage), false);
                    if (CustomerDetails.Read(existing) != previous)
                        return (new CustomerEditRefused(
                            "Dane klienta zmieniły się w trakcie edycji. Otwórz ponownie aktualną kartę klienta."), false);
                    target = existing;
                }

                values.Apply(target);
                await db.SaveChangesAsync(token);
                return (new CustomerSaved(target), true);
            }, tenantId: tenantId, cancellationToken: ct);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
