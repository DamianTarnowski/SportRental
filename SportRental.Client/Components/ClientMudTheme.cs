using MudBlazor;

namespace SportRental.Client.Components;

public static class ClientMudTheme
{
    // RentSpot Coral Energy v2 — WCAG AA contrast-verified palette for MudBlazor controls.
    public static readonly MudTheme Default = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#C83645",
            PrimaryDarken = "#9F252E",
            PrimaryLighten = "#E04850",
            PrimaryContrastText = "#FFFFFF",
            Secondary = "#2F3C7E",
            SecondaryContrastText = "#FFFFFF",
            Tertiary = "#F9E795",
            AppbarBackground = "#1B2350",
            Background = "#F4F6FA",
            Surface = "#FFFFFF",
            Success = "#047857",
            SuccessContrastText = "#FFFFFF",
            Error = "#DC2626",
            ErrorContrastText = "#FFFFFF",
            Warning = "#B45309",
            WarningContrastText = "#FFFFFF",
            Info = "#1D4ED8",
            InfoContrastText = "#FFFFFF",
            TextPrimary = "#1C2438",
            TextSecondary = "#475569",
            ActionDefault = "#475569",
            LinesDefault = "#DDE2EC",
        },
        PaletteDark = new PaletteDark
        {
            Primary = "#E04850",
            PrimaryDarken = "#C83645",
            PrimaryLighten = "#FF7A80",
            PrimaryContrastText = "#FFFFFF",
            Secondary = "#4F63B6",
            SecondaryContrastText = "#FFFFFF",
            AppbarBackground = "#0F1530",
            Background = "#0D111C",
            Surface = "#141927",
            Success = "#059669",
            SuccessContrastText = "#FFFFFF",
            Error = "#DC2626",
            ErrorContrastText = "#FFFFFF",
            Warning = "#D97706",
            WarningContrastText = "#FFFFFF",
            Info = "#2563EB",
            InfoContrastText = "#FFFFFF",
            TextPrimary = "#F1F5F9",
            TextSecondary = "#94A3B8",
            ActionDefault = "#94A3B8",
            LinesDefault = "rgba(255,255,255,0.12)",
        },
    };
}
