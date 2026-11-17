using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using MudBlazor;
using MudBlazor.Services;
using MudBlazor.Translations;

namespace SportRental.Shared.Localization;

/// <summary>
/// Polska lokalizacja komunikatów, paginacji, filtrów i etykiet dostępności komponentów MudBlazor 9
/// (własne dopracowane etykiety RentSpot + pełny zasób <see cref="LanguageResource"/> pl-PL z MudBlazor.Translations).
/// </summary>
public sealed class PolishMudLocalizer : MudLocalizer
{
    private static readonly CultureInfo PolishCulture = CultureInfo.GetCultureInfo("pl-PL");

    private static readonly Dictionary<string, string> Translations = new(StringComparer.Ordinal)
    {
        ["Converter_ConversionError"] = "Błąd konwersji: {0}",
        ["Converter_ConversionFailed"] = "Konwersja z {0} na {1} nie powiodła się: {2}",
        ["Converter_ConversionNotImplemented"] = "Konwersja na typ {0} nie jest obsługiwana",
        ["Converter_InvalidBoolean"] = "Nieprawidłowa wartość logiczna",
        ["Converter_InvalidDateTime"] = "Nieprawidłowa data lub godzina",
        ["Converter_InvalidGUID"] = "Nieprawidłowy identyfikator GUID",
        ["Converter_InvalidNumber"] = "Nieprawidłowa liczba",
        ["Converter_InvalidTimeSpan"] = "Nieprawidłowy przedział czasu",
        ["Converter_InvalidType"] = "Nieprawidłowa wartość typu {0}",
        ["Converter_NotValueOf"] = "Wartość spoza zakresu {0}",
        ["Converter_UnableToConvert"] = "Nie można przekonwertować wartości z typu {1} na {0}",

        ["HeatMap_Less"] = "Mniej",
        ["HeatMap_More"] = "Więcej",

        ["MudAlert_Close"] = "Zamknij komunikat",
        ["MudChip_Close"] = "Usuń",
        ["MudDialog_Close"] = "Zamknij okno",
        ["MudSnackbar_Close"] = "Zamknij powiadomienie",

        ["MudBaseDatePicker_Open"] = "Otwórz kalendarz",
        ["MudBaseDatePicker_PrevMonth"] = "Poprzedni miesiąc ({0})",
        ["MudBaseDatePicker_NextMonth"] = "Następny miesiąc ({0})",
        ["MudBaseDatePicker_PrevYear"] = "Poprzedni rok ({0})",
        ["MudBaseDatePicker_NextYear"] = "Następny rok ({0})",
        ["MudTimePicker_Open"] = "Otwórz wybór godziny",

        ["MudCarousel_Index"] = "Slajd {0}",
        ["MudCarousel_Next"] = "Następny",
        ["MudCarousel_Previous"] = "Poprzedni",

        ["MudColorPicker_AlphaSlider"] = "Przezroczystość",
        ["MudColorPicker_Close"] = "Zamknij wybór koloru",
        ["MudColorPicker_GridView"] = "Siatka",
        ["MudColorPicker_HideSwatches"] = "Ukryj próbki",
        ["MudColorPicker_HueSlider"] = "Odcień",
        ["MudColorPicker_ModeSwitch"] = "Zmień tryb koloru",
        ["MudColorPicker_Open"] = "Wybierz kolor",
        ["MudColorPicker_PaletteView"] = "Paleta",
        ["MudColorPicker_ShowSwatches"] = "Pokaż próbki",
        ["MudColorPicker_SpectrumView"] = "Spektrum",

        ["MudDataGrid_AddFilter"] = "Dodaj filtr",
        ["MudDataGrid_Apply"] = "Zastosuj",
        ["MudDataGrid_Cancel"] = "Anuluj",
        ["MudDataGrid_Clear"] = "Wyczyść",
        ["MudDataGrid_ClearFilter"] = "Wyczyść filtr",
        ["MudDataGrid_CollapseAllGroups"] = "Zwiń wszystkie grupy",
        ["MudDataGrid_Column"] = "Kolumna",
        ["MudDataGrid_Columns"] = "Kolumny",
        ["MudDataGrid_Contains"] = "zawiera",
        ["MudDataGrid_EndsWith"] = "kończy się na",
        ["MudDataGrid_Equals"] = "równa się",
        ["MudDataGrid_ExpandAllGroups"] = "Rozwiń wszystkie grupy",
        ["MudDataGrid_False"] = "nie",
        ["MudDataGrid_Filter"] = "Filtruj",
        ["MudDataGrid_FilterValue"] = "Wartość filtru",
        ["MudDataGrid_Group"] = "Grupuj",
        ["MudDataGrid_Hide"] = "Ukryj",
        ["MudDataGrid_HideAll"] = "Ukryj wszystko",
        ["MudDataGrid_Is"] = "jest",
        ["MudDataGrid_IsAfter"] = "po dacie",
        ["MudDataGrid_IsBefore"] = "przed datą",
        ["MudDataGrid_IsEmpty"] = "jest puste",
        ["MudDataGrid_IsNot"] = "nie jest",
        ["MudDataGrid_IsNotEmpty"] = "nie jest puste",
        ["MudDataGrid_IsOnOrAfter"] = "w dniu lub po",
        ["MudDataGrid_IsOnOrBefore"] = "w dniu lub przed",
        ["MudDataGrid_Loading"] = "Ładowanie...",
        ["MudDataGrid_MoveDown"] = "Przesuń w dół",
        ["MudDataGrid_MoveUp"] = "Przesuń w górę",
        ["MudDataGrid_NoRecords"] = "Brak pasujących rekordów",
        ["MudDataGrid_NotContains"] = "nie zawiera",
        ["MudDataGrid_NotEquals"] = "różne od",
        ["MudDataGrid_OpenFilters"] = "Otwórz filtry",
        ["MudDataGrid_Operator"] = "Operator",
        ["MudDataGrid_RefreshData"] = "Odśwież dane",
        ["MudDataGrid_RemoveFilter"] = "Usuń filtr",
        ["MudDataGrid_Save"] = "Zapisz",
        ["MudDataGrid_ShowAll"] = "Pokaż wszystko",
        ["MudDataGrid_ShowColumnOptions"] = "Opcje kolumny",
        ["MudDataGrid_Sort"] = "Sortuj",
        ["MudDataGrid_StartsWith"] = "zaczyna się od",
        ["MudDataGrid_ToggleGroupExpansion"] = "Rozwiń lub zwiń grupę",
        ["MudDataGrid_True"] = "tak",
        ["MudDataGrid_Ungroup"] = "Rozgrupuj",
        ["MudDataGrid_Unsort"] = "Wyłącz sortowanie",
        ["MudDataGrid_Value"] = "Wartość",

        ["MudDataGridPager_AllItems"] = "Wszystkie",
        ["MudDataGridPager_FirstPage"] = "Pierwsza strona",
        ["MudDataGridPager_InfoFormat"] = "{0}–{1} z {2}",
        ["MudDataGridPager_LastPage"] = "Ostatnia strona",
        ["MudDataGridPager_NextPage"] = "Następna strona",
        ["MudDataGridPager_PreviousPage"] = "Poprzednia strona",
        ["MudDataGridPager_RowsPerPage"] = "Wierszy na stronę:",

        ["MudFileUpload_FileSizeError"] = "Plik „{0}” przekracza maksymalny dozwolony rozmiar ({1} B).",

        ["MudInput_Clear"] = "Wyczyść",
        ["MudInput_Decrement"] = "Zmniejsz wartość",
        ["MudInput_Increment"] = "Zwiększ wartość",

        ["MudNavGroup_ToggleExpand"] = "Rozwiń lub zwiń sekcję {0}",
        ["MudPageContentNavigation_NavMenu"] = "Spis treści",

        ["MudPagination_CurrentPage"] = "Bieżąca strona {0}",
        ["MudPagination_FirstPage"] = "Pierwsza strona",
        ["MudPagination_LastPage"] = "Ostatnia strona",
        ["MudPagination_NextPage"] = "Następna strona",
        ["MudPagination_PageIndex"] = "Strona {0}",
        ["MudPagination_PreviousPage"] = "Poprzednia strona",

        ["MudRatingItem_Label"] = "Ocena {0}",

        ["MudStepper_Complete"] = "Zakończ",
        ["MudStepper_Next"] = "Dalej",
        ["MudStepper_Previous"] = "Wstecz",
        ["MudStepper_Reset"] = "Resetuj",
        ["MudStepper_Skip"] = "Pomiń",

        ["MudTablePager_FirstPage"] = "Pierwsza strona",
        ["MudTablePager_InfoFormat"] = "{first_item}–{last_item} z {all_items}",
        ["MudTablePager_LastPage"] = "Ostatnia strona",
        ["MudTablePager_NextPage"] = "Następna strona",
        ["MudTablePager_PreviousPage"] = "Poprzednia strona",
        ["MudTablePager_RowsPerPage"] = "Wierszy na stronę:",

        ["MudTreeView_CollapseItem"] = "Zwiń",
        ["MudTreeView_ExpandItem"] = "Rozwiń",
    };

    public override LocalizedString this[string key]
    {
        get
        {
            if (TryResolveTemplate(key, out var translated))
            {
                return new LocalizedString(key, translated, resourceNotFound: false);
            }

            return new LocalizedString(key, key, resourceNotFound: true);
        }
    }

    public override LocalizedString this[string key, params object[] arguments]
    {
        get
        {
            if (TryResolveTemplate(key, out var template))
            {
                var formatted = arguments is { Length: > 0 }
                    ? string.Format(PolishCulture, template, arguments)
                    : template;
                return new LocalizedString(key, formatted, resourceNotFound: false);
            }

            return new LocalizedString(key, key, resourceNotFound: true);
        }
    }

    private static bool TryResolveTemplate(string key, out string translated)
    {
        if (Translations.TryGetValue(key, out var custom) && !string.IsNullOrWhiteSpace(custom))
        {
            translated = custom;
            return true;
        }

        var communityPl = LanguageResource.ResourceManager.GetString(key, PolishCulture);
        if (!string.IsNullOrWhiteSpace(communityPl))
        {
            translated = communityPl;
            return true;
        }

        translated = key;
        return false;
    }
}

public sealed class PolishLocalizationInterceptor : DefaultLocalizationInterceptor
{
    public PolishLocalizationInterceptor(ILoggerFactory loggerFactory, MudLocalizer mudLocalizer)
        : base(loggerFactory, mudLocalizer)
    {
        IgnoreDefaultEnglish = true;
    }
}

public static class PolishMudLocalizationExtensions
{
    public static IServiceCollection AddPolishMudLocalization(this IServiceCollection services)
    {
        services.AddMudTranslations();
        services.AddTransient<MudLocalizer, PolishMudLocalizer>();
        services.AddLocalizationInterceptor<PolishLocalizationInterceptor>();
        return services;
    }
}
