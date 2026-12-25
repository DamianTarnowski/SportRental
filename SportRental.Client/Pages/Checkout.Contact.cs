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
    private Guid? _profileNeedsReload;
    private bool _refreshFailed;

    private void RequestProfileRefresh(Guid customerId)
    {
        _refreshFailed = false;
        _profileNeedsReload = customerId;
    }

    private async Task RefreshOrderContactAsync()
    {
        if (_disposed || _profileNeedsReload is not { } id || _isLookupInProgress || OrderLocked)
            return;
        _isLookupInProgress = true;
        _refreshFailed = false;
        try
        {
            var profile = await Api.GetCustomerAsync(id);
            if (_disposed) return;
            if (profile is null || profile.Id != id)
            {
                _refreshFailed = true;
                return;
            }
            ApplyCustomerDtoToForm(profile, keepBilling: true);
            await Session.SetCustomerAsync(profile);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            _refreshFailed = true;
        }
        finally
        {
            _isLookupInProgress = false;
        }
    }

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
