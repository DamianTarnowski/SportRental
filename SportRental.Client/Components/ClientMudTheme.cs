using MudBlazor;

namespace SportRental.Client.Components;

public static class ClientMudTheme
{
    // RentSpot Coral Energy v2 — WCAG 2.1 AA contrast-verified palette for MudBlazor controls (Light & Dark).
    public static readonly MudTheme Default = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#C83645",
            PrimaryDarken = "#9E2730",
            PrimaryLighten = "#E04850",
            PrimaryContrastText = "#FFFFFF",
            Secondary = "#2F3C7E",
            SecondaryContrastText = "#FFFFFF",
            Tertiary = "#F9E795",
            TertiaryContrastText = "#1B2350",
            AppbarBackground = "#1B2350",
            Background = "#F4F6FA",
            Surface = "#FFFFFF",
            Success = "#047857",
            SuccessContrastText = "#FFFFFF",
            Error = "#C8362B",
            ErrorContrastText = "#FFFFFF",
            Warning = "#B45309",
            WarningContrastText = "#FFFFFF",
            Info = "#1D4ED8",
            InfoContrastText = "#FFFFFF",
            TextPrimary = "#1C2438",
            TextSecondary = "#475569",
            ActionDefault = "#475569",
            LinesDefault = "#DDE2EC",
            LinesInputs = "#C3CAD9",
            Divider = "#EBEEF5",
        },
        PaletteDark = new PaletteDark
        {
            Primary = "#C83645",
            PrimaryDarken = "#9E2730",
            PrimaryLighten = "#FA8186",
            PrimaryContrastText = "#FFFFFF",
            Secondary = "#9DAAD2",
            SecondaryContrastText = "#0F1530",
            Tertiary = "#F9E795",
            TertiaryContrastText = "#0F1530",
            AppbarBackground = "#0F1530",
            Background = "#0F1530",
            Surface = "#1B2350",
            Success = "#047857",
            SuccessContrastText = "#FFFFFF",
            Error = "#C8362B",
            ErrorContrastText = "#FFFFFF",
            Warning = "#B45309",
            WarningContrastText = "#FFFFFF",
            Info = "#2563EB",
            InfoContrastText = "#FFFFFF",
            TextPrimary = "#F1F5F9",
            TextSecondary = "#CBD5E1",
            ActionDefault = "#CBD5E1",
            LinesDefault = "rgba(255,255,255,0.14)",
            LinesInputs = "rgba(255,255,255,0.24)",
            Divider = "rgba(255,255,255,0.10)",
        },
        // Bez tego pola MudBlazora, np. numer telefonu, wracają do Arialu.
        Typography = new Typography { Default = new DefaultTypography { FontFamily = ["Outfit", "Segoe UI", "sans-serif"] } },
    };
}
