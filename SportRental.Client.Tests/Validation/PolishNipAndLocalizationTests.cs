using System.ComponentModel.DataAnnotations;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.FontIcons.MaterialSymbols;
using MudBlazor.Services;
using SportRental.Shared.Formatting;
using SportRental.Shared.Localization;
using SportRental.Shared.Validation;

namespace SportRental.Client.Tests.Validation;

public sealed class PolishNipAndLocalizationTests
{
    [Fact]
    public void PolishNipValidator_AcceptsAndNormalizesValidNips_WithPrefixSpacesAndHyphens()
    {
        PolishNipValidator.TryNormalize(null, out var nullNormalized).Should().BeTrue();
        nullNormalized.Should().BeNull();

        PolishNipValidator.TryNormalize("   ", out var blankNormalized).Should().BeTrue();
        blankNormalized.Should().BeNull();
        PolishNipValidator.IsValid("   ").Should().BeFalse();

        PolishNipValidator.TryNormalize("526-104-08-28", out var nip1).Should().BeTrue();
        nip1.Should().Be("5261040828");
        PolishNipValidator.IsValid("526-104-08-28").Should().BeTrue();

        PolishNipValidator.TryNormalize("PL 525 234 40 78", out var nip2).Should().BeTrue();
        nip2.Should().Be("5252344078");

        PolishNipValidator.TryNormalize("pl5252674798", out var nip3).Should().BeTrue();
        nip3.Should().Be("5252674798");
    }

    [Fact]
    public void PolishNipValidator_RejectsInvalidChecksum_ModuloTen_IdenticalDigits_AndMalformedStrings()
    {
        // Nieprawidłowa cyfra kontrolna
        PolishNipValidator.TryNormalize("526-104-08-29", out _).Should().BeFalse();
        PolishNipValidator.IsValid("526-104-08-29").Should().BeFalse();

        // Suma ważona mod 11 == 10 (123456789x ma sumę 230 -> 230 % 11 == 10, nigdy nie jest poprawnym NIP)
        for (var lastDigit = 0; lastDigit <= 9; lastDigit++)
        {
            PolishNipValidator.TryNormalize($"123456789{lastDigit}", out _).Should().BeFalse();
        }

        // Dziesięć identycznych cyfr (w tym 0000000000 gdzie 0 % 11 == 0)
        PolishNipValidator.TryNormalize("0000000000", out _).Should().BeFalse();
        PolishNipValidator.TryNormalize("1111111111", out _).Should().BeFalse();

        // Za krótki / za długi / znaki nienumeryczne
        PolishNipValidator.TryNormalize("526104082", out _).Should().BeFalse();
        PolishNipValidator.TryNormalize("52610408280", out _).Should().BeFalse();
        PolishNipValidator.TryNormalize("526104082A", out _).Should().BeFalse();

        // Atrybut DataAnnotations [ValidPolishNip]
        var attr = new ValidPolishNipAttribute();
        attr.GetValidationResult(null, new ValidationContext(new object())).Should().Be(ValidationResult.Success);
        attr.GetValidationResult("PL 526-104-08-28", new ValidationContext(new object())).Should().Be(ValidationResult.Success);

        var invalidResult = attr.GetValidationResult("1234567890", new ValidationContext(new object()) { MemberName = "Nip" });
        invalidResult.Should().NotBeNull();
        invalidResult!.ErrorMessage.Should().Contain("NIP");
        invalidResult.MemberNames.Should().Contain("Nip");
    }

    [Fact]
    public void PolishMudLocalizer_TranslatesCoreTableDataGridAndDialogKeys_WithoutResourceNotFound()
    {
        var services = new ServiceCollection();
        services.AddMudServices();
        services.AddPolishMudLocalization();

        using var provider = services.BuildServiceProvider();
        var localizer = provider.GetRequiredService<MudLocalizer>();
        localizer.Should().BeOfType<PolishMudLocalizer>();

        var rowsPerPage = localizer["MudTablePager_RowsPerPage"];
        rowsPerPage.ResourceNotFound.Should().BeFalse();
        rowsPerPage.Value.Should().Be("Wierszy na stronę:");

        var infoFormat = localizer["MudTablePager_InfoFormat"];
        infoFormat.ResourceNotFound.Should().BeFalse();
        infoFormat.Value.Should().Contain("z");

        var noRecords = localizer["MudDataGrid_NoRecords"];
        noRecords.ResourceNotFound.Should().BeFalse();
        noRecords.Value.Should().Be("Brak pasujących rekordów");

        var dialogClose = localizer["MudDialog_Close"];
        dialogClose.ResourceNotFound.Should().BeFalse();
        dialogClose.Value.Should().Be("Zamknij okno");

        var formatted = localizer["MudBaseDatePicker_PrevMonth", "listopad 2026"];
        formatted.ResourceNotFound.Should().BeFalse();
        formatted.Value.Should().Be("Poprzedni miesiąc (listopad 2026)");

        var unknown = localizer["NonExistent_Custom_Key"];
        unknown.ResourceNotFound.Should().BeTrue();
        unknown.Value.Should().Be("NonExistent_Custom_Key");
    }

    [Fact]
    public void SportEquipmentIcons_MapsPolishSportCategoriesAndNames_ToMaterialSymbolsRounded()
    {
        SportEquipmentIcons.ForCategoryOrName("Narty zjazdowe").Should().Be(Rounded.DownhillSkiing);
        SportEquipmentIcons.ForCategoryOrName("Snowboard").Should().Be(Rounded.Snowboarding);
        SportEquipmentIcons.ForCategoryOrName("Rowery elektryczne", "Trek Rail e-bike").Should().Be(Rounded.ElectricBike);
        SportEquipmentIcons.ForCategoryOrName("Rowery górskie").Should().Be(Rounded.PedalBike);
        SportEquipmentIcons.ForCategoryOrName("Kajaki i kanadyjki").Should().Be(Rounded.Kayaking);
        SportEquipmentIcons.ForCategoryOrName("Deski SUP").Should().Be(Rounded.Surfing);
        SportEquipmentIcons.ForCategoryOrName("Rolki rekreacyjne").Should().Be(Rounded.RollerSkating);
        SportEquipmentIcons.ForCategoryOrName(null, null).Should().Be(Rounded.SportsAndOutdoors);
        SportEquipmentIcons.BarcodeScanner.Should().Be(Rounded.BarcodeScanner);
    }
}
