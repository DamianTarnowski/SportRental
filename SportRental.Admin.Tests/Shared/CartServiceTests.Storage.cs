using AwesomeAssertions;
using Microsoft.JSInterop;
using Moq;
using SportRental.Shared.Models;
using SportRental.Shared.Services;
using SportRental.Shared.Time;
using Xunit;

namespace SportRental.Admin.Tests.Shared;

public partial class CartServiceTests
{
    [Fact]
    public async Task CorruptCart_DoesNotBlockBookingOrReplaceStorageUntilAnIntentionalEdit()
    {
        foreach (var corrupt in new[] { "{", "null", """{"Items":null}""", """{"Items":[null]}""" })
        {
            var storage = CreateJsRuntimeMock();
            storage.Storage["sport-rental-cart"] = corrupt;
            var api = new Mock<IApiService>();
            await using var service = await CreateServiceAsync(storage, api.Object);
            service.GetCart().Items.Should().BeEmpty();
            storage.Storage["sport-rental-cart"].Should().Be(corrupt);
            var product = CreateProduct(Guid.NewGuid(), "Rower");

            Assert.True(await service.AddToCartAsync(product) is CartUpdated);
            await using var next = await CreateServiceAsync(storage, api.Object);
            next.GetCart().Items.Should().ContainSingle().Which.ProductId.Should().Be(product.Id);
            storage.ActiveTickets.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task DisabledOrFullStorage_KeepsTheLocalCartAndReportsTheFailureWithoutReloadingOldData()
    {
        foreach (var deniedAtConnect in new[] { true, false })
        {
            var storage = CreateJsRuntimeMock();
            storage.StorageDenied = deniedAtConnect;
            storage.WriteDenied = !deniedAtConnect;
            var api = new Mock<IApiService>();
            await using var service = await CreateServiceAsync(storage, api.Object);
            await service.EnsureLoadedAsync();

            Assert.True(await service.AddToCartAsync(CreateProduct(Guid.NewGuid(), "Kajak")) is CartNotPersisted);
            storage.Storage["sport-rental-cart"] = """{"Items":[]}""";
            await service.CartStorageChanged();
            await service.EnsureLoadedAsync();
            Assert.True(await service.AddToCartAsync(CreateProduct(Guid.NewGuid(), "Rower")) is CartNotPersisted);
            service.GetCart().Items.Select(i => i.ProductName).Should().Equal("Kajak", "Rower");
            storage.Connections.Should().Be(1);
            storage.Disconnections.Should().Be(deniedAtConnect ? 0 : 1);
            storage.ActiveTickets.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task ClosingTheCircuitDuringConnect_UnsubscribesTheLateObserverWithoutLoadingTheOldCart()
    {
        var storage = CreateJsRuntimeMock();
        storage.PendingConnect = new(TaskCreationOptions.RunContinuationsAsynchronously);
        storage.Disconnected = true;
        storage.Storage["sport-rental-cart"] = """{"Items":[{"ProductId":"d3840458-d274-4b9b-a5e4-6983b3bd6a23","ProductName":"Rower"}]}""";
        var api = new Mock<IApiService>();
        var service = new CartService(storage, api.Object);
        var loading = service.EnsureLoadedAsync();
        loading.IsCompleted.Should().BeFalse();
        await service.DisposeAsync();
        storage.PendingConnect.SetResult();
        await loading;
        await service.DisposeAsync();

        storage.Disconnections.Should().Be(1);
        service.GetCart().Items.Should().BeEmpty();
        api.Verify(a => a.GetCartProductsAsync(It.IsAny<Guid[]>()), Times.Never);
    }

    [Fact]
    public async Task BusyAndDisconnectedBrowser_ReportsFailedChangesAndNeverLeaksTheWriteTicket()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        await using var service = await CreateServiceAsync(storage, api.Object);
        foreach (var disconnected in new[] { false, true })
        {
            storage.LockBusy = !disconnected;
            storage.Disconnected = disconnected;
            Assert.True(await service.AddToCartAsync(CreateProduct(Guid.NewGuid(), "Rower")) is ReservationRefused);
            Assert.True(await service.ClearCartAsync() is ReservationRefused);
            Assert.True(await service.UpdateHoldExpirationsAsync([Guid.NewGuid()], DateTime.UtcNow, Guid.NewGuid()) is ReservationRefused);
            Assert.True(await service.CompleteCheckoutAsync(Guid.NewGuid()) is ReservationRefused);
            Assert.True(await service.ReleaseAllHoldsAsync() is ReservationRefused);
            await service.CartStorageChanged();
            storage.ActiveTickets.Should().BeEmpty();
            service.GetCart().Items.Should().BeEmpty();
        }
        api.Verify(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()), Times.Never);
        storage.SetItemCallCount.Should().Be(0);
    }

    [Fact]
    public async Task InterveningWrite_ReleasesOnlyTheUnpublishedHoldAndAdoptsTheOtherTabsCart()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var newId = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var pickup = PolishRentalTime.TodayLocal.AddDays(6).AddHours(10);
        var expires = DateTime.UtcNow.AddMinutes(10);
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync(new CreateHoldResponse { Id = newId, ExpiresAtUtc = expires });
        api.Setup(a => a.DeleteHoldAsync(newId, It.IsAny<string?>())).ReturnsAsync(true);
        var otherCart = new Cart();
        otherCart.AddItem(CreateProduct(Guid.NewGuid(), "Kask"));
        otherCart.Items[0].HoldId = otherId;
        otherCart.Items[0].HoldExpiresAtUtc = expires;
        await using var service = await CreateServiceAsync(storage, api.Object);
        storage.BeforeCommit = () => storage.Storage["sport-rental-cart"] = System.Text.Json.JsonSerializer.Serialize(otherCart);

        var result = await service.AddToCartAsync(CreateProduct(Guid.NewGuid(), "Rower"), 1, pickup, pickup.AddHours(3));

        Assert.True(result is ReservationRefused);
        service.GetCart().Items.Should().ContainSingle().Which.HoldId.Should().Be(otherId);
        api.Verify(a => a.DeleteHoldAsync(newId, It.IsAny<string?>()), Times.Once);
        api.Verify(a => a.DeleteHoldAsync(otherId, It.IsAny<string?>()), Times.Never);
        storage.Storage["sport-rental-cart"].Should().NotContain(newId.ToString());
        storage.ActiveTickets.Should().BeEmpty();
    }

    [Fact]
    public async Task ConflictAfterRebooking_DropsConsumedHoldWithoutOverwritingAnotherShopsBooking()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var oldId = Guid.NewGuid();
        var replacement = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        var reference = Guid.NewGuid();
        var pickup = PolishRentalTime.TodayLocal.AddDays(4).AddHours(10);
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync(new CreateHoldResponse { Id = oldId, ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10) });
        SetupRebooking(api, replacement);
        api.Setup(a => a.DeleteHoldAsync(replacement, It.IsAny<string?>())).ReturnsAsync(true);
        await using var service = await CreateServiceAsync(storage, api.Object);
        var bike = CreateProduct(Guid.NewGuid(), "Rower");
        await service.AddToCartAsync(bike, 1, pickup, pickup.AddHours(3));
        await service.UpdateHoldExpirationsAsync([oldId], DateTime.UtcNow.AddMinutes(25), reference);
        storage.BeforeCommit = () =>
        {
            var other = System.Text.Json.JsonSerializer.Deserialize<Cart>(storage.Storage["sport-rental-cart"]!)!;
            other.AddItem(CreateProduct(Guid.NewGuid(), "Kask"));
            other.Items[1].HoldId = otherId;
            other.Items[1].HoldExpiresAtUtc = DateTime.UtcNow.AddMinutes(9);
            storage.Storage["sport-rental-cart"] = System.Text.Json.JsonSerializer.Serialize(other);
        };

        Assert.True(await service.AdjustQuantityAsync(bike.Id, 1) is ReservationRefused);
        await using var reopened = await CreateServiceAsync(storage, api.Object);
        var cart = reopened.GetCart();
        cart.Items.Should().HaveCount(2);
        cart.Items[0].HoldId.Should().BeNull();
        cart.Items[0].PendingCheckout.Should().BeNull();
        cart.Items[0].Quantity.Should().Be(1);
        cart.Items[1].HoldId.Should().Be(otherId);
        api.Verify(a => a.DeleteHoldAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Once);
        api.Verify(a => a.DeleteHoldAsync(replacement, It.IsAny<string?>()), Times.Once);
        storage.ActiveTickets.Should().BeEmpty();
    }

    [Fact]
    public async Task ReleasingAHold_ClearsThePaymentMarkerAndKeepsTheUnreservedLineAfterAnOldReceipt()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var hold = Guid.NewGuid();
        var reference = Guid.NewGuid();
        var product = CreateProduct(Guid.NewGuid(), "Kajak");
        var pickup = PolishRentalTime.TodayLocal.AddDays(1).AddHours(11);
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync(new CreateHoldResponse { Id = hold, ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10) });
        api.Setup(a => a.DeleteHoldAsync(hold, It.IsAny<string?>())).ReturnsAsync(true);
        await using var service = await CreateServiceAsync(storage, api.Object);
        await service.AddToCartAsync(product, 1, pickup, pickup.AddHours(4));
        await service.UpdateHoldExpirationsAsync([hold], DateTime.UtcNow.AddMinutes(25), reference);
        Assert.True(await service.ReleaseHoldAsync(product.Id) is CartUpdated);
        await service.CompleteCheckoutAsync(reference);
        await using var reopened = await CreateServiceAsync(storage, api.Object);
        var item = reopened.GetCart().Items.Should().ContainSingle().Subject;
        item.HoldId.Should().BeNull();
        item.PendingCheckout.Should().BeNull();
        item.ProductId.Should().Be(product.Id);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task ReopenedCart_DropsOnlyEquipmentThatWasAlreadyPaid(bool paid, int left)
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var (service, product, id) = await HeldLineAsync(storage, api);
        var payment = Guid.NewGuid();
        await service.UpdateHoldExpirationsAsync([id], DateTime.UtcNow.AddMinutes(25), payment);
        await service.DisposeAsync();
        api.Setup(a => a.IsCheckoutPaidAsync(payment)).ReturnsAsync(paid);

        await using var reopened = await CreateServiceAsync(storage, api.Object);
        await reopened.SettlePaidAsync();

        reopened.GetCart().Items.Should().HaveCount(left);
        api.Verify(a => a.DeleteHoldAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Never);
        storage.ActiveTickets.Should().BeEmpty();
    }

    [Fact]
    public async Task PaidReceipt_WhenAnotherTabAddsEquipment_RemovesOnlyTheCompletedLinesOnTheNewSnapshot()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var (service, _, id) = await HeldLineAsync(storage, api);
        var order = Guid.NewGuid();
        await service.UpdateHoldExpirationsAsync([id], DateTime.UtcNow.AddMinutes(25), order);
        var other = CreateProduct(Guid.NewGuid(), "Deska");
        var otherId = Guid.NewGuid();
        storage.BeforeCommit = () => ChangeCart(storage.Storage, current =>
        {
            current.AddItem(other);
            current.Items[1].HoldId = otherId;
            current.Items[1].HoldExpiresAtUtc = DateTime.UtcNow.AddMinutes(9);
        });

        Assert.True(await service.CompleteCheckoutAsync(order) is CartUpdated);
        service.GetCart().Items.Should().ContainSingle().Which.ProductId.Should().Be(other.Id);
        await using var reloaded = await CreateServiceAsync(storage, api.Object);
        reloaded.GetCart().Items.Should().ContainSingle().Which.HoldId.Should().Be(otherId);
        api.Verify(a => a.DeleteHoldAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Never);
        storage.ActiveTickets.Should().BeEmpty();
        await service.DisposeAsync();
    }

    [Fact]
    public async Task LocallyExpiredLine_StillHonoursRefusalToReleaseAHoldOwnedByAPayment()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var (service, product, id) = await HeldLineAsync(storage, api);
        var reference = Guid.NewGuid();
        await service.UpdateHoldExpirationsAsync([id], DateTime.UtcNow.AddMinutes(-1), reference);
        api.Setup(a => a.DeleteHoldAsync(id, It.IsAny<string?>())).ReturnsAsync(false);
        api.SetupGet(a => a.LastHoldError).Returns("Ta pozycja jest w trakcie płatności.");

        var remove = await service.RemoveFromCartAsync(product.Id);

        Assert.True(remove is ReservationRefused);
        remove.Problem.Should().Contain("w trakcie płatności");
        service.GetCart().Items.Should().ContainSingle().Which.PendingCheckout.Should().Be(reference);
        api.Verify(a => a.DeleteHoldAsync(id, It.IsAny<string?>()), Times.Once);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task LosingRefreshAgainstAnotherTabsPayment_PreservesTheExtendedHoldInsteadOfClearingIt()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var (service, _, id) = await HeldLineAsync(storage, api);
        await service.UpdateHoldExpirationsAsync([id], DateTime.UtcNow.AddMinutes(-1));
        api.Setup(a => a.RefreshHoldAsync(id, It.IsAny<string>(), 10)).ReturnsAsync((CreateHoldResponse?)null);
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>())).ReturnsAsync((CreateHoldResponse?)null);
        var reference = Guid.NewGuid();
        var expires = DateTime.UtcNow.AddMinutes(30);
        storage.BeforeCommit = () => ChangeCart(storage.Storage, current =>
        {
            current.Items[0].HoldExpiresAtUtc = expires;
            current.Items[0].PendingCheckout = reference;
        });

        await service.RefreshHoldsIfNeededAsync();

        service.GetCart().Items.Single().HoldId.Should().Be(id);
        await using var next = await CreateServiceAsync(storage, api.Object);
        var preserved = next.GetCart().Items.Single();
        preserved.PendingCheckout.Should().Be(reference);
        preserved.HoldExpiresAtUtc.Should().Be(expires);
        preserved.HoldId.Should().Be(id);
        api.Verify(a => a.DeleteHoldAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Never);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task MissingCommitReply_ReconnectsWithoutASecondStockRequestWhetherOrNotTheCartWasSaved()
    {
        foreach (var alreadySaved in new[] { true, false })
        {
            var storage = CreateJsRuntimeMock();
            var api = new Mock<IApiService>();
            var id = Guid.NewGuid();
            var start = PolishRentalTime.TodayLocal.AddDays(1).AddHours(9);
            api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
                .ReturnsAsync(new CreateHoldResponse { Id = id, ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10) });
            await using var service = await CreateServiceAsync(storage, api.Object);
            storage.BeforeCommit = () =>
            {
                storage.Disconnected = true;
                if (!alreadySaved)
                    throw new JSDisconnectedException("Connection lost before write.");
            };

            var add = await service.AddToCartAsync(CreateProduct(Guid.NewGuid(), "Rower"), 1, start, start.AddDays(1));
            Assert.True(add is CartNotPersisted);
            storage.Storage.ContainsKey("sport-rental-cart").Should().Be(alreadySaved);
            storage.Disconnected = false;
            await service.CartStorageChanged();
            (await service.EnsureHoldsAsync()).Should().BeTrue();

            storage.SetItemCallCount.Should().Be(2); // session and exactly one cart write
            await using var reopened = await CreateServiceAsync(storage, api.Object);
            reopened.GetCart().Items.Single().HoldId.Should().Be(id);
            api.Verify(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()), Times.Once);
            api.Verify(a => a.DeleteHoldAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Never);
            storage.ActiveTickets.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task InterruptionDuringConflictRecovery_DoesNotResurrectTheDraftWhenAnotherTabClearedStorage()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var (service, product, _) = await HeldLineAsync(storage, api);
        var replacement = Guid.NewGuid();
        SetupRebooking(api, replacement);
        api.Setup(a => a.DeleteHoldAsync(replacement, It.IsAny<string?>())).ReturnsAsync(true);
        storage.BeforeCommit = () =>
        {
            storage.Storage.Remove("sport-rental-cart");
            storage.Disconnected = true;
        };

        Assert.True(await service.AdjustQuantityAsync(product.Id, 1) is ReservationRefused);
        service.GetCart().Items.Should().NotContain(i => i.HoldId == replacement);
        storage.Disconnected = false;
        await service.CartStorageChanged();
        service.GetCart().Items.Should().BeEmpty();
        api.Verify(a => a.DeleteHoldAsync(replacement, It.IsAny<string?>()), Times.Once);
        storage.Storage.Should().NotContainKey("sport-rental-cart");
        storage.ActiveTickets.Should().BeEmpty();
        await service.DisposeAsync();
    }

    [Fact]
    public async Task PartialClear_WithStorageDisabledPreservesTheReservationRefusal()
    {
        var storage = CreateJsRuntimeMock();
        storage.StorageDenied = true;
        var api = new Mock<IApiService>();
        await using var service = await CreateServiceAsync(storage, api.Object);
        var id = Guid.NewGuid();
        service.GetCart().AddItem(CreateProduct(Guid.NewGuid(), "Narty"));
        service.GetCart().Items[0].HoldId = id;
        service.GetCart().AddItem(CreateProduct(Guid.NewGuid(), "Kask"));
        api.Setup(a => a.DeleteHoldAsync(id, It.IsAny<string?>())).ReturnsAsync(false);
        api.SetupGet(a => a.LastHoldError).Returns("Trwa płatność.");

        Assert.True(await service.ClearCartAsync() is ReservationRefused { Message: "Trwa płatność." });
        service.GetCart().Items.Should().ContainSingle().Which.HoldId.Should().Be(id);
    }

    private static async Task<(CartService Service, ProductDto Product, Guid Id)> HeldLineAsync(
        InMemoryLocalStorageJsRuntime storage, Mock<IApiService> api)
    {
        var service = await CreateServiceAsync(storage, api.Object);
        var product = CreateProduct(Guid.NewGuid(), "Rower");
        var start = PolishRentalTime.TodayLocal.AddDays(2).AddHours(10);
        var id = Guid.NewGuid();
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync(new CreateHoldResponse { Id = id, ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10) });
        Assert.True(await service.AddToCartAsync(product, 1, start, start.AddHours(3)) is CartUpdated);
        return (service, product, id);
    }

    private static void ChangeCart(Dictionary<string, string?> storage, Action<Cart> edit)
    {
        var cart = System.Text.Json.JsonSerializer.Deserialize<Cart>(storage["sport-rental-cart"]!)!;
        edit(cart);
        storage["sport-rental-cart"] = System.Text.Json.JsonSerializer.Serialize(cart);
    }

    private static async ValueTask<T> SnapshotAsync<T>(string? raw, Task? pending)
    {
        if (pending is not null)
            await pending;
        return System.Text.Json.JsonSerializer.Deserialize<T>(System.Text.Json.JsonSerializer.Serialize(new { Raw = raw }))!;
    }

    private sealed class InMemoryLocalStorageJsRuntime : IJSRuntime
    {
        public IJSRuntime Object => this;
        public Dictionary<string, string?> Storage { get; } = new(StringComparer.Ordinal);
        public int SetItemCallCount { get; private set; }

#pragma warning disable BL0016
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => HandleStorageCall<TValue>(identifier, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => HandleStorageCall<TValue>(identifier, args);
#pragma warning restore BL0016

        public bool StorageDenied { get; set; }
        public bool WriteDenied { get; set; }
        public bool Disconnected { get; set; }
        public bool LockBusy { get; set; }
        public int Connections { get; private set; }
        public int Disconnections { get; private set; }
        public TaskCompletionSource? PendingConnect { get; set; }
        public Action? BeforeCommit { get; set; }

        public Dictionary<string, string?> ActiveTickets { get; } = [];

        private ValueTask<TValue> HandleStorageCall<TValue>(string identifier, object?[]? args)
        {
            switch (identifier)
            {
                case "srCart.connect":
                    Connections++;
                    return StorageDenied ? default : SnapshotAsync<TValue>(Storage.GetValueOrDefault("sport-rental-cart"), PendingConnect?.Task);
                case "srCart.disconnect":
                    Disconnections++;
                    if (Disconnected) throw new JSDisconnectedException("Tab closed.");
                    return default;
                case "srCart.begin":
                    ActiveTickets.Add((string)args![1]!, Storage.GetValueOrDefault("sport-rental-cart"));
                    if (Disconnected) throw new JSDisconnectedException("Tab closed.");
                    return LockBusy ? default : SnapshotAsync<TValue>(Storage.GetValueOrDefault("sport-rental-cart"), PendingConnect?.Task);
                case "srCart.release":
                    ActiveTickets.Remove((string)args![0]!);
                    if (Disconnected) throw new JSDisconnectedException("Tab closed.");
                    return default;
                case "srCart.commit":
                    if (WriteDenied) throw new JSException("Quota exceeded.");
                    var callback = BeforeCommit;
                    BeforeCommit = null;
                    callback?.Invoke();
                    if (!ActiveTickets.TryGetValue((string)args![0]!, out var previous) ||
                        previous != Storage.GetValueOrDefault("sport-rental-cart"))
                        return new ValueTask<TValue>((TValue)(object)false);
                    Storage["sport-rental-cart"] = args[1]?.ToString();
                    SetItemCallCount++;
                    if (Disconnected) throw new JSDisconnectedException("Reply missing.");
                    return new ValueTask<TValue>((TValue)(object)true);
            }

            if (Disconnected) throw new JSDisconnectedException("Tab closed.");
            if (StorageDenied) throw new JSException("Disabled.");
            if (string.Equals(identifier, "localStorage.getItem", StringComparison.Ordinal) &&
                args is { Length: >= 1 } &&
                args[0] is string getKey)
            {
                Storage.TryGetValue(getKey, out var val);
                return new ValueTask<TValue>((TValue)(object)val!);
            }

            if (string.Equals(identifier, "localStorage.setItem", StringComparison.Ordinal) &&
                args is { Length: >= 2 } &&
                args[0] is string setKey)
            {
                SetItemCallCount++;
                Storage[setKey] = args[1]?.ToString();
                return new ValueTask<TValue>(default(TValue)!);
            }

            if (string.Equals(identifier, "localStorage.removeItem", StringComparison.Ordinal) &&
                args is { Length: >= 1 } &&
                args[0] is string rmKey)
            {
                Storage.Remove(rmKey);
                return new ValueTask<TValue>(default(TValue)!);
            }

            return new ValueTask<TValue>(default(TValue)!);
        }
    }
}
