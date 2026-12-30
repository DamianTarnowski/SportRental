using Bunit;
using AwesomeAssertions;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using SportRental.Client.Components;
using SportRental.Shared.Models;

namespace SportRental.Client.Tests.Components;

public sealed class ProductDetailsDialogTests : AsyncBunitContext
{
    [Fact]
    public async Task AddButton_DelegatesProductToCatalogCallback()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        var product = new ProductDto
        {
            Id = Guid.NewGuid(),
            Name = "Narty testowe",
            DailyPrice = 100m,
            IsAvailable = true,
            AvailableQuantity = 1
        };
        ProductDto? selectedProduct = null;

        Render<MudPopoverProvider>();
        var dialogProvider = Render<MudDialogProvider>();
        var parameters = new DialogParameters
        {
            [nameof(ProductDetailsDialog.Product)] = product,
            [nameof(ProductDetailsDialog.AddToCart)] =
                EventCallback.Factory.Create<ProductDto>(this, value => selectedProduct = value)
        };

        await Services.GetRequiredService<IDialogService>()
            .ShowAsync<ProductDetailsDialog>("Szczegóły produktu", parameters);

        dialogProvider.WaitForElement("button");
        dialogProvider.FindAll("button")
            .Single(button => button.TextContent.Contains("Do koszyka", StringComparison.Ordinal))
            .Click();

        selectedProduct.Should().BeSameAs(product);
    }

    [Fact]
    public async Task Dialog_UsesPickupAddressWhenCityIsMissing()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        var product = new ProductDto
        {
            Name = "Narty testowe",
            TenantName = "Alpine Rent",
            PickupAddress = " ul. Górska 1 ",
            DailyPrice = 100m,
            IsAvailable = true,
            AvailableQuantity = 1
        };

        Render<MudPopoverProvider>();
        var dialogProvider = Render<MudDialogProvider>();
        await Services.GetRequiredService<IDialogService>().ShowAsync<ProductDetailsDialog>(
            "Szczegóły produktu",
            new DialogParameters { [nameof(ProductDetailsDialog.Product)] = product });

        dialogProvider.WaitForAssertion(() =>
        {
            dialogProvider.Find(".product-dialog-tenant").TextContent
                .Should().Contain("Odbiór: ul. Górska 1");
        });
    }

    [Fact]
    public async Task Dialog_ShowsPickupFallbackAndKnownImageFallbackSource()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        var product = new ProductDto
        {
            Name = "Narty testowe",
            ImageUrl = "https://cdn.example.test/item/w800.jpg",
            DailyPrice = 100m,
            IsAvailable = true,
            AvailableQuantity = 1
        };

        Render<MudPopoverProvider>();
        var dialogProvider = Render<MudDialogProvider>();
        await Services.GetRequiredService<IDialogService>().ShowAsync<ProductDetailsDialog>(
            "Szczegóły produktu",
            new DialogParameters { [nameof(ProductDetailsDialog.Product)] = product });

        dialogProvider.WaitForAssertion(() =>
        {
            dialogProvider.Find(".product-dialog-tenant").TextContent
                .Should().Contain("Odbiór: Adres odbioru do potwierdzenia");
            var image = dialogProvider.Find("img.product-dialog-image");
            image.GetAttribute("src").Should().Be(product.ImageUrl);
            image.GetAttribute("data-fallback-src").Should().Be(product.ImageUrl);
        });
    }

    [Fact]
    public async Task CancelButton_ClosesDialogViaMudDialogInstance()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        var product = new ProductDto
        {
            Name = "Rower górski",
            DailyPrice = 90m,
            IsAvailable = true,
            AvailableQuantity = 2
        };

        Render<MudPopoverProvider>();
        var dialogProvider = Render<MudDialogProvider>();
        var dialogRef = await Services.GetRequiredService<IDialogService>().ShowAsync<ProductDetailsDialog>(
            "Szczegóły produktu",
            new DialogParameters { [nameof(ProductDetailsDialog.Product)] = product });

        dialogProvider.WaitForElement("button");
        dialogProvider.FindAll("button")
            .Single(button => button.TextContent.Contains("Zamknij", StringComparison.Ordinal))
            .Click();

        var result = await dialogRef.Result;
        result.Should().NotBeNull();
        result!.Canceled.Should().BeTrue();
    }

    [Fact]
    public async Task AddButton_ClosesDialogWithOkResultViaMudDialogInstance()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        var product = new ProductDto
        {
            Id = Guid.NewGuid(),
            Name = "Deska SUP",
            DailyPrice = 80m,
            IsAvailable = true,
            AvailableQuantity = 3
        };

        Render<MudPopoverProvider>();
        var dialogProvider = Render<MudDialogProvider>();
        var dialogRef = await Services.GetRequiredService<IDialogService>().ShowAsync<ProductDetailsDialog>(
            "Szczegóły produktu",
            new DialogParameters { [nameof(ProductDetailsDialog.Product)] = product });

        dialogProvider.WaitForElement("button");
        dialogProvider.FindAll("button")
            .Single(button => button.TextContent.Contains("Do koszyka", StringComparison.Ordinal))
            .Click();

        var result = await dialogRef.Result;
        result.Should().NotBeNull();
        result!.Canceled.Should().BeFalse();
        result.Data.Should().Be(true);
    }
}
