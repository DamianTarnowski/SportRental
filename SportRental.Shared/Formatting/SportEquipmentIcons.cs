using MudBlazor.FontIcons.MaterialSymbols;

namespace SportRental.Shared.Formatting;

/// <summary>
/// Dopasowanie zaokrąglonych ikon sportowych Material Symbols 3 (self-hosted w pakiecie MudBlazor.FontIcons.MaterialSymbols)
/// na podstawie kategorii lub nazwy sprzętu.
/// </summary>
public static class SportEquipmentIcons
{
    public static string ForCategoryOrName(string? category, string? name = null)
    {
        var probe = $"{category} {name}".Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(probe))
            return Rounded.SportsAndOutdoors;

        if (probe.Contains("snowboard"))
            return Rounded.Snowboarding;
        if (probe.Contains("elektryczn") || probe.Contains("e-bike") || probe.Contains("ebike"))
            return Rounded.ElectricBike;
        if (probe.Contains("rower") || probe.Contains("mtb") || probe.Contains("gravel") || probe.Contains("szos"))
            return Rounded.PedalBike;
        if (probe.Contains("nart") || probe.Contains("skitur") || ContainsStandaloneToken(probe, "ski"))
            return Rounded.DownhillSkiing;
        if (probe.Contains("kajak") || probe.Contains("kanadyjk") || probe.Contains("ponton"))
            return Rounded.Kayaking;
        if (probe.Contains("kitesurf") || probe.Contains("windsurf"))
            return Rounded.Kitesurfing;
        if (probe.Contains("sup") || probe.Contains("surf") || probe.Contains("desk") && probe.Contains("wod"))
            return Rounded.Surfing;
        if (probe.Contains("żagl") || probe.Contains("jacht") || probe.Contains("łód"))
            return Rounded.Sailing;
        if (probe.Contains("łyżw") || probe.Contains("lodow"))
            return Rounded.IceSkating;
        if (probe.Contains("rolk") || probe.Contains("wrotk"))
            return Rounded.RollerSkating;
        if (probe.Contains("deskorolk") || probe.Contains("longboard"))
            return Rounded.Skateboarding;
        if (probe.Contains("tenis") || probe.Contains("badminton") || probe.Contains("padel") || probe.Contains("squash"))
            return Rounded.SportsTennis;
        if (probe.Contains("namiot") || probe.Contains("biwak") || probe.Contains("kemping") || probe.Contains("camping"))
            return Rounded.Camping;
        if (probe.Contains("trekking") || probe.Contains("gór") || probe.Contains("plecak") || probe.Contains("raki") || probe.Contains("via ferrata"))
            return Rounded.Hiking;
        if (probe.Contains("koszyk"))
            return Rounded.SportsBasketball;
        if (probe.Contains("piłk"))
            return Rounded.SportsFootball;

        return Rounded.SportsAndOutdoors;
    }

    public static string BarcodeScanner => Rounded.BarcodeScanner;

    private static bool ContainsStandaloneToken(string lowerText, string token)
    {
        var idx = 0;
        while ((idx = lowerText.IndexOf(token, idx, StringComparison.Ordinal)) >= 0)
        {
            var startOk = idx == 0 || !char.IsLetterOrDigit(lowerText[idx - 1]);
            var endIdx = idx + token.Length;
            var endOk = endIdx >= lowerText.Length || !char.IsLetterOrDigit(lowerText[endIdx]);
            if (startOk && endOk)
                return true;
            idx = endIdx;
        }
        return false;
    }
}
