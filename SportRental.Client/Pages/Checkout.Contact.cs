using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;
using SportRental.Shared.Components;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace SportRental.Client.Pages;

public partial class Checkout
{
    private InputText? _nameInput;
    private InputText? _emailInput;
    private PhoneInput? _phoneInput;
    private InputTextArea? _addressInput;
    private InputText? _companyInput;
    private InputText? _nipInput;
    private bool _focusFirstError;

    private CustomerProfileSnapshot? _expectedProfile;

    private Task<CustomerDto?> SaveOrderContactAsync(Guid id, string email, CustomerProfileSnapshot? expected) =>
        Api.UpdateCustomerAsync(id, new CreateCustomerRequest
        {
            FullName = _customer.FullName.Trim(),
            Email = email,
            PhoneNumber = _customer.PhoneNumber,
            Address = _customer.Address,
            DocumentNumber = _customer.DocumentNumber,
            Notes = _customer.Notes,
            ExpectedProfile = expected,
            KeepInvoiceDetails = true
        });

    // The form is temporarily disabled during submit. Focus after rendering the
    // errors and re-enabling the controls, including when the layout changed.
    private async Task FocusFirstErrorAsync()
    {
        bool Invalid(string name) =>
            _customerEditContext.GetValidationMessages(_customerEditContext.Field(name)).Any();

        try
        {
            ElementReference? field;
            if (Invalid(nameof(_customer.FullName))) field = _nameInput?.Element;
            else if (Invalid(nameof(_customer.Email))) field = _emailInput?.Element;
            else if (Invalid(nameof(_customer.PhoneNumber)))
            {
                if (_phoneInput is not null)
                    await _phoneInput.FocusAsync();
                return;
            }
            else if (Invalid(nameof(_customer.Address))) field = _addressInput?.Element;
            else if (_customer.WantCompanyInvoice && Invalid(nameof(_customer.CompanyName))) field = _companyInput?.Element;
            else if (_customer.WantCompanyInvoice && Invalid(nameof(_customer.Nip))) field = _nipInput?.Element;
            else return;

            if (field is { } target)
                await target.FocusAsync();
        }
        catch (JSDisconnectedException) { }
        catch (OperationCanceledException) { }
    }
}
