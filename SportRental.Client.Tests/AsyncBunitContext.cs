using Microsoft.Extensions.DependencyInjection;
using SportRental.Client.Services;
using SportRental.Shared.Models;
using SportRental.Shared.Services;

namespace Bunit;

public abstract class AsyncBunitContext : BunitContext, Xunit.IAsyncLifetime
{
    protected AsyncBunitContext()
    {
        Services.AddSingleton<IGoodsApi>(new NothingForSale());
        Services.AddSingleton<IGoodsCart>(new EmptyGoodsCart());
        Services.AddScoped<ScreenHint>();
    }

    public virtual Task InitializeAsync() => Task.CompletedTask;

    Task Xunit.IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();

    /// <summary>Domyślnie wypożyczalnie niczego nie sprzedają. Test zakupów rejestruje własną ofertę.</summary>
    private sealed class NothingForSale : IGoodsApi
    {
        public Task<SaleProductPage> ReadAsync(Guid? tenantId, IReadOnlyCollection<Guid>? ids, string? search, int take, CancellationToken ct) =>
            Task.FromResult(new SaleProductPage([], 0));
        public Task<CheckoutStartResult> StartCheckoutAsync(CreateGoodsCheckoutRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<PurchaseDto>> ReadPurchasesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PurchaseDto>>([]);
    }

    private sealed class EmptyGoodsCart : IGoodsCart
    {
        public event Action? Changed { add { } remove { } }
        public IReadOnlyList<GoodsLine> Lines => [];
        public Guid PurchaseId { get; } = Guid.NewGuid();
        public Task LoadAsync() => Task.CompletedTask;
        public Task<string?> AddAsync(SaleProductDto product, int quantity) => throw new NotSupportedException();
        public Task SetQuantityAsync(Guid productId, int quantity) => throw new NotSupportedException();
        public Task<bool> RefreshAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<bool> StartPaymentAsync(Guid? payment) => Task.FromResult(true);
        public Task CompletePaymentAsync(Guid payment) => Task.CompletedTask;
        public Task RenewAsync() => Task.CompletedTask;
    }
}
