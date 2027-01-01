using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using MudBlazor;
using SportRental.Shared.Formatting;

namespace SportRental.Shared.Components;

/// <summary>
/// Pole liczbowe, które przyjmuje przecinek i kropkę. Zły wpis zostaje na ekranie z komunikatem,
/// a wartość się nie zmienia. Zwykłe pole MudBlazor zamieniało „15.50” na 0, a „2,5” na 25.
/// </summary>
public class NumberField<T> : MudNumericField<T>, ICheckedNumber
{
    [CascadingParameter] private NumberCheck? Check { get; set; }

    string? ICheckedNumber.Wrong => !ConversionError ? null
        : $"{Label ?? (UserAttributes.TryGetValue("aria-label", out var name) ? name as string : null) ?? "Pole z liczbą"}: {char.ToLower(ConversionErrorMessage![0])}{ConversionErrorMessage[1..]}.";

    private static readonly Type Kind = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");
    private bool _leaving;

    protected override IConverter<T?, string?> GetDefaultConverter() => new Typed(this);

    // Kwoty zawsze z przecinkiem. Współrzędne (double) zostają z kropką, bo tak kopiuje się je do map i z map.
    protected override CultureInfo GetCulture() => Kind == typeof(double) ? CultureInfo.InvariantCulture : Polish;

    protected override T? ConvertGet(string? input)
    {
        var value = base.ConvertGet(input);
        return ConversionError ? ReadValue : value;
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        Check?.Add(this);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        Check?.Remove(this);
        await base.DisposeAsyncCore();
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
            if (Kind == typeof(decimal) && PolishNumber.MayMeanThousands(input))
                throw new FormatException($"Wpisz {value * 1000m:0} albo {value.ToString("0.00", field.GetCulture())}");
            if (whole && (value != decimal.Truncate(value) || PolishNumber.MayMeanThousands(input)))
                throw new FormatException("Wpisz liczbę całkowitą, bez kropki i przecinka");
            if (value < 0m && Comparer<T>.Default.Compare(field.Min, (T)System.Convert.ChangeType(0, Kind, CultureInfo.InvariantCulture)) >= 0)
                throw new FormatException("Liczba nie może być ujemna");
            try { return (T)System.Convert.ChangeType(value, Kind, CultureInfo.InvariantCulture); }
            catch (OverflowException) { throw new FormatException("Liczba jest za duża"); }
        }
    }
}
