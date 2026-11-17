using System.Reflection;
using FluentAssertions;
using MudBlazor.Utilities;
using SportRental.Admin.Components.Dialogs;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.UI;
using SportRental.Shared.Branding;
using Xunit;
using Ziarno;

namespace SportRental.Admin.Tests.Components;

public sealed class Round3MudBlazor9AndZiarno53Tests
{
    [Fact]
    public void Ziarno53_LoadedAssemblyMatchesD327Commit_AndSupportsModelTransportAttempts()
    {
        var infoVersion = typeof(IZiarno).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        infoVersion.Should().NotBeNullOrWhiteSpace();
        infoVersion.Should().StartWith("0.1.0-eduedu.53+335fc9c",
            "SportRental must run on the audited Ziarno 0.1.0-eduedu.53 (D327) release");

        var record = new LlmUsageRecord
        {
            Task = "chat.primary",
            Operation = "chat",
            Provider = "azure-openai",
            Model = "gpt-6.1-sol-eu",
            ProviderModelId = "gpt-6.1-sol-eu",
            Success = true,
            InputTokens = 120,
            OutputTokens = 45,
            TokenSource = UsageTokenSource.Provider,
            ModelTransportAttempts = 2,
            Duration = TimeSpan.FromMilliseconds(410),
            Timestamp = DateTimeOffset.UtcNow,
        };

        record.ModelTransportAttempts.Should().Be(2);
        var mapped = KombajnAiUsageBridge.Map(record);
        mapped.Operation.Should().Be("chat");
        mapped.RequestModel.Should().Be("gpt-6.1-sol-eu");
        mapped.InputTokens.Should().Be(120);
        mapped.OutputTokens.Should().Be(45);
    }

    [Fact]
    public void BrandColorPalette_SwatchesPassBrandColorNormalization_AndPickerAlphaIsHandledSafely()
    {
        BrandColorPalette.Swatches.Should().NotBeEmpty();
        foreach (var swatch in BrandColorPalette.Swatches)
        {
            var hex = swatch.ToString(MudColorOutputFormats.Hex);
            BrandColor.NormalizeHex(hex).Should().NotBeNull(
                $"every curated swatch ({hex}) must be a valid 6-digit #RRGGBB color");
        }

        BrandColorPalette.NormalizePickerText("  #2f3c7e  ").Should().Be("#2F3C7E");
        BrandColorPalette.NormalizePickerText("#c83645ff").Should().Be("#C83645");
        BrandColor.NormalizeHex(BrandColorPalette.NormalizePickerText("#c83645ff")).Should().Be("#C83645");

        // Semi-transparent 8-digit hex (#RRGGBBAA with AA != FF) must NOT be coerced to opaque — BrandColor rejects it fail-closed.
        var semiTransparent = BrandColorPalette.NormalizePickerText("#1B235080");
        BrandColor.NormalizeHex(semiTransparent).Should().BeNull();
        BrandColorPalette.NormalizePickerText("   ").Should().BeNull();
    }

    [Fact]
    public void BulkPriceDialog_CalculateAdjustedPrice_EnforcesMinimumCentsAndScalesAccurately()
    {
        BulkPriceDialog.CalculateAdjustedPrice(BulkPriceDialog.PriceMode.SetExact, 0m, 150m)
            .Should().Be(0.01m, "bulk price edits must never zero out daily rental prices");
        BulkPriceDialog.CalculateAdjustedPrice(BulkPriceDialog.PriceMode.SetExact, -25m, 150m)
            .Should().Be(0.01m);
        BulkPriceDialog.CalculateAdjustedPrice(BulkPriceDialog.PriceMode.SetExact, 129.99m, 150m)
            .Should().Be(129.99m);

        BulkPriceDialog.CalculateAdjustedPrice(BulkPriceDialog.PriceMode.PercentChange, 15m, 200m)
            .Should().Be(230.00m);
        BulkPriceDialog.CalculateAdjustedPrice(BulkPriceDialog.PriceMode.PercentChange, -25m, 120m)
            .Should().Be(90.00m);
        BulkPriceDialog.CalculateAdjustedPrice(BulkPriceDialog.PriceMode.PercentChange, -100m, 120m)
            .Should().Be(0.01m);

        BulkPriceDialog.CalculateAdjustedPrice(BulkPriceDialog.PriceMode.AbsoluteChange, -500m, 120m)
            .Should().Be(0.01m);
        BulkPriceDialog.CalculateAdjustedPrice(BulkPriceDialog.PriceMode.AbsoluteChange, 25.5m, 100m)
            .Should().Be(125.50m);
    }
}
