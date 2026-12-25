using System.ComponentModel.DataAnnotations;
using SportRental.Shared.Services;

namespace SportRental.Shared.Validation;

[AttributeUsage(AttributeTargets.Property)]
public sealed class ValidContactPhoneAttribute() : ValidationAttribute("Sprawdź numer telefonu i kierunkowy kraju.")
{
    public override bool IsValid(object? value) =>
        value is null || value is string number &&
        (string.IsNullOrWhiteSpace(number) || PhoneValidationService.Validate(number).IsValid);
}
