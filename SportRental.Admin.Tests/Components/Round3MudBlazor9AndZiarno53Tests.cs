using System.Reflection;
using Bunit;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using MudBlazor;
using MudBlazor.Extensions;
using MudBlazor.Services;
using MudBlazor.Utilities;
using SportRental.Admin.Components.Dialogs;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Email;
using SportRental.Admin.Services.Customers;
using SportRental.Admin.Services.Rentals;
using SportRental.Admin.Services.UI;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Tenancy;
using SportRental.Shared.Branding;
using Xunit;
using Ziarno;

namespace SportRental.Admin.Tests.Components;

public sealed class Round3MudBlazor9AndZiarno53Tests : AsyncBunitContext
{
    public Round3MudBlazor9AndZiarno53Tests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddDataProtection();
        Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        Services.AddSingleton(Mock.Of<IDbContextFactory<ApplicationDbContext>>());
        Services.AddSingleton(Mock.Of<IRentalLifecycleService>());
        Services.AddSingleton(Mock.Of<ITenantProvider>());
        Services.AddSingleton(Mock.Of<IEmailSender>());
        Services.AddSingleton(Mock.Of<IReviewSurveyTokenService>());
        Services.AddSingleton(Mock.Of<SportRental.Admin.Services.Sms.ISmsSender>());
        Services.AddScoped<ReturnThanks>();
    }
    [Fact]
    public void Ziarno53_LoadedAssemblyMatchesD327Commit_AndSupportsModelTransportAttempts()
    {
        var infoVersion = typeof(IZiarno).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        infoVersion.Should().NotBeNullOrWhiteSpace();
        infoVersion.Should().StartWith("0.1.0-eduedu.55+96049e8",
            "SportRental must run on the audited Ziarno 0.1.0-eduedu.55 (D354) release");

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

    [Fact]
    public async Task ReturnEquipmentDialog_AutoDeductsDamageFromCollectedDeposit_AndPreservesManualRefundOverride()
    {
        var dialogProvider = Render<MudDialogProvider>();
        Render<MudPopoverProvider>();

        var rental = new Rental
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            DepositAmount = 200m,
            DepositPaidAtUtc = DateTime.UtcNow.AddDays(-1),
            PaymentStatus = "DepositPaid",
            Customer = new Customer { Id = Guid.NewGuid(), FullName = "Jan Testowy" },
            Items =
            [
                new RentalItem
                {
                    Id = Guid.NewGuid(),
                    Quantity = 1,
                    Product = new Product { Id = Guid.NewGuid(), Name = "Narty Atomic", Category = "Narty" }
                }
            ]
        };

        var parameters = new DialogParameters<ReturnEquipmentDialog>
        {
            { x => x.Rental, rental }
        };
        await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ReturnEquipmentDialog>("Przyjęcie zwrotu", parameters);

        var numericFields = dialogProvider.FindComponents<MudNumericField<decimal>>();
        numericFields.Should().HaveCount(2);
        var refundField = numericFields[0];
        var damageField = numericFields[1];

        refundField.Instance.GetState(x => x.Value).Should().Be(200m);

        // 1. Wpisanie szkody 60 zł automatycznie zmniejsza kwotę "Do zwrotu" z 200 zł na 140 zł
        await dialogProvider.InvokeAsync(() => damageField.Instance.ValueChanged.InvokeAsync(60m));
        numericFields = dialogProvider.FindComponents<MudNumericField<decimal>>();
        numericFields[0].Instance.GetState(x => x.Value).Should().Be(140m);

        // 2. Ręczna korekta "Do zwrotu" na 110 zł blokuje dalsze automatyczne nadpisywanie przy zmianie szkody
        await dialogProvider.InvokeAsync(() => numericFields[0].Instance.ValueChanged.InvokeAsync(110m));
        numericFields = dialogProvider.FindComponents<MudNumericField<decimal>>();
        await dialogProvider.InvokeAsync(() => numericFields[1].Instance.ValueChanged.InvokeAsync(80m));
        dialogProvider.FindComponents<MudNumericField<decimal>>()[0].Instance.GetState(x => x.Value).Should().Be(110m);
    }

    [Fact]
    public async Task CustomerEditDialog_BlocksNotesExceeding1024CharactersWithoutInvokingSave()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var dialogProvider = Render<MudDialogProvider>();

        var saveInvoked = false;
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            FullName = "Katarzyna DługaNotatka",
            Notes = new string('N', 1200)
        };

        var parameters = new DialogParameters<CustomerEditDialog>
        {
            { x => x.Customer, customer },
            { x => x.IsNew, true },
            { x => x.OnSaveAsync, value => { saveInvoked = true; return Task.FromResult<CustomerEditResult>(new CustomerSaved(value)); } }
        };

        await Services.GetRequiredService<IDialogService>()
            .ShowAsync<CustomerEditDialog>("Nowy klient", parameters);

        var saveBtn = dialogProvider.FindComponents<MudButton>()
            .First(b => b.Markup.Contains("Dodaj", StringComparison.Ordinal));
        await dialogProvider.InvokeAsync(() => saveBtn.Find("button").Click());

        saveInvoked.Should().BeFalse();
        dialogProvider.Markup.Should().Contain("1024");
    }

    [Fact]
    public async Task CustomerEditDialog_KeepsTheFormOpenOnRefusalAndClosesOnlyAfterCorrection()
    {
        var host = Render<MudDialogProvider>();
        var draft = new Customer { FullName = "Jan Testowy", Notes = "Wieczorny odbiór" };
        var calls = 0;
        var parameters = new DialogParameters<CustomerEditDialog>
        {
            { x => x.Customer, draft },
            { x => x.IsNew, true },
            { x => x.OnSaveAsync, customer =>
                {
                    calls++;
                    return calls == 1
                        ? Task.FromResult<CustomerEditResult>(new CustomerEditRefused("Sprawdź dane klienta."))
                        : Task.FromResult<CustomerEditResult>(new CustomerSaved(customer));
                }
            }
        };

        var dialog = await Services.GetRequiredService<IDialogService>()
            .ShowAsync<CustomerEditDialog>("Nowy klient", parameters);
        async Task Submit()
        {
            var save = host.FindComponents<MudButton>().Single(b => b.Markup.Contains("Dodaj", StringComparison.Ordinal));
            await host.InvokeAsync(() => save.Find("button").Click());
        }

        await Submit();
        host.WaitForAssertion(() => host.Find("[data-testid='customer-save-refusal']")
            .TextContent.Should().Contain("Sprawdź dane klienta."));
        dialog.Result.IsCompleted.Should().BeFalse();
        draft.FullName.Should().Be("Jan Testowy");
        draft.Notes.Should().Be("Wieczorny odbiór");
        draft.FullName = "Jan Poprawiony";
        await Submit();
        var result = await dialog.Result.WaitAsync(TimeSpan.FromSeconds(5));
        result!.Canceled.Should().BeFalse();
        result.Data.Should().BeSameAs(draft);
        calls.Should().Be(2);
    }
}
