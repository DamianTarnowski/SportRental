using MudBlazor;

namespace SportRental.Client.Components;

public static class ClientMudTheme
{
    // RentSpot Coral Energy v2 — retints every MudBlazor component (buttons, chips,
    // pagination, selects, dialogs, progress) to the coral/navy brand.
    public static readonly MudTheme Default = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#F96167",
            PrimaryDarken = "#E0454C",
            PrimaryLighten = "#FA8186",
            Secondary = "#2F3C7E",
            Tertiary = "#F9E795",
            AppbarBackground = "#1B2350",
            Background = "#F4F6FA",
            Success = "#1F9D61",
            Error = "#C8362B",
            Warning = "#DD8413",
            Info = "#2E66C8",
            TextPrimary = "#1C2438",
            TextSecondary = "#5B6B82",
            ActionDefault = "#5B6B82",
        },
    };
}
