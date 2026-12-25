using FluentAssertions;
using Microsoft.JSInterop;
using Moq;
using SportRental.Shared.Models;
using SportRental.Shared.Services;
using SportRental.Shared.Time;
using Xunit;

namespace SportRental.Admin.Tests.Shared;

public class CartServiceTests
{
    [Fact]
    public async Task RefusedEdits_LeaveAllConfirmedTermsAndStoredHoldsIntact()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync(() => new CreateHoldResponse { Id = Guid.NewGuid(), ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10) });
        api.Setup(a => a.RebookHoldsAsync(It.IsAny<RebookHoldsRequest>()))
            .ReturnsAsync((RebookingResult)new ReservationRefused("Brak wolnych sztuk."));
        var service = await CreateServiceAsync(storage.Object, api.Object);
        var tenant = Guid.NewGuid();
        var skis = CreateProduct(tenant, "Narty");
        var helmet = CreateProduct(tenant, "Kask");
        var start = PolishRentalTime.TodayLocal.AddDays(5).AddHours(9);
        var end = start.AddDays(1);
        await service.AddToCartAsync(skis, 1, start, end);
        await service.AddToCartAsync(helmet, 1, start, end);
        var persisted = storage.Storage["sport-rental-cart"];
        var ids = service.GetCart().Items.Select(i => i.HoldId).ToArray();
        var updates = 0;
        service.CartChanged += (_, _) => updates++;

        var add = await service.AddToCartAsync(skis, 1, start, end);
        var quantity = await service.UpdateQuantityAsync(helmet.Id, 4);
        var dates = await service.UpdateTenantRentalTermsAsync(tenant, start.AddDays(1), end.AddDays(1), RentalTypeDto.Daily, null);

        foreach (var result in new[] { add, quantity, dates })
            Assert.True(result is ReservationRefused { Message: "Brak wolnych sztuk." });
        api.Verify(a => a.RebookHoldsAsync(It.Is<RebookHoldsRequest>(r => r.Items.Length == 2)), Times.Once);
        api.Verify(a => a.DeleteHoldAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Never);
        api.Verify(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()), Times.Exactly(2));
        updates.Should().Be(0);
        service.GetCart().Items.Select(i => i.HoldId).Should().Equal(ids);
        service.GetCart().Items.Should().OnlyContain(i => i.StartDate == start && i.EndDate == end && i.Quantity == 1);
        storage.Storage["sport-rental-cart"].Should().Be(persisted);
    }

    [Fact]
    public async Task Rebooking_PublishesBothReplacementsTogetherAfterSuccessfulResponse()
    {
        var storage = CreateJsRuntimeMock();
        var pending = new TaskCompletionSource<RebookingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new Mock<IApiService>();
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync(() => new CreateHoldResponse { Id = Guid.NewGuid(), ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10) });
        api.Setup(a => a.RebookHoldsAsync(It.IsAny<RebookHoldsRequest>())).Returns(pending.Task);
        var service = await CreateServiceAsync(storage.Object, api.Object);
        var tenant = Guid.NewGuid();
        var skis = CreateProduct(tenant, "Narty");
        var helmet = CreateProduct(tenant, "Kask");
        var start = PolishRentalTime.TodayLocal.AddDays(5).AddHours(9);
        var end = start.AddDays(1);
        await service.AddToCartAsync(skis, 1, start, end);
        await service.AddToCartAsync(helmet, 1, start, end);
        var revisions = new List<string?>();
        service.CartChanged += (_, _) => revisions.Add(storage.Storage["sport-rental-cart"]);
        var change = service.UpdateTenantRentalTermsAsync(tenant, start, start.AddHours(3), RentalTypeDto.Hourly, 3);
        service.GetCart().Items.Should().OnlyContain(i => i.EndDate == end && i.RentalType == RentalTypeDto.Daily);
        revisions.Should().BeEmpty();

        var skiHold = Guid.NewGuid();
        var helmetHold = Guid.NewGuid();
        pending.SetResult(new RebookedHolds(DateTime.UtcNow.AddMinutes(10),
            [new(helmet.Id, helmetHold), new(skis.Id, skiHold)]));
        var outcome = await change;

        Assert.True(outcome is CartUpdated);
        var confirmed = System.Text.Json.JsonSerializer.Deserialize<Cart>(revisions.Should().ContainSingle().Subject!)!;
        confirmed.Items.Should().OnlyContain(i => i.RentalType == RentalTypeDto.Hourly &&
            i.HoursRented == 3 && i.StartDate == start && i.EndDate == start.AddHours(3));
        confirmed.Items.Single(i => i.ProductId == skis.Id).HoldId.Should().Be(skiHold);
        confirmed.Items.Single(i => i.ProductId == helmet.Id).HoldId.Should().Be(helmetHold);
        confirmed.TotalAmount.Should().Be(150m);
    }

    [Fact]
    public async Task HourlyBooking_OnlyPublishesTheCompleteHeldRateToStorageAndSubscribers()
    {
        var js = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var pending = new TaskCompletionSource<CreateHoldResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>())).Returns(pending.Task);
        var service = await CreateServiceAsync(js.Object, api.Object);
        var product = CreateProduct(Guid.NewGuid(), "Narty");
        var pickup = PolishRentalTime.TodayLocal.AddDays(2).AddHours(9);
        var period = RentalPeriod.ByHours(pickup, 3) is RentalPeriod value ? value : throw new InvalidOperationException();
        var events = new List<string?>();
        service.CartChanged += (_, _) => events.Add(js.Storage.GetValueOrDefault("sport-rental-cart"));

        var booking = service.AddHourlyToCartAsync(product, period);
        events.Should().BeEmpty();
        service.GetCart().Items.Should().BeEmpty();
        js.Storage.Should().NotContainKey("sport-rental-cart");
        var hold = new CreateHoldResponse { Id = Guid.NewGuid(), ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10) };
        pending.SetResult(hold);
        await booking;

        var persisted = System.Text.Json.JsonSerializer.Deserialize<Cart>(events.Should().ContainSingle().Subject!);
        var item = persisted!.Items.Should().ContainSingle().Subject;
        item.RentalType.Should().Be(RentalTypeDto.Hourly);
        item.HoursRented.Should().Be(3);
        item.EndDate.Should().Be(pickup.AddHours(3));
        item.TotalPrice.Should().Be(75m);
        item.HoldId.Should().Be(hold.Id);
        var nextPage = await CreateServiceAsync(js.Object, api.Object);
        nextPage.GetCart().Items.Single().Should().BeEquivalentTo(item);
        api.Verify(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()), Times.Once);
    }

    [Fact]
    public async Task PendingHold_ConcurrentEnsureAndRefreshDoNotDuplicateOrOverwriteReservation()
    {
        var js = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var pending = new TaskCompletionSource<CreateHoldResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>())).Returns(pending.Task);
        var service = await CreateServiceAsync(js.Object, api.Object);
        var product = CreateProduct(Guid.NewGuid(), "Kajak");
        var pickup = PolishRentalTime.TodayLocal.AddDays(2).AddHours(9);
        var changes = 0;
        service.CartChanged += (_, _) => changes++;

        var add = service.AddToCartAsync(product, 1, pickup, pickup.AddDays(1));
        var ensure = service.EnsureHoldsAsync();
        var refresh = service.RefreshHoldsIfNeededAsync();
        var hold = new CreateHoldResponse { Id = Guid.NewGuid(), ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10) };
        pending.SetResult(hold);
        await Task.WhenAll(add, ensure, refresh).WaitAsync(TimeSpan.FromSeconds(5));

        (await ensure).Should().BeTrue();
        changes.Should().Be(1);
        service.GetCart().Items.Single().HoldId.Should().Be(hold.Id);
        api.Verify(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()), Times.Once);
        var before = js.SetItemCallCount;
        await service.RefreshHoldsIfNeededAsync();
        js.SetItemCallCount.Should().Be(before);
        changes.Should().Be(1);
    }

    [Fact]
    public async Task Refresh_TransportFailureKeepsUnexpiredHoldInsteadOfBookingAgainstIt()
    {
        var js = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var hold = new CreateHoldResponse { Id = Guid.NewGuid(), ExpiresAtUtc = DateTime.UtcNow.AddMinutes(1) };
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>())).ReturnsAsync(hold);
        api.Setup(a => a.RefreshHoldAsync(hold.Id, It.IsAny<string>(), 10)).ReturnsAsync((CreateHoldResponse?)null);
        var service = await CreateServiceAsync(js.Object, api.Object);
        var pickup = PolishRentalTime.TodayLocal.AddDays(2).AddHours(9);
        await service.AddToCartAsync(CreateProduct(Guid.NewGuid(), "Rower"), 1, pickup, pickup.AddDays(1));

        await service.RefreshHoldsIfNeededAsync();

        api.Verify(a => a.RefreshHoldAsync(hold.Id, It.IsAny<string>(), 10), Times.Once);
        api.Verify(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()), Times.Once);
        var item = service.GetCart().Items.Single();
        item.HoldId.Should().Be(hold.Id);
        item.HoldExpiresAtUtc.Should().Be(hold.ExpiresAtUtc);
    }

    [Fact]
    public async Task AddToCartAsync_WithDates_SetsDatesSecuresHoldAndStoresImage()
    {
        // Arrange
        var js = CreateJsRuntimeMock();
        var captureRequests = new List<CreateHoldRequest>();
        var api = new Mock<IApiService>();
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync((CreateHoldRequest req) =>
            {
                captureRequests.Add(req);
                return new CreateHoldResponse
                {
                    Id = Guid.NewGuid(),
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
                };
            });
        api.Setup(a => a.DeleteHoldAsync(It.IsAny<Guid>(), It.IsAny<string?>())).ReturnsAsync(true);
        api.Setup(a => a.GetProductsAsync(It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(new List<ProductDto>());

        var service = await CreateServiceAsync(js.Object, api.Object);
        var start = PolishRentalTime.TodayLocal.AddDays(2);
        var end = start.AddDays(3);
        var product = new ProductDto
        {
            Id = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            TenantName = "Bike Point",
            PickupAddress = "ul. Wiślna 7",
            City = "Kraków",
            Name = "Mountain Bike",
            FullImageUrl = "https://cdn/img/bike.jpg",
            DailyPrice = 120m,
            AvailableQuantity = 5,
            IsAvailable = true
        };

        // Act
        await service.AddToCartAsync(product, 1, start, end);
        var holdSuccess = await service.EnsureHoldsAsync();

        // Assert
        holdSuccess.Should().BeTrue();
        captureRequests.Should().ContainSingle();
        captureRequests[0].ProductId.Should().Be(product.Id);
        captureRequests[0].StartDateUtc.Should().Be(PolishRentalTime.ToUtc(start));
        captureRequests[0].EndDateUtc.Should().Be(PolishRentalTime.ToUtc(end));

        var cartItem = service.GetCart().Items.Should().ContainSingle().Subject;
        cartItem.StartDate.Should().Be(start);
        cartItem.EndDate.Should().Be(end);
        cartItem.ProductImageUrl.Should().Be(product.FullImageUrl);
        cartItem.TenantId.Should().Be(product.TenantId);
        cartItem.TenantName.Should().Be(product.TenantName);
        cartItem.PickupAddress.Should().Be(product.PickupAddress);
        cartItem.PickupCity.Should().Be(product.City);
        cartItem.HoldId.Should().NotBeNull();
    }

    [Fact]
    public async Task UpdateDatesAsync_ReleasesPreviousHoldAndCreatesNewOne()
    {
        // Arrange
        var js = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();

        var replacement = Guid.NewGuid();
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync(new CreateHoldResponse { Id = Guid.NewGuid(), ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5) });
        SetupRebooking(api, replacement);

        var service = await CreateServiceAsync(js.Object, api.Object);
        var product = new ProductDto
        {
            Id = Guid.NewGuid(),
            Name = "SUP Board",
            DailyPrice = 90m,
            IsAvailable = true,
            AvailableQuantity = 3
        };

        await service.AddToCartAsync(
            product,
            1,
            PolishRentalTime.TodayLocal.AddDays(1).AddHours(10),
            PolishRentalTime.TodayLocal.AddDays(3).AddHours(10));
        await service.EnsureHoldsAsync();
        var item = service.GetCart().Items.Single();
        var initialHold = item.HoldId;
        initialHold.Should().NotBeNull();

        // Act
        var newStart = PolishRentalTime.TodayLocal.AddDays(5).AddHours(10);
        var newEnd = newStart.AddDays(2);
        await service.UpdateDatesAsync(product.Id, newStart, newEnd);

        // Assert
        api.Verify(a => a.DeleteHoldAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Never);
        api.Verify(a => a.RebookHoldsAsync(It.Is<RebookHoldsRequest>(r =>
            r.Items.Length == 1 && r.Items[0].PreviousHoldId == initialHold &&
            r.StartDateUtc == PolishRentalTime.ToUtc(newStart) && r.EndDateUtc == PolishRentalTime.ToUtc(newEnd))), Times.Once);
        item.HoldId.Should().Be(replacement);
        item.StartDate.Should().Be(newStart);
        item.EndDate.Should().Be(newEnd);
        item.HoldId.Should().NotBeNull();
        item.HoldId!.Value.Should().NotBe(initialHold!.Value);
    }

    [Fact]
    public async Task UpdateQuantityAsync_ReleasesPreviousHoldAndCreatesReplacementWithNewQuantity()
    {
        var js = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var firstHoldId = Guid.NewGuid();
        var replacementHoldId = Guid.NewGuid();
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync(new CreateHoldResponse { Id = firstHoldId, ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10) });
        SetupRebooking(api, replacementHoldId);

        var service = await CreateServiceAsync(js.Object, api.Object);
        var product = new ProductDto
        {
            Id = Guid.NewGuid(),
            Name = "Rower",
            DailyPrice = 100m,
            IsAvailable = true,
            AvailableQuantity = 5
        };
        var start = PolishRentalTime.TodayLocal.AddDays(1).AddHours(10);
        var end = start.AddDays(2);
        await service.AddToCartAsync(product, 1, start, end);

        await service.UpdateQuantityAsync(product.Id, 3);

        api.Verify(a => a.DeleteHoldAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Never);
        api.Verify(a => a.CreateHoldAsync(It.Is<CreateHoldRequest>(r => r.Quantity == 1)), Times.Once);
        api.Verify(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()), Times.Once);
        api.Verify(a => a.RebookHoldsAsync(It.Is<RebookHoldsRequest>(r => r.Items.Length == 1 &&
            r.Items[0].ProductId == product.Id && r.Items[0].PreviousHoldId == firstHoldId &&
            r.Items[0].Quantity == 3)), Times.Once);
        var item = service.GetCart().Items.Should().ContainSingle().Subject;
        item.Quantity.Should().Be(3);
        item.HoldId.Should().Be(replacementHoldId);
    }

    [Fact]
    public async Task TenantRentalTerms_AreSharedInsideShopButIndependentBetweenShops()
    {
        var js = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync(() => new CreateHoldResponse
            {
                Id = Guid.NewGuid(),
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
            });
        api.Setup(a => a.DeleteHoldAsync(It.IsAny<Guid>(), It.IsAny<string?>()))
            .ReturnsAsync(true);

        var service = await CreateServiceAsync(js.Object, api.Object);
        SetupRebooking(api);
        var firstTenantId = Guid.NewGuid();
        var secondTenantId = Guid.NewGuid();
        var firstStart = PolishRentalTime.TodayLocal.AddDays(2).AddHours(9);
        var firstEnd = firstStart.AddDays(2);
        var differentRequestedStart = firstStart.AddDays(8);
        var secondTenantStart = firstStart.AddDays(4);

        await service.AddToCartAsync(CreateProduct(firstTenantId, "Narty"), 1, firstStart, firstEnd);
        await service.AddToCartAsync(
            CreateProduct(firstTenantId, "Kask"),
            1,
            differentRequestedStart,
            differentRequestedStart.AddDays(1));
        await service.AddToCartAsync(
            CreateProduct(secondTenantId, "Rower"),
            1,
            secondTenantStart,
            secondTenantStart.AddDays(1));

        var firstTenantItems = service.GetCart().Items
            .Where(item => item.TenantId == firstTenantId)
            .ToList();
        firstTenantItems.Should().HaveCount(2);
        firstTenantItems.Should().OnlyContain(item =>
            item.StartDate == firstStart && item.EndDate == firstEnd);

        var hourlyStart = firstStart.AddDays(1);
        await service.UpdateTenantRentalTermsAsync(
            firstTenantId,
            hourlyStart,
            hourlyStart.AddHours(4),
            RentalTypeDto.Hourly,
            4);

        firstTenantItems.Should().OnlyContain(item =>
            item.StartDate == hourlyStart &&
            item.EndDate == hourlyStart.AddHours(4) &&
            item.RentalType == RentalTypeDto.Hourly &&
            item.HoursRented == 4 &&
            item.HoldId.HasValue);
        var secondTenantItem = service.GetCart().Items.Single(item => item.TenantId == secondTenantId);
        secondTenantItem.StartDate.Should().Be(secondTenantStart);
        secondTenantItem.RentalType.Should().Be(RentalTypeDto.Daily);
    }

    [Fact]
    public async Task AddToCartAsync_SecondProductInTenantInheritsCompleteCanonicalTerms()
    {
        var js = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync(() => new CreateHoldResponse
            {
                Id = Guid.NewGuid(),
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
            });
        api.Setup(a => a.DeleteHoldAsync(It.IsAny<Guid>(), It.IsAny<string?>()))
            .ReturnsAsync(true);

        var service = await CreateServiceAsync(js.Object, api.Object);
        var tenantId = Guid.NewGuid();
        SetupRebooking(api);
        var canonicalStart = PolishRentalTime.TodayLocal.AddDays(2).AddHours(10);
        var canonicalEnd = canonicalStart.AddHours(4);
        var firstProduct = CreateProduct(tenantId, "Narty");
        var secondProduct = CreateProduct(tenantId, "Kask");

        await service.AddToCartAsync(firstProduct, 1, canonicalStart, canonicalEnd);
        await service.UpdateTenantRentalTermsAsync(
            tenantId,
            canonicalStart,
            canonicalEnd,
            RentalTypeDto.Hourly,
            4);

        var unrelatedRequestedStart = canonicalStart.AddDays(7);
        await service.AddToCartAsync(
            secondProduct,
            1,
            unrelatedRequestedStart,
            unrelatedRequestedStart.AddDays(2));

        service.GetCart().Items
            .Where(item => item.TenantId == tenantId)
            .Should().HaveCount(2).And.OnlyContain(item =>
                item.StartDate == canonicalStart &&
                item.EndDate == canonicalEnd &&
                item.RentalType == RentalTypeDto.Hourly &&
                item.HoursRented == 4);
    }

    [Fact]
    public async Task RefreshHoldsIfNeededAsync_UsesRefreshEndpointAndKeepsHoldSession()
    {
        var js = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var holdId = Guid.NewGuid();
        string? createdWithSession = null;
        string? refreshedWithSession = null;
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync((CreateHoldRequest request) =>
            {
                createdWithSession = request.SessionId;
                return new CreateHoldResponse
                {
                    Id = holdId,
                    ExpiresAtUtc = DateTime.UtcNow.AddSeconds(30)
                };
            });
        api.Setup(a => a.RefreshHoldAsync(holdId, It.IsAny<string>(), 10))
            .ReturnsAsync((Guid _, string sessionId, int _) =>
            {
                refreshedWithSession = sessionId;
                return new CreateHoldResponse
                {
                    Id = holdId,
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
                };
            });

        var service = await CreateServiceAsync(js.Object, api.Object);
        var product = new ProductDto
        {
            Id = Guid.NewGuid(),
            Name = "Kajak",
            DailyPrice = 80m,
            IsAvailable = true,
            AvailableQuantity = 2
        };
        await service.AddToCartAsync(
            product,
            1,
            PolishRentalTime.TodayLocal.AddDays(1).AddHours(10),
            PolishRentalTime.TodayLocal.AddDays(2).AddHours(10));

        await service.RefreshHoldsIfNeededAsync(TimeSpan.FromMinutes(2));

        api.Verify(a => a.RefreshHoldAsync(holdId, It.IsAny<string>(), 10), Times.Once);
        api.Verify(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()), Times.Once);
        createdWithSession.Should().NotBeNullOrWhiteSpace();
        refreshedWithSession.Should().Be(createdWithSession);
        var item = service.GetCart().Items.Should().ContainSingle().Subject;
        item.HoldId.Should().Be(holdId);
        item.HoldExpiresAtUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(9));
    }

    [Fact]
    public async Task UpdateHoldExpirationsAsync_PersistsStripeExtensionAndKeepsExistingHold()
    {
        var js = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var holdId = Guid.NewGuid();
        api.Setup(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()))
            .ReturnsAsync(new CreateHoldResponse
            {
                Id = holdId,
                ExpiresAtUtc = DateTime.UtcNow.AddSeconds(30)
            });

        var service = await CreateServiceAsync(js.Object, api.Object);
        await service.AddToCartAsync(
            new ProductDto
            {
                Id = Guid.NewGuid(),
                Name = "Narty",
                DailyPrice = 100m,
                IsAvailable = true,
                AvailableQuantity = 2
            },
            1,
            PolishRentalTime.TodayLocal.AddDays(1).AddHours(10),
            PolishRentalTime.TodayLocal.AddDays(2).AddHours(10));
        var extendedUntil = DateTime.UtcNow.AddMinutes(40);

        await service.UpdateHoldExpirationsAsync([holdId], extendedUntil);
        await service.EnsureHoldsAsync();

        var item = service.GetCart().Items.Should().ContainSingle().Subject;
        item.HoldId.Should().Be(holdId);
        item.HoldExpiresAtUtc.Should().Be(extendedUntil);
        api.Verify(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()), Times.Once);
        js.SetItemCallCount.Should().BeGreaterThan(0);
        js.Storage.Should().ContainKey("sport-rental-cart");
    }

    [Fact]
    public async Task ReturningFromPayment_ForgetsOnlyThePaidHoldsAndNeverDeletesAReplacement()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var service = await CreateServiceAsync(storage, api.Object);
        var shop = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var start = PolishRentalTime.TodayLocal.AddDays(5).AddHours(9);
        var reference = Guid.NewGuid();
        foreach (var name in new[] { "Deska", "Kask", "Gogle" })
        {
            service.GetCart().AddItem(CreateProduct(shop, name), 1, start, start.AddHours(5));
            var item = service.GetCart().Items.Last();
            item.HoldId = Guid.NewGuid();
            item.HoldExpiresAtUtc = now.AddMinutes(10);
        }

        var paid = service.GetCart().Items[0];
        var replaced = service.GetCart().Items[1];
        var other = service.GetCart().Items[2];
        await service.UpdateHoldExpirationsAsync([paid.HoldId!.Value, replaced.HoldId!.Value], now.AddMinutes(30), reference);
        await service.UpdateHoldExpirationsAsync([other.HoldId!.Value], now.AddMinutes(30), Guid.NewGuid());
        var replacement = Guid.NewGuid();
        SetupRebooking(api, replacement);
        (await service.UpdateQuantityAsync(replaced.ProductId, 2)).Problem.Should().BeNull();

        var returning = await CreateServiceAsync(storage, api.Object);
        var cart = returning.GetCart();
        cart.Items.Single(i => i.ProductId == replaced.ProductId).PendingCheckout.Should().BeNull();
        await returning.CompleteCheckoutAsync(Guid.Empty);
        await returning.CompleteCheckoutAsync(Guid.NewGuid());
        cart.Items.Should().HaveCount(3);

        await returning.CompleteCheckoutAsync(reference);
        cart.Items.Select(i => i.ProductId).Should().Equal(replaced.ProductId, other.ProductId);
        cart.Items[0].HoldId.Should().Be(replacement);
        cart.Items[0].Quantity.Should().Be(2);
        var saved = storage.SetItemCallCount;
        await returning.CompleteCheckoutAsync(reference);
        storage.SetItemCallCount.Should().Be(saved);
        api.Verify(a => a.DeleteHoldAsync(It.IsAny<Guid>(), It.IsAny<string?>()), Times.Never);
        var reopened = await CreateServiceAsync(storage, api.Object);
        reopened.GetCart().Items.Select(i => i.HoldId).Should().Equal(replacement, other.HoldId);
    }

    [Fact]
    public async Task RemovingAHeldProduct_WhenThePaymentOwnsIt_KeepsTheExistingCart()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var id = Guid.NewGuid();
        var checkout = Guid.NewGuid();
        var service = await CreateServiceAsync(storage, api.Object);
        var product = CreateProduct(Guid.NewGuid(), "Rower");
        service.GetCart().AddItem(product);
        var item = service.GetCart().Items.Single();
        item.HoldId = id;
        await service.UpdateHoldExpirationsAsync([id], DateTime.UtcNow.AddMinutes(10), checkout);
        await service.GetHoldSessionIdAsync();
        var writes = storage.SetItemCallCount;
        api.Setup(a => a.DeleteHoldAsync(id, It.IsAny<string?>())).ReturnsAsync(false);
        api.SetupGet(a => a.LastHoldError).Returns("Trwa płatność za tę rezerwację.");

        var remove = await service.RemoveFromCartAsync(product.Id);
        remove.Problem.Should().Contain("Trwa płatność");
        Assert.True(await service.AdjustQuantityAsync(product.Id, -1) is ReservationRefused);
        await service.ReleaseAllHoldsAsync();
        service.GetCart().Items.Should().ContainSingle().Which.PendingCheckout.Should().Be(checkout);
        service.GetCart().Items.Single().HoldId.Should().Be(id);
        var stored = await CreateServiceAsync(storage, api.Object);
        stored.GetCart().Items.Single().PendingCheckout.Should().Be(checkout);
        storage.Storage["sport-rental-cart"].Should().Contain(id.ToString());
        storage.SetItemCallCount.Should().Be(writes);

        api.Setup(a => a.DeleteHoldAsync(id, It.IsAny<string?>())).ReturnsAsync(true);
        Assert.True(await service.AdjustQuantityAsync(product.Id, -1) is CartUpdated);
        service.GetCart().Items.Should().BeEmpty();
    }

    [Fact]
    public async Task ConcurrentPlusButtons_IncrementTheLatestQuantityAndRotateThePreviousHoldOnceEach()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var service = await CreateServiceAsync(storage, api.Object);
        var product = CreateProduct(Guid.NewGuid(), "Rower");
        var pickup = PolishRentalTime.TodayLocal.AddDays(2).AddHours(9);
        service.GetCart().AddItem(product, 1, pickup, pickup.AddHours(5));
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var thirdId = Guid.NewGuid();
        var item = service.GetCart().Items.Single();
        item.HoldId = firstId;
        item.HoldExpiresAtUtc = DateTime.UtcNow.AddMinutes(10);
        var reply = new TaskCompletionSource<RebookingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.SetupSequence(a => a.RebookHoldsAsync(It.IsAny<RebookHoldsRequest>()))
            .Returns(reply.Task)
            .ReturnsAsync((RebookingResult)new RebookedHolds(item.HoldExpiresAtUtc.Value, [new(product.Id, thirdId)]));

        var first = service.AdjustQuantityAsync(product.Id, 1);
        var second = service.AdjustQuantityAsync(product.Id, 1);
        api.Verify(a => a.RebookHoldsAsync(It.Is<RebookHoldsRequest>(r =>
            r.Items.Single().PreviousHoldId == firstId && r.Items.Single().Quantity == 2)), Times.Once);
        reply.SetResult(new RebookedHolds(item.HoldExpiresAtUtc.Value, [new(product.Id, secondId)]));
        var results = await Task.WhenAll(first, second);

        results.Select(r => r.Problem).Should().OnlyContain(problem => problem == null);
        api.Verify(a => a.RebookHoldsAsync(It.Is<RebookHoldsRequest>(r =>
            r.Items.Single().PreviousHoldId == secondId && r.Items.Single().Quantity == 3)), Times.Once);
        item.Quantity.Should().Be(3);
        item.HoldId.Should().Be(thirdId);
        var reopened = await CreateServiceAsync(storage, api.Object);
        reopened.GetCart().Items.Single().Quantity.Should().Be(3);
        reopened.GetCart().Items.Single().HoldId.Should().Be(thirdId);
    }

    [Fact]
    public async Task ValidateAvailabilityAsync_ReturnsFalseWhenStockInsufficient()
    {
        // Arrange
        var js = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var productId = Guid.NewGuid();

        var listed = new CartProduct(productId, Guid.NewGuid(), true, 5, false, "Port", null, null);
        api.SetupSequence(a => a.GetCartProductsAsync(It.Is<Guid[]>(ids => ids.Length == 1 && ids[0] == productId)))
            .ReturnsAsync([listed])
            .ReturnsAsync([listed with { IsAvailable = false, AvailableQuantity = 0 }]);

        var service = await CreateServiceAsync(js.Object, api.Object);
        var product = new ProductDto
        {
            Id = productId,
            Name = "Kayak",
            DailyPrice = 70m,
            AvailableQuantity = 5,
            IsAvailable = true
        };

        await service.AddToCartAsync(product);

        // First call: should succeed
        var firstCheck = await service.ValidateAvailabilityAsync();
        firstCheck.Should().BeTrue();

        // Second call uses next sequence value (out of stock)
        var secondCheck = await service.ValidateAvailabilityAsync();
        secondCheck.Should().BeFalse();
        service.LastUnavailableProductIds.Should().Contain(productId);
    }

    [Fact]
    public async Task ValidateAvailabilityAsync_ReturnsFalseWhenApiThrows()
    {
        // Arrange
        var js = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        api.Setup(a => a.GetCartProductsAsync(It.IsAny<Guid[]>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var service = await CreateServiceAsync(js.Object, api.Object);
        var product = new ProductDto
        {
            Id = Guid.NewGuid(),
            Name = "Helmet",
            DailyPrice = 15m,
            AvailableQuantity = 10,
            IsAvailable = true
        };

        await service.AddToCartAsync(product);

        // Act
        var available = await service.ValidateAvailabilityAsync();

        // Assert
        available.Should().BeFalse();
        service.LastUnavailableProductIds.Should().Contain(product.Id);
    }

    [Fact]
    public async Task LegacyCart_UsesOneMetadataRequestAndChecksAllStockWithoutDownloadingProductDetails()
    {
        var storage = CreateJsRuntimeMock();
        var api = new Mock<IApiService>();
        var shop = Guid.NewGuid();
        var products = Enumerable.Range(0, CheckoutLimits.Products).Select(index => new CartItem
        {
            ProductId = Guid.NewGuid(), ProductName = $"Narty {index}", Quantity = index == 1 ? 2 : 1,
            RentalType = index == 2 ? RentalTypeDto.Hourly : RentalTypeDto.Daily,
            HoursRented = index == 2 ? 3 : null, DailyPrice = 80m
        }).ToList();
        storage.Storage["sport-rental-cart"] = System.Text.Json.JsonSerializer.Serialize(new Cart { Items = products });

        CartProduct[] listed = [.. products.Select(p => new CartProduct(
            p.ProductId, shop, true, 3, true, "Przystań", "Portowa 1", "Gdynia"))];
        var revised = listed[1..];
        revised[0] = revised[0] with { AvailableQuantity = 1 };
        revised[1] = revised[1] with { HasHourlyRate = false };
        revised[2] = revised[2] with { TenantId = Guid.NewGuid() };
        api.SetupSequence(a => a.GetCartProductsAsync(It.IsAny<Guid[]>()))
            .ReturnsAsync(listed).ReturnsAsync(revised).ThrowsAsync(new HttpRequestException());

        var service = await CreateServiceAsync(storage, api.Object);
        service.GetCart().Items.Should().HaveCount(CheckoutLimits.Products)
            .And.OnlyContain(i => i.TenantId == shop && i.TenantName == "Przystań" && i.PickupCity == "Gdynia");
        api.Verify(a => a.GetCartProductsAsync(It.Is<Guid[]>(ids => ids.Length == CheckoutLimits.Products)), Times.Once);

        var result = await service.CheckAvailabilityAsync();
        Assert.True(result is UnavailableProducts);
        service.LastUnavailableProductIds.Should().BeEquivalentTo(products.Take(4).Select(p => p.ProductId));
        api.Verify(a => a.GetCartProductsAsync(It.IsAny<Guid[]>()), Times.Exactly(2));
        api.Verify(a => a.GetProductAsync(It.IsAny<Guid>()), Times.Never);

        var disconnected = await service.CheckAvailabilityAsync();
        Assert.True(disconnected is ReservationRefused);
        service.GetCart().Items.Should().HaveCount(CheckoutLimits.Products);
    }

    [Fact]
    public async Task OrderLimits_RefuseExcessProductsOrShopsBeforePlacingAnyNewHolds()
    {
        var api = new Mock<IApiService>();
        var shop = Guid.NewGuid();
        var full = await CreateServiceAsync(CreateJsRuntimeMock(), api.Object);
        var cart = full.GetCart();
        for (var index = 0; index < CheckoutLimits.Products; index++)
            cart.AddItem(CreateProduct(shop, $"Rower {index}"));
        var excess = await full.AddToCartAsync(CreateProduct(shop, "Kajak"));
        Assert.True(excess is ReservationRefused);
        excess.Problem.Should().Be(CheckoutLimits.TooManyProducts);
        cart.Items.Should().HaveCount(CheckoutLimits.Products);

        var many = await CreateServiceAsync(CreateJsRuntimeMock(), api.Object);
        for (var index = 0; index < CheckoutLimits.Shops; index++)
            many.GetCart().AddItem(CreateProduct(Guid.NewGuid(), $"Narty {index}"));
        var start = PolishRentalTime.TodayLocal.AddDays(8).AddHours(9);
        var extra = await many.AddToCartAsync(CreateProduct(Guid.NewGuid(), "Kask"), 1, start, start.AddHours(4));
        Assert.True(extra is ReservationRefused);
        extra.Problem.Should().Be(CheckoutLimits.TooManyShops);
        many.GetCart().Items.Should().HaveCount(CheckoutLimits.Shops);
        api.Verify(a => a.CreateHoldAsync(It.IsAny<CreateHoldRequest>()), Times.Never);
        api.Verify(a => a.RebookHoldsAsync(It.IsAny<RebookHoldsRequest>()), Times.Never);
    }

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

    private static void SetupRebooking(Mock<IApiService> api, Guid? replacement = null) =>
        api.Setup(a => a.RebookHoldsAsync(It.IsAny<RebookHoldsRequest>()))
            .ReturnsAsync((RebookHoldsRequest request) =>
            {
                RebookedLine[] lines = [.. request.Items.Select(line => new RebookedLine(line.ProductId, replacement ?? Guid.NewGuid()))];
                return (RebookingResult)new RebookedHolds(DateTime.UtcNow.AddMinutes(10), lines);
            });

    private static InMemoryLocalStorageJsRuntime CreateJsRuntimeMock() => new();

    private static ProductDto CreateProduct(Guid tenantId, string name) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        TenantName = $"Wypożyczalnia {tenantId:N}",
        PickupAddress = "ul. Testowa 1",
        City = "Kraków",
        Name = name,
        DailyPrice = 100m,
        HourlyPrice = 25m,
        IsAvailable = true,
        AvailableQuantity = 5
    };

    private static async Task<CartService> CreateServiceAsync(IJSRuntime jsRuntime, IApiService apiService)
    {
        var service = new CartService(jsRuntime, apiService);
        await service.EnsureLoadedAsync();
        return service;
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
