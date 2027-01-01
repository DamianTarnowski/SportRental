using System.Globalization;
using Microsoft.AspNetCore.Components.Web;
using MudBlazor;
using SportRental.Shared.Formatting;

namespace SportRental.Shared.Components;

/// <summary>
/// Pole liczbowe, które przyjmuje przecinek i kropkę. Zły wpis zostaje na ekranie z komunikatem,
/// a wartość się nie zmienia. Zwykłe pole MudBlazor zamieniało „15.50” na 0, a „2,5” na 25.
/// </summary>
public class NumberField<T> : MudNumericField<T>
{
    private static readonly Type Kind = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
    private bool _leaving;

    protected override IConverter<T?, string?> GetDefaultConverter() => new Typed(this);

    protected override T? ConvertGet(string? input)
    {
        var value = base.ConvertGet(input);
        return ConversionError ? ReadValue : value;
    }

    protected override async Task OnBlurredAsync(FocusEventArgs obj)
    {
        _leaving = true;
        try { await base.OnBlurredAsync(obj); }
        finally { _leaving = false; }
    }

    private bool KeepsWrongText => _leaving && ConversionError;
    protected override Task UpdateValuePropertyAsync(bool updateText) => KeepsWrongText ? Task.CompletedTask : base.UpdateValuePropertyAsync(updateText);
    protected override Task UpdateTextPropertyAsync(bool updateValue) => KeepsWrongText ? Task.CompletedTask : base.UpdateTextPropertyAsync(updateValue);

    private sealed class Typed(NumberField<T> field) : IReversibleConverter<T?, string?>
    {
        public string? Convert(T? input) => (input as IFormattable)?.ToString(field.GetFormat(), field.GetCulture());

        public T? ConvertBack(string? input)
        {
            if (string.IsNullOrWhiteSpace(input))
                return default;
            var whole = Kind == typeof(int);
            if (PolishNumber.Read(input) is not { } value)
                throw new FormatException(whole ? "Wpisz liczbę całkowitą" : "Wpisz liczbę, np. 49,90");
            if (whole && value != decimal.Truncate(value))
                throw new FormatException("Wpisz liczbę całkowitą");
            if (value < 0m && Comparer<T>.Default.Compare(field.Min, (T)System.Convert.ChangeType(0, Kind, CultureInfo.InvariantCulture)) >= 0)
                throw new FormatException("Liczba nie może być ujemna");
            try { return (T)System.Convert.ChangeType(value, Kind, CultureInfo.InvariantCulture); }
            catch (OverflowException) { throw new FormatException("Liczba jest za duża"); }
        }
    }
}
