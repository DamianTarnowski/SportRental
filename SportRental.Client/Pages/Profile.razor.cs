using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;
using MudBlazor;
using SportRental.Shared.Models;
using SportRental.Shared.Services;
using SportRental.Shared.Validation;

namespace SportRental.Client.Pages;

public partial class Profile : IDisposable
{
    [CascadingParameter] private Task<AuthenticationState>? AuthStateTask { get; set; }
    private CustomerProfileSnapshot? _original;
    private Guid _customerId;
    private ProfileModel? _model;
    private EditContext? _edit;
    private bool _loading = true;
    private bool _saving;
    private bool _disposed;
    private bool _stale;
    private bool _signIn;
    private bool _newCustomer;
    private bool _saveSuccess;
    private bool _focusError;
    private string? _saveError;
    private InputText? _fullName;
    private InputText? _phone;
    private InputText? _document;
    private InputText? _company;
    private InputText? _nip;
    private InputTextArea? _address;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            await LoadProfileAsync();
            if (!_disposed) StateHasChanged();
        }

        if (_focusError && !_disposed && _edit is not null)
        {
            _focusError = false;
            await FocusInvalidFieldAsync(_edit);
        }
    }

    private async Task LoadProfileAsync()
    {
        if (_disposed || _saving)
            return;
        _loading = true;
        _signIn = _newCustomer = false;
        try
        {
#pragma warning disable BL0013 // Standalone interactive roots may not have a cascading state.
            var auth = await (AuthStateTask ?? AuthStateProvider.GetAuthenticationStateAsync());
#pragma warning restore BL0013
            if (_disposed) return;
            var user = auth.User;
            if (user.Identity?.IsAuthenticated != true)
            {
                _signIn = true;
                return;
            }

            var email = user.FindFirst(ClaimTypes.Email)?.Value ?? user.FindFirst("email")?.Value;
            var profile = Guid.TryParse(user.FindFirst("customer-id")?.Value, out var id) && id != Guid.Empty
                ? await Api.GetCustomerAsync(id)
                : !string.IsNullOrWhiteSpace(email) ? await Api.FindCustomerByEmailAsync(email) : null;
            if (_disposed) return;
            if (profile is null)
            {
                _newCustomer = true;
                return;
            }
            AcceptProfile(profile);
            await Session.SetCustomerAsync(profile);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _signIn = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            // If a conflict reload failed, keep the customer's draft intact.
            if (!_disposed && _model is not null)
                Snackbar.Add("Nie udało się odświeżyć profilu. Zachowaliśmy wpisane dane.", Severity.Warning);
        }
        finally
        {
            _loading = false;
        }
    }

    private void AcceptProfile(CustomerDto profile)
    {
        _customerId = profile.Id;
        _original = CustomerProfileSnapshot.From(profile);
        _stale = false;
        ResetForm(_original);
    }

    private void ResetForm(CustomerProfileSnapshot data)
    {
        if (_edit is not null)
            _edit.OnFieldChanged -= OnFieldChanged;
        _model = new ProfileModel
        {
            FullName = data.FullName, PhoneNumber = data.PhoneNumber, Email = data.Email,
            Address = data.Address, DocumentNumber = data.DocumentNumber, CompanyName = data.CompanyName, Nip = data.Nip
        };
        _edit = new EditContext(_model);
        _edit.OnFieldChanged += OnFieldChanged;
        _saveError = null;
        _saveSuccess = false;
    }

    private void Discard()
    {
        if (!_disposed && !_stale && !_saving && _original is not null)
            ResetForm(_original);
    }

    private void OnFieldChanged(object? sender, FieldChangedEventArgs args)
    {
        if (_disposed || sender != _edit)
            return;
        _saveSuccess = false;
        _saveError = null;
        StateHasChanged();
    }

    private void ShowProblems()
    {
        _focusError = true;
        _saveError = "Popraw oznaczone pola przed zapisem.";
    }

    private async Task FocusInvalidFieldAsync(EditContext edit)
    {
        bool Invalid(string name) => edit.GetValidationMessages(edit.Field(name)).Any();
        ElementReference? field = Invalid(nameof(ProfileModel.FullName)) ? _fullName?.Element
            : Invalid(nameof(ProfileModel.PhoneNumber)) ? _phone?.Element
            : Invalid(nameof(ProfileModel.Address)) ? _address?.Element
            : Invalid(nameof(ProfileModel.CompanyName)) ? _company?.Element
            : Invalid(nameof(ProfileModel.Nip)) ? _nip?.Element
            : Invalid(nameof(ProfileModel.DocumentNumber)) ? _document?.Element : null;
        try
        {
            if (field is { } target) await target.FocusAsync();
        }
        catch (Exception ex) when (ex is JSDisconnectedException or OperationCanceledException or JSException) { }
    }

    private async Task SaveAsync()
    {
        if (_saving || _loading || _disposed || _stale || _model is null || _original is null)
            return;
        _saving = true;
        _saveSuccess = false;
        _saveError = null;
        try
        {
            var profile = await Api.UpdateCustomerAsync(_customerId, _model.CreateRequest(_original));
            if (_disposed) return;
            if (profile is null)
            {
                _signIn = true;
                return;
            }
            AcceptProfile(profile);
            _saveSuccess = true;
            await Session.SetCustomerAsync(profile);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            _stale = true;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            _signIn = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            _saveError = "Nie otrzymaliśmy potwierdzenia zapisu. Sprawdź połączenie i spróbuj ponownie.";
        }
        finally
        {
            _saving = false;
        }
    }

    private async Task LogoutAsync()
    {
        if (_saving || _disposed) return;
        _saveError = null;
        var loggedOut = await AuthService.LogoutAsync();
        if (!loggedOut)
        {
            _saveError = "Nie udało się wylogować. Sprawdź połączenie i spróbuj ponownie.";
            return;
        }
        if (!_disposed) Navigation.NavigateTo("home", forceLoad: true);
    }

    public void Dispose()
    {
        _disposed = true;
        if (_edit is not null)
            _edit.OnFieldChanged -= OnFieldChanged;
    }

    private sealed class ProfileModel
    {
        [Required(ErrorMessage = "Podaj imię i nazwisko.")]
        [StringLength(100, ErrorMessage = "Imię i nazwisko może mieć maksymalnie {1} znaków.")]
        public string FullName { get; set; } = "";

        [Required(ErrorMessage = "Brakuje adresu e-mail na koncie.")]
        [EmailAddress(ErrorMessage = "Adres e-mail wymaga poprawienia.")]
        public string Email { get; set; } = "";

        [Required(ErrorMessage = "Podaj numer telefonu.")]
        [ValidContactPhone]
        public string PhoneNumber { get; set; } = "";

        [StringLength(200, ErrorMessage = "Adres może mieć maksymalnie {1} znaków.")]
        public string? Address { get; set; }

        [StringLength(50, ErrorMessage = "Numer dokumentu może mieć maksymalnie {1} znaków.")]
        public string? DocumentNumber { get; set; }

        [StringLength(200, ErrorMessage = "Nazwa firmy może mieć maksymalnie {1} znaków.")]
        public string? CompanyName { get; set; }

        [ValidPolishNip]
        [StringLength(20, ErrorMessage = "NIP może mieć maksymalnie {1} znaków.")]
        public string? Nip { get; set; }

        public CreateCustomerRequest CreateRequest(CustomerProfileSnapshot original)
        {
            PolishNipValidator.TryNormalize(Nip, out var nip);
            return new CreateCustomerRequest
            {
                ExpectedProfile = original,
                FullName = FullName.Trim(),
                Email = Email.Trim(),
                PhoneNumber = PhoneValidationService.Normalize(PhoneNumber) ?? PhoneNumber.Trim(),
                Address = Clean(Address),
                DocumentNumber = Clean(DocumentNumber),
                CompanyName = Clean(CompanyName),
                Nip = nip
            };
        }

        private static string? Clean(string? fieldValue) => string.IsNullOrWhiteSpace(fieldValue) ? null : fieldValue.Trim();
    }
}
