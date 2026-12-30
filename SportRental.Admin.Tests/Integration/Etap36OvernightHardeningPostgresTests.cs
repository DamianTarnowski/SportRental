using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Chat;
using SportRental.Admin.Services.Time;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Identity;
using SportRental.Shared.Models;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class Etap36OvernightHardeningPostgresTests(PostgresFixture pg)
{
    private const string TestSigningKey = "etap36-overnight-hardening-jwt-signing-key-32b!!";

    [Fact]
    public async Task ChildTablesAndModelValidation_EnforceStrictTenantIsolationAcrossAllFiveChildEntities_WithZeroEf10622Warnings()
    {
        await pg.ResetDataAsync();

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var prodA = Guid.NewGuid();
        var prodB = Guid.NewGuid();
        var custSharedInA = Guid.NewGuid();
        var custB = Guid.NewGuid();
        var rentalA = Guid.NewGuid();
        var rentalB = Guid.NewGuid();
        var itemA = Guid.NewGuid();
        var itemB = Guid.NewGuid();
        var reviewA = Guid.NewGuid();
        var reviewB = Guid.NewGuid();
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();
        var orderA = Guid.NewGuid();
        var orderB = Guid.NewGuid();

        // 1. Budowa świeżego modelu EF Core z rygorem Throw na CoreEventId 10622 (PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning)
        var strictOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(pg.ConnectionString)
            .EnableServiceProviderCaching(false)
            .ConfigureWarnings(w => w.Throw(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning))
            .Options;

        await using (var strictDb = new ApplicationDbContext(strictOptions))
        {
            strictDb.EnableSystemCrossTenantAccess();
            _ = strictDb.Model.GetEntityTypes().ToList();
            (await strictDb.RentalItems.CountAsync()).Should().Be(0);
            (await strictDb.RentalItemReviews.CountAsync()).Should().Be(0);
            (await strictDb.BusinessHoursDays.CountAsync()).Should().Be(0);
            (await strictDb.MarketplaceOrders.CountAsync()).Should().Be(0);
            (await strictDb.GuestOrderAccessTokens.CountAsync()).Should().Be(0);
        }

        var now = DateTime.UtcNow;
        await using (var seedDb = pg.CreateDbContext())
        {
            seedDb.EnableSystemCrossTenantAccess();
            seedDb.Tenants.AddRange(
                new Tenant { Id = tenantA, Name = "Tenant A", IsDemo = false, CreatedAtUtc = now },
                new Tenant { Id = tenantB, Name = "Tenant B", IsDemo = false, CreatedAtUtc = now });

            seedDb.Products.AddRange(
                new Product { Id = prodA, TenantId = tenantA, Name = "Deska A", Sku = "A-1", DailyPrice = 100m, AvailableQuantity = 5, Available = true, IsActive = true },
                new Product { Id = prodB, TenantId = tenantB, Name = "Deska B", Sku = "B-1", DailyPrice = 120m, AvailableQuantity = 5, Available = true, IsActive = true });

            seedDb.Customers.AddRange(
                new Customer { Id = custSharedInA, TenantId = tenantA, FullName = "Marek Wspólny", Email = "marek@rentspot.invalid", CreatedAtUtc = now },
                new Customer { Id = custB, TenantId = tenantB, FullName = "Anna Druga", Email = "anna@rentspot.invalid", CreatedAtUtc = now });

            seedDb.CheckoutSessions.AddRange(
                new CheckoutSession { Id = sessionA, IdempotencyKey = $"cs-a-{Guid.NewGuid():N}", ExpiresAtUtc = now.AddHours(1) },
                new CheckoutSession { Id = sessionB, IdempotencyKey = $"cs-b-{Guid.NewGuid():N}", ExpiresAtUtc = now.AddHours(1) });

            seedDb.MarketplaceOrders.AddRange(
                new MarketplaceOrder
                {
                    Id = orderA,
                    OrderNumber = "RS-20261118-AAAA1111",
                    CustomerId = custB,
                    CheckoutSessionId = sessionA,
                    IdempotencyKey = $"mo-a-{Guid.NewGuid():N}",
                    Currency = "PLN",
                    Status = "Confirmed",
                    PaymentStatus = "DepositPaid",
                    TotalAmount = 100m,
                    DepositAmount = 30m,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new MarketplaceOrder
                {
                    Id = orderB,
                    OrderNumber = "RS-20261118-BBBB2222",
                    CustomerId = custSharedInA, // Klient utworzony w A, ale złożył zamówienie marketplace realizowane w B!
                    CheckoutSessionId = sessionB,
                    IdempotencyKey = $"mo-b-{Guid.NewGuid():N}",
                    Currency = "PLN",
                    Status = "Confirmed",
                    PaymentStatus = "DepositPaid",
                    TotalAmount = 120m,
                    DepositAmount = 36m,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });

            seedDb.Rentals.AddRange(
                new Rental
                {
                    Id = rentalA,
                    TenantId = tenantA,
                    CustomerId = custB,
                    MarketplaceOrderId = orderA,
                    StartDateUtc = now.AddDays(-3),
                    EndDateUtc = now.AddDays(-2),
                    Status = RentalStatus.Completed,
                    ReturnedAtUtc = now.AddDays(-2),
                    TotalAmount = 100m
                },
                new Rental
                {
                    Id = rentalB,
                    TenantId = tenantB,
                    CustomerId = custSharedInA,
                    MarketplaceOrderId = orderB,
                    StartDateUtc = now.AddDays(-3),
                    EndDateUtc = now.AddDays(-2),
                    Status = RentalStatus.Completed,
                    ReturnedAtUtc = now.AddDays(-2),
                    TotalAmount = 120m
                });

            seedDb.RentalItems.AddRange(
                new RentalItem { Id = itemA, RentalId = rentalA, ProductId = prodA, Quantity = 1, PricePerDay = 100m, Subtotal = 100m },
                new RentalItem { Id = itemB, RentalId = rentalB, ProductId = prodB, Quantity = 1, PricePerDay = 120m, Subtotal = 120m });

            seedDb.RentalReviews.AddRange(
                new RentalReview { Id = reviewA, TenantId = tenantA, RentalId = rentalA, CustomerId = custB, QualityScore = 9, PriceScore = 9, ServiceScore = 9, CreatedAtUtc = now },
                new RentalReview { Id = reviewB, TenantId = tenantB, RentalId = rentalB, CustomerId = custSharedInA, QualityScore = 8, PriceScore = 8, ServiceScore = 8, CreatedAtUtc = now });

            seedDb.RentalItemReviews.AddRange(
                new RentalItemReview { Id = Guid.NewGuid(), RentalReviewId = reviewA, RentalItemId = itemA, ProductId = prodA, Rating = 10, CreatedAtUtc = now },
                new RentalItemReview { Id = Guid.NewGuid(), RentalReviewId = reviewB, RentalItemId = itemB, ProductId = prodB, Rating = 7, CreatedAtUtc = now });

            var schedA = new BusinessHoursSchedule { Id = Guid.NewGuid(), TenantId = tenantA };
            schedA.Days.Add(new BusinessHoursDay { Id = Guid.NewGuid(), ScheduleId = schedA.Id, DayOfWeek = DayOfWeek.Monday, OpenFrom = new TimeOnly(9, 0), OpenTo = new TimeOnly(17, 0) });
            var schedB = new BusinessHoursSchedule { Id = Guid.NewGuid(), TenantId = tenantB };
            schedB.Days.Add(new BusinessHoursDay { Id = Guid.NewGuid(), ScheduleId = schedB.Id, DayOfWeek = DayOfWeek.Tuesday, OpenFrom = new TimeOnly(10, 0), OpenTo = new TimeOnly(18, 0) });
            seedDb.BusinessHoursSchedules.AddRange(schedA, schedB);

            seedDb.GuestOrderAccessTokens.AddRange(
                new GuestOrderAccessToken { Id = Guid.NewGuid(), CustomerId = custB, MarketplaceOrderId = orderA, TokenHash = new string('a', 64), CreatedAtUtc = now, ExpiresAtUtc = now.AddMinutes(20) },
                new GuestOrderAccessToken { Id = Guid.NewGuid(), CustomerId = custSharedInA, MarketplaceOrderId = orderB, TokenHash = new string('b', 64), CreatedAtUtc = now, ExpiresAtUtc = now.AddMinutes(20) });

            await seedDb.SaveChangesAsync();
        }

        // 2. Kontekst Tenant A widzi wyłącznie rekordy powiązane z Tenant A we wszystkich 5 tabelach zależnych
        await using (var dbA = new ApplicationDbContext(strictOptions))
        {
            dbA.RequireTenant(tenantA);

            (await dbA.RentalItems.Select(x => x.Id).ToListAsync()).Should().Equal(itemA);
            (await dbA.RentalItemReviews.Select(x => x.ProductId).ToListAsync()).Should().Equal(prodA);
            (await dbA.BusinessHoursDays.Select(x => x.DayOfWeek).ToListAsync()).Should().Equal(DayOfWeek.Monday);
            (await dbA.MarketplaceOrders.Select(x => x.Id).ToListAsync()).Should().Equal(orderA);
            (await dbA.GuestOrderAccessTokens.Select(x => x.MarketplaceOrderId).ToListAsync()).Should().Equal(orderA);

            // Bez IgnoreQueryFilters() Tenant A nie widzi zamówienia custSharedInA zrealizowanego w Tenant B,
            // natomiast z jawnym .IgnoreQueryFilters() ochrona współdzielonej tożsamości wykrywa je natychmiast.
            (await dbA.MarketplaceOrders.AnyAsync(o => o.CustomerId == custSharedInA)).Should().BeFalse();
            (await dbA.MarketplaceOrders.IgnoreQueryFilters().AnyAsync(o => o.CustomerId == custSharedInA)).Should().BeTrue();
        }

        // 3. Mimo filtru na MarketplaceOrders, PUT /api/customers/{id} w Tenant A wykrywa międzytenantowe zamówienie w Tenant B (.IgnoreQueryFilters())
        await using var factory = new Etap36WebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintStaffToken(Guid.NewGuid(), tenantA, RoleNames.Owner));

        var putSharedResp = await client.PutAsJsonAsync($"/api/customers/{custSharedInA:D}", new
        {
            FullName = "Próba Nadpisania Tożsamości",
            Email = "marek@rentspot.invalid",
            PhoneNumber = "+48 500 600 700"
        });
        putSharedResp.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task SeasonalPricing_AppliesConsistentlyAcrossPostApiRentals_PaymentQuote_PriceCalculator_AndReadToolService_WithMyRentalsPromoBreakdown()
    {
        await pg.ResetDataAsync();

        var tenantId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var todayWarsaw = DateOnly.FromDateTime(PolishTimeZone.Today);
        var startDay = todayWarsaw.AddDays(10);
        var startUtc = PolishTimeZone.ToUtc(startDay.ToDateTime(new TimeOnly(10, 0)));
        var endUtc = PolishTimeZone.ToUtc(startDay.AddDays(3).ToDateTime(new TimeOnly(10, 0)));

        await using (var seedDb = pg.CreateDbContext())
        {
            seedDb.EnableSystemCrossTenantAccess();
            seedDb.Tenants.Add(new Tenant { Id = tenantId, Name = "Hel Watersports", IsDemo = false, CreatedAtUtc = DateTime.UtcNow });
            seedDb.CompanyInfos.Add(new CompanyInfo { Id = Guid.NewGuid(), TenantId = tenantId, Name = "Hel Watersports", City = "Hel", Email = "hel@rentspot.invalid" });
            seedDb.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenantId,
                Name = "Deska SUP Touring",
                Sku = "SUP-TOUR-36",
                Category = "SUP",
                DailyPrice = 100m,
                HourlyPrice = 35m,
                AvailableQuantity = 5,
                Available = true,
                IsActive = true
            });
            seedDb.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = tenantId,
                FullName = "Piotr Morski",
                Email = "piotr.morski@rentspot.invalid",
                PhoneNumber = "+48 601 222 333"
            });

            // Reguła sezonowa: cały okres x1.5 (150 zł/dzień), a środkowy dzień FixedReplace = 220 zł (wyższy priorytet) => 150 + 220 + 150 = 520 zł
            seedDb.PriceRules.AddRange(
                new PriceRule
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    ProductId = productId,
                    Name = "Sezon letni +50%",
                    FromDate = todayWarsaw,
                    ToDate = startDay.AddDays(5),
                    Type = PriceRuleType.Multiplier,
                    Value = 1.5m,
                    Priority = 10,
                    IsActive = true,
                    CreatedAtUtc = DateTime.UtcNow
                },
                new PriceRule
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    ProductId = productId,
                    Name = "Szczyt weekendowy",
                    FromDate = startDay.AddDays(1),
                    ToDate = startDay.AddDays(1),
                    Type = PriceRuleType.FixedReplace,
                    Value = 220m,
                    Priority = 20,
                    IsActive = true,
                    CreatedAtUtc = DateTime.UtcNow
                });

            seedDb.DiscountCodes.Add(new DiscountCode
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Code = "LATO10",
                Type = DiscountType.Percentage,
                Value = 10m,
                IsActive = true,
                CreatedAtUtc = DateTime.UtcNow
            });

            seedDb.Vouchers.Add(new Voucher
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Code = "VCH-ETAP36-100",
                InitialBalance = 100m,
                RemainingBalance = 100m,
                Status = VoucherStatus.Active,
                CreatedAtUtc = DateTime.UtcNow
            });

            await seedDb.SaveChangesAsync();
        }

        await using var factory = new Etap36WebAppFactory(pg.ConnectionString);

        // 1. IPriceCalculator i ReadToolService widzą aktywne reguły sezonowe
        using (var scope = factory.Services.CreateScope())
        {
            var priceCalc = scope.ServiceProvider.GetRequiredService<IPriceCalculator>();
            var calcTotal = await priceCalc.CalculateRentalTotalAsync(productId, 1, startUtc, endUtc);
            calcTotal.Should().Be(520m);

            var readTools = scope.ServiceProvider.GetRequiredService<ReadToolService>();
            var productStatusJson = await readTools.GetProductStatusAsync(tenantId, "SUP-TOUR-36");
            using var doc = JsonDocument.Parse(productStatusJson);
            var prodElem = doc.RootElement.GetProperty("products")[0];
            prodElem.GetProperty("dailyPrice").GetDecimal().Should().Be(100m);
            prodElem.GetProperty("effectiveDailyPriceToday").GetDecimal().Should().Be(150m);
            prodElem.GetProperty("seasonalRules").GetArrayLength().Should().Be(2);
        }

        // 2. POST /api/payments/quote wylicza dokładnie 520 zł przed rabatem -> -52 zł rabatu LATO10 = 468 zł -> -100 zł vouchera = 368 zł przy odbiorze
        using var anonClient = factory.CreateClient();
        var quoteResp = await anonClient.PostAsJsonAsync("/api/payments/quote", new PaymentQuoteRequest
        {
            StartDateUtc = startUtc,
            EndDateUtc = endUtc,
            RentalType = RentalTypeDto.Daily,
            DiscountCode = "LATO10",
            VoucherCode = "VCH-ETAP36-100",
            Items = [new CreateRentalItem { ProductId = productId, Quantity = 1 }]
        });
        quoteResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var quote = await quoteResp.Content.ReadFromJsonAsync<PaymentQuoteResponse>();
        quote.Should().NotBeNull();
        quote!.SubtotalBeforeDiscounts.Should().Be(520m);
        quote.Items.Should().ContainSingle().Which.UnitPrice.Should().Be(173.33m);
        quote.Items.Single().Subtotal.Should().Be(520m);
        quote.DiscountAmount.Should().Be(52m);
        quote.TotalAmount.Should().Be(468m);
        quote.VoucherAmount.Should().Be(100m);
        quote.AmountDueAtPickup.Should().Be(368m);

        // 3. POST /api/rentals odrzuca niekompletny najem godzinowy (400), a dla dziennego nalicza identyczną cenę sezonową 520 zł -> po rabacie 468 zł i PaidAmount = 100 zł z vouchera
        using var ownerClient = factory.CreateClient();
        ownerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintStaffToken(Guid.NewGuid(), tenantId, RoleNames.Owner));

        var invalidHourlyResp = await ownerClient.PostAsJsonAsync("/api/rentals", new CreateRentalRequest
        {
            CustomerId = customerId,
            StartDateUtc = startUtc,
            EndDateUtc = startUtc.AddHours(2),
            RentalType = RentalTypeDto.Hourly,
            HoursRented = null,
            Items = [new CreateRentalItem { ProductId = productId, Quantity = 1 }]
        });
        invalidHourlyResp.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var createResp = await ownerClient.PostAsJsonAsync("/api/rentals", new CreateRentalRequest
        {
            CustomerId = customerId,
            StartDateUtc = startUtc,
            EndDateUtc = endUtc,
            RentalType = RentalTypeDto.Daily,
            DiscountCode = "LATO10",
            VoucherCode = "VCH-ETAP36-100",
            Items = [new CreateRentalItem { ProductId = productId, Quantity = 1 }]
        });
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        var createdJson = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        var rentalId = createdJson.GetProperty("id").GetGuid();
        createdJson.GetProperty("totalAmount").GetDecimal().Should().Be(468m);
        createdJson.GetProperty("discountAmount").GetDecimal().Should().Be(52m);
        createdJson.GetProperty("voucherAmount").GetDecimal().Should().Be(100m);

        // 4. GET /api/my-rentals zwraca pełne rozbicie DiscountAmount, AppliedDiscountCode, VoucherAmount i AppliedVoucherCode
        using var customerClient = factory.CreateClient();
        customerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintCustomerToken(customerId, "piotr.morski@rentspot.invalid"));

        var myRentals = await customerClient.GetFromJsonAsync<List<MyRentalDto>>("/api/my-rentals");
        myRentals.Should().NotBeNull();
        var myRental = myRentals!.Single(r => r.Id == rentalId);
        myRental.TotalAmount.Should().Be(468m);
        myRental.DiscountAmount.Should().Be(52m);
        myRental.AppliedDiscountCode.Should().Be("LATO10");
        myRental.VoucherAmount.Should().Be(100m);
        myRental.AppliedVoucherCode.Should().Be("VCH-ETAP36-100");
        myRental.Items.Single().TotalPrice.Should().Be(520m);

        var detail = await customerClient.GetFromJsonAsync<List<MyRentalDto>>($"/api/my-rentals?ids={rentalId:N}");
        detail.Should().ContainSingle().Which.AppliedVoucherCode.Should().Be(myRental.AppliedVoucherCode);
        var page = await customerClient.GetFromJsonAsync<RentalHistoryPage>($"/api/my-rentals/history?q={rentalId:D}");
        page!.Items.Should().ContainSingle().Which.Id.Should().Be(rentalId);
        page.Counts.All.Should().Be(1);
        page.Items[0].AmountDue.Should().Be(368m);
        page.Items[0].CreditedAmount.Should().Be(100m);
        page.Items[0].AppliedDiscountCode.Should().Be("LATO10");
    }

    [Fact]
    public async Task PublicAndAdminReviews_ExposeOwnerReplyTenantNameAndItemRatings_AndFilterBlankLocations()
    {
        await pg.ResetDataAsync();

        var activeTenantId = Guid.NewGuid();
        var emptyShellTenantId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var rentalId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var replyTimestamp = new DateTime(2026, 11, 17, 19, 30, 0, DateTimeKind.Utc);

        await using (var seedDb = pg.CreateDbContext())
        {
            seedDb.EnableSystemCrossTenantAccess();
            seedDb.Tenants.AddRange(
                new Tenant { Id = activeTenantId, Name = "hel-tech-slug", IsDemo = false, CreatedAtUtc = DateTime.UtcNow },
                new Tenant { Id = emptyShellTenantId, Name = "AaaPustyTest", IsDemo = false, CreatedAtUtc = DateTime.UtcNow });

            seedDb.CompanyInfos.AddRange(
                new CompanyInfo
                {
                    Id = Guid.NewGuid(),
                    TenantId = activeTenantId,
                    Name = "Surf & SUP Hel",
                    City = "Hel",
                    Address = "ul. Kuracyjna 4",
                    Email = "kontakt@surfhel.rentspot.invalid",
                    PhoneNumber = "+48 58 700 80 90",
                    Lat = 54.6081,
                    Lon = 18.8013
                },
                new CompanyInfo
                {
                    Id = Guid.NewGuid(),
                    TenantId = emptyShellTenantId,
                    Name = "AaaPustyTest" // 0 produktów, brak emaila, telefonu, miasta, adresu i współrzędnych
                });

            seedDb.Products.Add(new Product
            {
                Id = productId,
                TenantId = activeTenantId,
                Name = "Latawiec Duotone Rebel 10m",
                Sku = "KITE-10M",
                DailyPrice = 240m,
                AvailableQuantity = 3,
                Available = true,
                IsActive = true
            });
            seedDb.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = activeTenantId,
                FullName = "Karolina Zielińska",
                Email = "karolina@rentspot.invalid"
            });
            seedDb.Rentals.Add(new Rental
            {
                Id = rentalId,
                TenantId = activeTenantId,
                CustomerId = customerId,
                StartDateUtc = DateTime.UtcNow.AddDays(-5),
                EndDateUtc = DateTime.UtcNow.AddDays(-3),
                ReturnedAtUtc = DateTime.UtcNow.AddDays(-3),
                Status = RentalStatus.Completed,
                TotalAmount = 480m
            });
            seedDb.RentalItems.Add(new RentalItem
            {
                Id = itemId,
                RentalId = rentalId,
                ProductId = productId,
                Quantity = 1,
                PricePerDay = 240m,
                Subtotal = 480m
            });

            var reviewId = Guid.NewGuid();
            seedDb.RentalReviews.Add(new RentalReview
            {
                Id = reviewId,
                TenantId = activeTenantId,
                RentalId = rentalId,
                CustomerId = customerId,
                QualityScore = 10,
                PriceScore = 9,
                ServiceScore = 10,
                Comment = "Świetny latawiec i błyskawiczne wydanie na plaży!",
                OwnerReply = "Dziękujemy za wizytę na Półwyspie i zapraszamy ponownie przy kolejnym wietrze!",
                OwnerReplyAtUtc = replyTimestamp,
                CreatedAtUtc = replyTimestamp.AddHours(-2),
                ItemReviews =
                [
                    new RentalItemReview
                    {
                        Id = Guid.NewGuid(),
                        RentalReviewId = reviewId,
                        RentalItemId = itemId,
                        ProductId = productId,
                        Rating = 10,
                        Comment = "Bar i linki w stanie idealnym.",
                        CreatedAtUtc = replyTimestamp.AddHours(-2)
                    }
                ]
            });

            await seedDb.SaveChangesAsync();
        }

        await using var factory = new Etap36WebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient();

        // 1. Globalne /api/reviews zwraca zanonimizowanego autora, nazwę wypożyczalni z CompanyInfo, oceny sprzętu i odpowiedź właściciela
        var globalReviews = await client.GetFromJsonAsync<List<RentalReviewDto>>("/api/reviews");
        globalReviews.Should().ContainSingle();
        var pub = globalReviews!.Single();
        pub.CustomerName.Should().Be("Karolina Z.");
        pub.TenantId.Should().Be(activeTenantId);
        pub.TenantName.Should().Be("Surf & SUP Hel");
        pub.OwnerReply.Should().Contain("Dziękujemy za wizytę na Półwyspie");
        pub.OwnerReplyAtUtc.Should().Be(replyTimestamp);
        pub.ItemReviews.Should().ContainSingle(ir => ir.ProductName == "Latawiec Duotone Rebel 10m" && ir.Rating == 10);

        // 2. Per-tenant /api/tenants/{id}/reviews również zwraca OwnerReply i TenantName
        var tenantReviews = await client.GetFromJsonAsync<List<RentalReviewDto>>($"/api/tenants/{activeTenantId:D}/reviews");
        tenantReviews.Should().ContainSingle();
        tenantReviews!.Single().OwnerReply.Should().Contain("Dziękujemy za wizytę");
        tenantReviews.Single().TenantName.Should().Be("Surf & SUP Hel");

        // 3. /api/admin/reviews zwraca OwnerReply i OwnerReplyAtUtc w AdminReviewDto
        using var adminClient = factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintStaffToken(Guid.NewGuid(), activeTenantId, RoleNames.Owner));
        var adminReviews = await adminClient.GetFromJsonAsync<List<AdminReviewDto>>("/api/admin/reviews");
        adminReviews.Should().ContainSingle();
        adminReviews!.Single().OwnerReply.Should().Contain("Dziękujemy za wizytę");
        adminReviews.Single().OwnerReplyAtUtc.Should().Be(replyTimestamp);

        // 4. /api/tenants/locations odfiltrowuje całkowicie puste rekordy bez produktów, kontaktu i adresu (AaaPustyTest)
        var locations = await client.GetFromJsonAsync<List<TenantLocationDto>>("/api/tenants/locations");
        locations.Should().NotBeNull();
        locations!.Select(l => l.TenantId).Should().Contain(activeTenantId);
        locations.Select(l => l.TenantId).Should().NotContain(emptyShellTenantId);
    }

    [Fact]
    public async Task ConfirmationEndpoint_RendersHourlyRateAndModeWithoutRawEmojis_AndConfirmsRentalInPostgres()
    {
        await pg.ResetDataAsync();

        var tenantId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var rentalId = Guid.NewGuid();
        var startUtc = DateTime.UtcNow.AddDays(2);
        var endUtc = startUtc.AddHours(3);

        await using (var seedDb = pg.CreateDbContext())
        {
            seedDb.EnableSystemCrossTenantAccess();
            seedDb.Tenants.Add(new Tenant { Id = tenantId, Name = "Kajaki Kaszuby", IsDemo = false, CreatedAtUtc = DateTime.UtcNow });
            seedDb.CompanyInfos.Add(new CompanyInfo
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = "Kajaki Kaszuby",
                PhoneNumber = "+48 500 100 200",
                Email = "biuro@kajakikaszuby.rentspot.invalid",
                RegulationsText = "1. Obowiązek kamizelki asekuracyjnej."
            });
            seedDb.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenantId,
                Name = "Kajak Dwuosobowy Aquarius",
                Sku = "KAJ-2OS",
                DailyPrice = 140m,
                HourlyPrice = 45m,
                AvailableQuantity = 4,
                Available = true,
                IsActive = true
            });
            seedDb.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = tenantId,
                FullName = "Tomasz Jeziorny",
                Email = "tomasz@rentspot.invalid",
                PhoneNumber = "+48 600 900 100"
            });
            seedDb.Rentals.Add(new Rental
            {
                Id = rentalId,
                TenantId = tenantId,
                CustomerId = customerId,
                StartDateUtc = startUtc,
                EndDateUtc = endUtc,
                RentalType = RentalType.Hourly,
                HoursRented = 3,
                Status = RentalStatus.Pending,
                TotalAmount = 135m,
                DepositAmount = 40.50m
            });
            seedDb.RentalItems.Add(new RentalItem
            {
                Id = Guid.NewGuid(),
                RentalId = rentalId,
                ProductId = productId,
                Quantity = 1,
                PricePerDay = 140m,
                PricePerHour = 45m,
                Subtotal = 135m
            });

            await seedDb.SaveChangesAsync();
        }

        await using var factory = new Etap36WebAppFactory(pg.ConnectionString);
        string token;
        using (var scope = factory.Services.CreateScope())
        {
            var confirmationSvc = scope.ServiceProvider.GetRequiredService<IRentalConfirmationService>();
            token = await confirmationSvc.CreateConfirmationForTenantAsync(tenantId, rentalId);
        }

        using var client = factory.CreateClient();
        var getResp = await client.GetAsync($"/confirm/{token}");
        getResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await getResp.Content.ReadAsStringAsync();

        Regex.IsMatch(html, @"45[,.]00 zł/godz\.").Should().BeTrue("najem godzinowy musi prezentować stawkę zł/godz., a nie zł/dzień");
        html.Should().Contain("Godzinowy (3 godz.)");
        html.Should().NotContain("🏂");
        html.Should().NotContain("📋");
        html.Should().NotContain("✅");

        var postResp = await client.PostAsync($"/confirm/{token}", new FormUrlEncodedContent(Array.Empty<KeyValuePair<string, string>>()));
        postResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var confirmedHtml = await postResp.Content.ReadAsStringAsync();
        confirmedHtml.Should().Contain("Wynajem potwierdzony!");
        confirmedHtml.Should().NotContain("✅");

        await using (var verifyDb = pg.CreateDbContext())
        {
            verifyDb.EnableSystemCrossTenantAccess();
            var updated = await verifyDb.Rentals.IgnoreQueryFilters().SingleAsync(r => r.Id == rentalId);
            updated.IsSmsConfirmed.Should().BeTrue();
        }
    }

    private static string MintStaffToken(Guid userId, Guid tenantId, string role)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString("D")),
            new Claim(ClaimTypes.Email, "staff@etap36.test"),
            new Claim(ClaimTypes.Name, "staff@etap36.test"),
            new Claim(ClaimTypes.Role, role),
            new Claim("tenant-id", tenantId.ToString("D"))
        };

        var jwt = new JwtSecurityToken(
            issuer: "SportRental",
            audience: "SportRental.Client",
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(30),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    private static string MintCustomerToken(Guid customerId, string email)
    {
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, customerId.ToString("D")),
            new Claim(ClaimTypes.Email, email),
            new Claim(ClaimTypes.Name, email),
            new Claim(ClaimTypes.Role, RoleNames.Client),
            new Claim("customer-id", customerId.ToString("D"))
        };

        var jwt = new JwtSecurityToken(
            issuer: "SportRental",
            audience: "SportRental.Client",
            claims: claims,
            expires: DateTime.UtcNow.AddMinutes(30),
            signingCredentials: creds);

        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    private sealed class Etap36WebAppFactory(string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                    ["Kombajn:RunId"] = "etap36-overnight-hardening-run",
                    ["Kombajn:QaMode"] = "false",
                    ["Jwt:SigningKey"] = TestSigningKey,
                    ["Jwt:Issuer"] = "SportRental",
                    ["Jwt:Audience"] = "SportRental.Client",
                    ["Email:Smtp:Enabled"] = "false",
                    ["Sms:Provider"] = "Console",
                    ["BackgroundServices:Enabled"] = "false",
                    ["Legal:OperatorName"] = "RentSpot Operator Test Sp. z o.o.",
                    ["Legal:OperatorAddress"] = "ul. Testowa 1, 00-001 Warszawa",
                    ["Legal:OperatorNip"] = "PL5250000000",
                    ["Legal:OperatorEmail"] = "kontakt@rentspot.example.test",
                    ["Legal:OperatorPhone"] = "+48 22 000 00 00",
                    ["Legal:PrivacyEmail"] = "iod@rentspot.example.test"
                });
            });
        }
    }
}
