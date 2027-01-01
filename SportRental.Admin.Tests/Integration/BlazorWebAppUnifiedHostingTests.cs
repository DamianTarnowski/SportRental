using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using SportRental.Admin.Data;
using SportRental.Admin.Payments;
using SportRental.Shared.Legal;
using SportRental.Admin.Services.Guards;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Infrastructure.Migrations;
using SportRental.Shared.Models;
using SportRental.Shared.Time;
using Xunit;

namespace SportRental.Admin.Tests.Integration;

/// <summary>
/// Testy integracyjne zunifikowanego hostingu .NET 11 Blazor Web App (Static SSR + InteractiveAuto + InteractiveServer)
/// wykonywane na prawdziwej bazie PostgreSQL (zero mocków):
/// - czyste Static SSR bez obwodu SignalR na <c>/</c> i <c>/Account/Login</c>
/// - renderowanie SSR dla <c>/home</c>, <c>/terms</c>, <c>/privacy</c>, <c>/checkout/cancel</c>, <c>/not-found</c> z realnym odczytem danych prawnych operatora in-process
/// - prerendering <c>InteractiveAuto</c> dla <c>/products</c>, <c>/products/{id}</c> i <c>/reviews</c> z danymi z PostgreSQL oraz emisją markerów <c>auto</c>
/// - separacja przekierowań autoryzacyjnych (<c>/my-rentals</c>, <c>/profile</c>, <c>/account</c> -> <c>/login?returnUrl=...</c>, natomiast <c>/dashboard</c> -> <c>/Account/Login</c>)
/// - kompatybilność wsteczna tras <c>/_client/*</c> i ochrona przed open-redirect.
/// </summary>
[Collection("postgres")]
public sealed class BlazorWebAppUnifiedHostingTests(PostgresFixture pg)
{
    [Fact]
    public async Task DevelopmentProfile_ServesThePublicCatalogAndCreatesAnIsolatedDemoWithoutCloudServices()
    {
        await pg.ResetDataAsync();
        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString, "Development");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("http://localhost:5001"), AllowAutoRedirect = false
        });
        factory.Services.GetRequiredService<IWebHostEnvironment>().EnvironmentName.Should().Be("Development");
        (await client.GetAsync("/health")).StatusCode.Should().Be(HttpStatusCode.OK);
        var home = await client.GetStringAsync("/home");
        home.Should().Contain("action=\"products\"").And.Contain("id=\"gear-search\"");
        (await client.GetAsync("/images/outdoors/rentspot-768.webp")).StatusCode.Should().Be(HttpStatusCode.OK);
        var before = await client.GetFromJsonAsync<ProductsPagedResponse>("/api/products");
        var demo = await client.GetAsync("/Account/Demo");
        demo.StatusCode.Should().Be(HttpStatusCode.Redirect);
        demo.Headers.Location!.ToString().Should().Be("/");
        var entry = await client.GetAsync(demo.Headers.Location);
        entry.StatusCode.Should().Be(HttpStatusCode.Redirect);
        entry.Headers.Location!.ToString().Should().Contain("/dashboard");
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        var demoId = await db.Tenants.Where(t => t.IsDemo).Select(t => t.Id).SingleAsync();
        (await db.Products.AnyAsync(p => p.TenantId == demoId)).Should().BeTrue();
        var after = await client.GetFromJsonAsync<ProductsPagedResponse>("/api/products");
        after!.TotalCount.Should().Be(before!.TotalCount);
        after.Items.Should().NotContain(p => p.TenantId == demoId);
    }

    [Fact]
    public async Task StaticSsrPages_RenderPureServerHtmlWithoutSignalRCircuitOnLandingAndPartnerAuth()
    {
        await pg.ResetDataAsync();

        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        var rootResp = await client.GetAsync("/");
        rootResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var rootHtml = await rootResp.Content.ReadAsStringAsync();
        rootHtml.Should().Contain("Wynajem sprzętu sportowego");
        rootHtml.Should().Contain("href=\"/home\"");
        rootHtml.Should().NotContain("href=\"/_client/\"");
        // Pure Static SSR landing: brak markerów obwodu Blazor Server ani WASM
        rootHtml.Should().NotContain("\"type\":\"server\"");
        rootHtml.Should().NotContain("\"type\":\"auto\"");

        var partnerLoginResp = await client.GetAsync("/Account/Login");
        partnerLoginResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var partnerLoginHtml = await partnerLoginResp.Content.ReadAsStringAsync();
        partnerLoginHtml.Should().Contain("Panel partnera");
        partnerLoginHtml.Should().NotContain("\"type\":\"server\"");
        partnerLoginHtml.Should().NotContain("Identity cookie or Client JWT cookie");
        partnerLoginHtml.Should().NotContain("SmartDefaultAuth");

        // Statyczne podstrony prawne pobierają dane operatora przez ServerClientHttpHandler bez wyjścia na gniazdo TCP
        var termsResp = await client.GetAsync("/terms");
        termsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var termsHtml = WebUtility.HtmlDecode(await termsResp.Content.ReadAsStringAsync());
        termsHtml.Should().Contain("Regulamin korzystania z platformy RentSpot");
        termsHtml.Should().Contain("RentSpot Operator Test Sp. z o.o.");
        termsHtml.Should().Contain("kontakt@rentspot.example.test");

        var privacyResp = await client.GetAsync("/privacy");
        privacyResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var privacyHtml = WebUtility.HtmlDecode(await privacyResp.Content.ReadAsStringAsync());
        privacyHtml.Should().Contain("Polityka prywatności RentSpot");
        privacyHtml.Should().Contain("iod@rentspot.example.test");

        var cancelResp = await client.GetAsync("/checkout/cancel");
        cancelResp.StatusCode.Should().Be(HttpStatusCode.OK);
        WebUtility.HtmlDecode(await cancelResp.Content.ReadAsStringAsync()).Should().Contain("Płatność anulowana");

        var notFoundResp = await client.GetAsync("/not-found");
        notFoundResp.StatusCode.Should().Be(HttpStatusCode.OK);
        WebUtility.HtmlDecode(await notFoundResp.Content.ReadAsStringAsync()).Should().Contain("Strona nie znaleziona");
    }

    [Fact]
    public async Task InteractiveAutoPages_PrerenderRealPostgresData_AndEmitAutoComponentMarkers()
    {
        await pg.ResetDataAsync();

        var tenantId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var alternativeId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var rentalId = Guid.NewGuid();

        await using (var db = pg.CreateDbContext())
        {
            db.Tenants.Add(new Tenant
            {
                Id = tenantId,
                Name = "Tatrzańska Wypożyczalnia Pro"
            });
            db.CompanyInfos.Add(new CompanyInfo
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                Name = "Tatrzańska Wypożyczalnia Pro",
                Address = "ul. Krupówki 99",
                City = "Zakopane",
                PhoneNumber = "+48 500 700 900",
                Email = "zakopane@rentspot.example.test",
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            });
            db.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenantId,
                Name = "Narty Skiturowe Dynafit Radical 88",
                Sku = "DYN-RAD-88",
                Category = "Narty",
                Description = "Lekkie narty skiturowe z fokami w zestawie.",
                DailyPrice = 169m,
                HourlyPrice = 35m,
                AvailableQuantity = 5
            });
            db.Products.Add(new Product
            {
                Id = alternativeId, TenantId = tenantId, Name = "Narty rekreacyjne",
                Category = "Narty", Sku = "REC-88", DailyPrice = 120m,
                HourlyPrice = 30.50m, AvailableQuantity = 2
            });
            db.Customers.Add(new Customer
            {
                Id = customerId,
                TenantId = tenantId,
                FullName = "Anna Gąsienica",
                Email = "anna.gasienica@example.test",
                PhoneNumber = "+48501202303"
            });
            db.Rentals.Add(new Rental
            {
                Id = rentalId,
                TenantId = tenantId,
                CustomerId = customerId,
                StartDateUtc = DateTime.UtcNow.AddDays(-3),
                EndDateUtc = DateTime.UtcNow.AddDays(-2),
                TotalAmount = 169m,
                PaidAmount = 169m,
                Status = RentalStatus.Completed
            });
            db.RentalReviews.Add(new RentalReview
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                RentalId = rentalId,
                CustomerId = customerId,
                QualityScore = 10,
                PriceScore = 9,
                ServiceScore = 10,
                Comment = "Świetnie przygotowane krawędzie i szybkie wydanie sprzętu!",
                IsHidden = false,
                CreatedAtUtc = DateTime.UtcNow.AddDays(-1)
            });
            await db.SaveChangesAsync();
        }

        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        var productsResp = await client.GetAsync("/products");
        productsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var productsRawHtml = await productsResp.Content.ReadAsStringAsync();
        var productsHtml = WebUtility.HtmlDecode(productsRawHtml);
        productsHtml.Should().Contain("Narty Skiturowe Dynafit Radical 88");
        productsHtml.Should().Contain("Tatrzańska Wypożyczalnia Pro");
        productsHtml.Should().Contain("Odbiór: ul. Krupówki 99");
        productsRawHtml.Should().Contain("\"type\":\"auto\"");
        productsRawHtml.Should().Contain("_framework/blazor.web.js");

        var detailsResp = await client.GetAsync($"/products/{productId:D}");
        detailsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var detailsRawHtml = await detailsResp.Content.ReadAsStringAsync();
        var detailsHtml = WebUtility.HtmlDecode(detailsRawHtml);
        detailsHtml.Should().Contain("Narty Skiturowe Dynafit Radical 88");
        detailsHtml.Should().Contain("Lekkie narty skiturowe z fokami w zestawie.");
        detailsHtml.Should().Contain("ul. Krupówki 99");
        detailsRawHtml.Should().Contain("\"type\":\"auto\"");

        var pickup = PolishRentalTime.TodayLocal.AddDays(6).AddHours(9);
        var query = $"pickup={pickup:yyyy-MM-dd}T09%3A00&returnAt={pickup:yyyy-MM-dd}T12%3A00&tariff=hourly";
        var offers = WebUtility.HtmlDecode(await client.GetStringAsync($"/products/{productId:D}?{query}"));
        offers.Should().Contain("Dostępne w tym terminie").And.Contain("Narty rekreacyjne");
        offers.Should().Contain($"products/{alternativeId:D}?{query}").And.Contain("91,50 zł");
        var api = new SportRental.Shared.Services.ApiService(client);
        (await api.GetTenantLocationsAsync(tenantId)).Should().ContainSingle().Which.ProductCount.Should().Be(2);
        (await api.GetTenantLocationsAsync(Guid.NewGuid())).Should().BeEmpty();
        var mapFilter = new ProductFilterRequest
        {
            Search = "rekreacyjne", Category = "Narty", City = "Zakopane", TenantId = tenantId,
            MinPrice = 119.99m, MaxPrice = 120m, Available = true, Page = 2,
            Period = RentalPeriod.FromLocal(pickup, pickup.AddHours(3)) is RentalPeriod dateRange
                ? dateRange : throw new InvalidOperationException("Niepoprawny termin testowy.")
        };
        var pickupPoint = (await api.GetCatalogMapAsync(mapFilter)).Shops.Should().ContainSingle().Which;
        pickupPoint.TenantId.Should().Be(tenantId);
        pickupPoint.TenantName.Should().Be("Tatrzańska Wypożyczalnia Pro");
        pickupPoint.ProductCount.Should().Be(1);
        pickupPoint.AvailableCount.Should().Be(1);
        pickupPoint.MinimumPrice.Should().Be(120m);
        (await api.GetCatalogMapAsync(mapFilter with { Search = "sanki" })).Shops.Should().BeEmpty();
        (await client.GetAsync("/api/products/locations?pickup=invalid")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var mapPath = "/" + mapFilter.ToMapPath();
        var renderedMap = WebUtility.HtmlDecode(await client.GetStringAsync(mapPath));
        renderedMap.Should().Contain("Tatrzańska Wypożyczalnia Pro").And.Contain("120 zł za termin");
        renderedMap.Should().Contain((mapFilter with { Page = 1 }).ToCatalogPath());
        renderedMap.Should().Contain("Bez lokalizacji na mapie");

        // A normal GET, including one made without a script runtime, contains
        // actual offers. The enhanced request must not execute that read again.
        foreach (var target in new[] { mapPath, "/" + mapFilter.ToCatalogPath() })
        {
            using var navigation = new HttpRequestMessage(HttpMethod.Get, target);
            navigation.Headers.Accept.ParseAdd("text/html; blazor-enhanced-nav=on");
            using var response = await client.SendAsync(navigation);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var shell = await response.Content.ReadAsStringAsync();
            shell.Should().Contain("id=\"app\"").And.Contain("catalog-pickup");
            shell.Should().NotContain("data-shop=").And.NotContain("<article class=\"product-card\"");
        }

        var reviewsResp = await client.GetAsync("/reviews");
        reviewsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var reviewsRawHtml = await reviewsResp.Content.ReadAsStringAsync();
        var reviewsHtml = WebUtility.HtmlDecode(reviewsRawHtml);
        reviewsHtml.Should().Contain("Świetnie przygotowane krawędzie i szybkie wydanie sprzętu!");
        reviewsRawHtml.Should().Contain("\"type\":\"auto\"");

        var homeResp = await client.GetAsync("/home");
        homeResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var homeHtml = WebUtility.HtmlDecode(await homeResp.Content.ReadAsStringAsync());
        homeHtml.Should().Contain("Odkryj");
        homeHtml.Should().Contain("Przeglądaj sprzęt");
    }

    [Theory]
    [InlineData("/my-rentals", "/login?returnUrl=my-rentals")]
    [InlineData("/my-rentals/22222222-2222-2222-2222-222222222222", "/login?returnUrl=my-rentals%2F22222222-2222-2222-2222-222222222222")]
    [InlineData("/profile", "/login?returnUrl=profile")]
    [InlineData("/account", "/login?returnUrl=account")]
    public async Task ProtectedClientPages_ChallengeAnonymousRequestsToCustomerLogin_WhileAdminChallengesToPartnerLogin(
        string clientProtectedPath,
        string expectedCustomerLoginLocation)
    {
        await pg.ResetDataAsync();

        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        var clientChallenge = await client.GetAsync(clientProtectedPath);
        clientChallenge.StatusCode.Should().Be(HttpStatusCode.Redirect);
        clientChallenge.Headers.Location?.OriginalString.Should().Be(expectedCustomerLoginLocation);

        var adminChallenge = await client.GetAsync("/dashboard");
        adminChallenge.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var adminLocation = adminChallenge.Headers.Location?.IsAbsoluteUri == true
            ? adminChallenge.Headers.Location.PathAndQuery
            : adminChallenge.Headers.Location?.OriginalString;
        adminLocation.Should().StartWith("/Account/Login");
    }

    [Theory]
    [InlineData("/_client", "/home")]
    [InlineData("/_client/", "/home")]
    [InlineData("/_client/products?category=Narty", "/products?category=Narty")]
    [InlineData("/_client//evil.example", "/home")]
    public async Task LegacyClientUrls_RedirectCleanlyToUnifiedRoutes_AndRejectOpenRedirect(
        string legacyUrl,
        string expectedLocation)
    {
        await pg.ResetDataAsync();

        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        var resp = await client.GetAsync(legacyUrl);
        resp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        resp.Headers.Location?.OriginalString.Should().Be(expectedLocation);
    }

    [Fact]
    public async Task DemoEndpoint_SeedsPastTimestamps_AndConsistentRentalGuards()
    {
        await pg.ResetDataAsync();

        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        var demoResp = await client.GetAsync("/Account/Demo");
        demoResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var location = demoResp.Headers.Location?.IsAbsoluteUri == true
            ? demoResp.Headers.Location.PathAndQuery
            : demoResp.Headers.Location?.OriginalString;
        location.Should().Be("/");

        var setCookieHeaders = demoResp.Headers.TryGetValues("Set-Cookie", out var rawCookies)
            ? rawCookies
                .Select(c => c.Split(';', 2)[0])
                .Where(kv => !kv.EndsWith('='))
                .ToList()
            : [];
        setCookieHeaders.Should().NotBeEmpty("demo sign-in must issue an authentication cookie");

        using var rootReq = new HttpRequestMessage(HttpMethod.Get, "/");
        rootReq.Headers.Add("Cookie", string.Join("; ", setCookieHeaders));
        var rootResp = await client.SendAsync(rootReq);
        rootResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var rootLocation = rootResp.Headers.Location?.IsAbsoluteUri == true
            ? rootResp.Headers.Location.PathAndQuery
            : rootResp.Headers.Location?.OriginalString;
        rootLocation.Should().Be("/dashboard");

        var nowUtc = DateTime.UtcNow;
        await using var db = pg.CreateDbContext();
        var demoTenant = await db.Tenants.SingleAsync(t => t.IsDemo);
        demoTenant.PrimaryColorHex.Should().Be("#C83645");

        var rentals = await db.Rentals
            .AsNoTracking()
            .Where(r => r.TenantId == demoTenant.Id)
            .ToListAsync();

        rentals.Should().HaveCount(20);
        rentals.Should().OnlyContain(r => r.CreatedAtUtc <= nowUtc,
            "seeded demo reservations must never have CreatedAtUtc in the future");
        rentals.Should().OnlyContain(r => !r.PaidAtUtc.HasValue || r.PaidAtUtc.Value <= nowUtc,
            "seeded demo payments must never have PaidAtUtc in the future");

        var confirmed = rentals.Where(r => r.Status == RentalStatus.Confirmed).ToList();
        confirmed.Should().HaveCount(5);
        confirmed.Should().OnlyContain(r => RentalGuards.CanIssue(r),
            "confirmed demo rentals must be paid and have a real contract PDF so EquipmentHandling can issue them");

        var pending = rentals.Where(r => r.Status == RentalStatus.Pending).ToList();
        pending.Should().HaveCount(3);
        pending.Should().OnlyContain(r => !RentalGuards.IsRentalPaid(r) && !RentalGuards.CanIssue(r));

        // End-to-end verification of P1-1: /api/contracts/{id} redirects to a real generated PDF (not a dead link or 500)
        using var contractReq = new HttpRequestMessage(HttpMethod.Get, $"/api/contracts/{confirmed[0].Id}");
        contractReq.Headers.Add("Cookie", string.Join("; ", setCookieHeaders));
        var contractRedirectResp = await client.SendAsync(contractReq);
        contractRedirectResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var pdfUrl = contractRedirectResp.Headers.Location?.OriginalString;
        pdfUrl.Should().NotBeNullOrWhiteSpace();
        pdfUrl.Should().StartWith("/api/private-files/");

        var pdfFileResp = await client.GetAsync(pdfUrl);
        pdfFileResp.StatusCode.Should().Be(HttpStatusCode.OK);
        pdfFileResp.Headers.CacheControl?.NoStore.Should().BeTrue();
        var pdfBytes = await pdfFileResp.Content.ReadAsByteArrayAsync();
        pdfBytes.Length.Should().BeGreaterThan(500);
        System.Text.Encoding.ASCII.GetString(pdfBytes, 0, 5).Should().Be("%PDF-");

        // Bezpośredni anonimowy odczyt spod publicznego /files/contracts/* musi być zablokowany (404)
        var rawPublicProbe = await client.GetAsync($"/files/{confirmed[0].ContractUrl}");
        rawPublicProbe.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task RebookHolds_RefusalPreservesBothRowsAndConcurrentChangesHaveOneWinner()
    {
        await pg.ResetDataAsync();
        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var db = pg.CreateDbContext();
        var tenant = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var pickup = PolishRentalTime.TodayLocal.AddDays(10).AddHours(9);
        var start = PolishRentalTime.ToUtc(pickup);
        var session = Guid.NewGuid().ToString("N");
        db.Tenants.Add(new Tenant { Id = tenant, Name = "Pracownia nart" });
        foreach (var id in new[] { first, second })
            db.Products.Add(new Product { Id = id, TenantId = tenant, Sku = id.ToString("N"), Name = "Narty",
                AvailableQuantity = 2, DailyPrice = 80m, HourlyPrice = 15m });
        await db.SaveChangesAsync();

        async Task<Guid> Reserve(Guid productId)
        {
            var response = await client.PostAsJsonAsync("/api/holds", new CreateHoldRequest
            {
                ProductId = productId, SessionId = session, Quantity = 2,
                StartDateUtc = start, EndDateUtc = start.AddHours(5)
            });
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            return (await response.Content.ReadFromJsonAsync<CreateHoldResponse>())!.Id;
        }

        var firstHold = await Reserve(first);
        var secondHold = await Reserve(second);
        var desired = new RebookHoldsRequest(start.AddHours(1), start.AddHours(4), RentalTypeDto.Hourly, session,
            [new(first, 1, firstHold), new(second, 2, secondHold)]);
        var shortage = desired with { Items = [new(first, 1, firstHold), new(second, 3, secondHold)] };
        var declined = await client.PostAsJsonAsync("/api/holds/rebook", shortage);
        declined.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var unchanged = await db.ReservationHolds.AsNoTracking().ToListAsync();
        unchanged.Select(h => h.Id).Should().BeEquivalentTo([firstHold, secondHold]);
        unchanged.Should().OnlyContain(h => h.Quantity == 2 && h.StartDateUtc == start && h.EndDateUtc == start.AddHours(5));

        var commands = new[] { desired, desired with { OperationId = Guid.NewGuid() } };
        var results = await Task.WhenAll(commands.Select(command => client.PostAsJsonAsync("/api/holds/rebook", command)));
        results.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
        var updated = await results.Single(r => r.IsSuccessStatusCode).Content.ReadFromJsonAsync<RebookedHolds>();
        var rows = await db.ReservationHolds.AsNoTracking().ToListAsync();
        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(h => h.StartDateUtc == desired.StartDateUtc && h.EndDateUtc == desired.EndDateUtc);
        rows.Select(h => h.Id).Should().BeEquivalentTo(updated!.Items.Select(i => i.HoldId));
        rows.Select(h => h.Id).Should().NotIntersectWith([firstHold, secondHold]);
        rows.Single(h => h.ProductId == first).Quantity.Should().Be(1);
        rows.Single(h => h.ProductId == second).Quantity.Should().Be(2);
        var winningCommand = commands[Array.FindIndex(results, r => r.IsSuccessStatusCode)];
        var replay = await client.PostAsJsonAsync("/api/holds/rebook", winningCommand);
        replay.StatusCode.Should().Be(HttpStatusCode.OK);
        var repeated = await replay.Content.ReadFromJsonAsync<RebookedHolds>();
        repeated!.Items.Should().BeEquivalentTo(updated.Items);
        repeated.ExpiresAtUtc.Should().BeCloseTo(updated.ExpiresAtUtc, TimeSpan.FromMilliseconds(1));
        (await db.ReservationHolds.CountAsync()).Should().Be(2);

        var query = $"pickup={RentalPeriod.Format(pickup.AddHours(1))}&returnAt={RentalPeriod.Format(pickup.AddHours(4))}";
        var page = await client.GetFromJsonAsync<ProductsPagedResponse>($"/api/products?{query}&available=true&pageSize=1");
        page!.TotalCount.Should().Be(1);
        var remaining = page.Items.Should().ContainSingle().Subject;
        remaining.Id.Should().Be(first);
        remaining.AvailableQuantity.Should().Be(1);
    }

    [Fact]
    public async Task RebookHolds_DoesNotChangeAnOrderWithPendingPayment()
    {
        await pg.ResetDataAsync();
        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var db = pg.CreateDbContext();
        var tenant = Guid.NewGuid();
        var product = Guid.NewGuid();
        var start = PolishRentalTime.ToUtc(PolishRentalTime.TodayLocal.AddDays(5).AddHours(10));
        var hold = new ReservationHold
        {
            Id = Guid.NewGuid(), ProductId = product, TenantId = tenant, SessionId = Guid.NewGuid().ToString("N"),
            Quantity = 1, StartDateUtc = start, EndDateUtc = start.AddHours(6), ExpiresAtUtc = DateTime.UtcNow.AddMinutes(40)
        };
        db.Tenants.Add(new Tenant { Id = tenant, Name = "Rowerownia" });
        db.Products.Add(new Product { Id = product, TenantId = tenant, Sku = "ROWER", Name = "Rower", DailyPrice = 90m });
        db.ReservationHolds.Add(hold);
        var pendingSession = Guid.NewGuid();
        db.CheckoutSessions.Add(new CheckoutSession
        {
            Id = pendingSession, CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = hold.ExpiresAtUtc,
            IdempotencyKey = Guid.NewGuid().ToString("N"),
            PayloadJson = System.Text.Json.JsonSerializer.Serialize(new SportRental.Admin.Payments.CheckoutRentalPayload { HoldIds = [hold.Id] })
        });
        db.CheckoutSessions.Add(new CheckoutSession
        {
            Id = Guid.NewGuid(), CreatedAtUtc = DateTime.UtcNow, ExpiresAtUtc = hold.ExpiresAtUtc,
            IdempotencyKey = Guid.NewGuid().ToString("N"), PayloadJson = "invalid historical row"
        });
        await db.SaveChangesAsync();

        // A reservation that was open during the upgrade is protected as well.
        var backfill = new BindCheckoutAndHoldRebooking().UpOperations.OfType<SqlOperation>().Single();
        await db.Database.ExecuteSqlRawAsync(backfill.Sql);
        (await db.ReservationHolds.AsNoTracking().SingleAsync()).CheckoutSessionId.Should().Be(pendingSession);

        var response = await client.PostAsJsonAsync("/api/holds/rebook",
            new RebookHoldsRequest(start, start.AddHours(2), RentalTypeDto.Daily, hold.SessionId, [new(product, 1, hold.Id)]));
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("error")
            .GetString().Should().Contain("Trwa płatność");
        (await db.ReservationHolds.AsNoTracking().SingleAsync()).EndDateUtc.Should().Be(start.AddHours(6));
        var refresh = await client.PostAsync($"/api/holds/{hold.Id:D}/refresh?sessionId={hold.SessionId}", null);
        refresh.StatusCode.Should().Be(HttpStatusCode.OK);
        var delete = await client.DeleteAsync($"/api/holds/{hold.Id:D}?sessionId={hold.SessionId}");
        delete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await db.ReservationHolds.AsNoTracking().SingleAsync()).ExpiresAtUtc
            .Should().BeCloseTo(hold.ExpiresAtUtc, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task CheckoutClaims_AreIdempotentAndRejectOverlappingOrdersAndChangedQuotes()
    {
        await pg.ResetDataAsync();
        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString);
        using var scope = factory.Services.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
        await using var db = pg.CreateDbContext();
        var tenant = Guid.NewGuid();
        var start = PolishRentalTime.ToUtc(PolishRentalTime.TodayLocal.AddDays(6).AddHours(10));
        db.Tenants.Add(new Tenant { Id = tenant, Name = "Narty i sprzęt" });
        foreach (var name in new[] { "Narty", "Kask" })
        {
            var id = Guid.NewGuid();
            db.Products.Add(new Product { Id = id, TenantId = tenant, Sku = name, Name = name, DailyPrice = 80m });
            db.ReservationHolds.Add(new ReservationHold
            {
                Id = Guid.NewGuid(), ProductId = id, TenantId = tenant, Quantity = 1,
                StartDateUtc = start, EndDateUtc = start.AddHours(3), ExpiresAtUtc = DateTime.UtcNow.AddMinutes(10)
            });
        }
        await db.SaveChangesAsync();
        var holds = await db.ReservationHolds.AsNoTracking().OrderBy(h => h.Id).ToArrayAsync();
        var customer = Guid.NewGuid();
        CheckoutRentalPayload Quote(params Guid[] ids) => new()
        {
            Customer = new CheckoutCustomerSnapshot { CustomerId = customer },
            HoldIds = [.. ids], IdempotencyKey = CheckoutIdempotencyKey.Create(customer, ids),
            TotalAmount = 80m * ids.Length
        };
        var first = Quote(holds[0].Id);
        var initial = await CheckoutReservations.ClaimAsync(dbFactory, first, [holds[0]], null, default);
        var busy = await CheckoutReservations.ClaimAsync(dbFactory, first, [holds[0]], null, default);
        Assert.True(busy is ReservationRefused);
        var checkout = initial is CheckoutSession opened ? opened : throw new InvalidOperationException();
        var link = await CheckoutProviderState.RecordAsync(dbFactory, checkout.Id, new Stripe.Checkout.Session
        {
            Id = "cs_example_active", Url = "https://checkout.example.test/active",
            Status = "open", PaymentStatus = "unpaid", ExpiresAt = DateTime.UtcNow.AddMinutes(35)
        });
        Assert.True(link is CheckoutSessionResponse { SessionId: "cs_example_active" });
        var same = await CheckoutReservations.ClaimAsync(dbFactory, first, [holds[0]], null, default);
        Assert.True(initial is CheckoutSession order && same is CheckoutSession repeated && order.Id == repeated.Id);

        var changed = await CheckoutReservations.ClaimAsync(dbFactory,
            first with { TotalAmount = first.TotalAmount + 1m }, [holds[0]], null, default);
        var overlap = await CheckoutReservations.ClaimAsync(dbFactory, Quote(holds[0].Id, holds[1].Id), holds, null, default);
        Assert.True(changed is ReservationRefused);
        Assert.True(overlap is ReservationRefused);
        var only = await db.CheckoutSessions.AsNoTracking().SingleAsync();
        var after = await db.ReservationHolds.AsNoTracking().OrderBy(h => h.Id).ToArrayAsync();
        after[0].CheckoutSessionId.Should().Be(only.Id);
        after[0].ExpiresAtUtc.Should().Be(only.ExpiresAtUtc);
        after[1].CheckoutSessionId.Should().BeNull();
        after[1].ExpiresAtUtc.Should().Be(holds[1].ExpiresAtUtc);
        System.Text.Json.JsonSerializer.Deserialize<CheckoutRentalPayload>(only.PayloadJson)!.TotalAmount.Should().Be(80m);

        var complete = await CheckoutProviderState.RecordAsync(dbFactory, checkout.Id, new Stripe.Checkout.Session
        {
            Id = "cs_example_active", Status = "complete", PaymentStatus = "unpaid",
            Url = "https://checkout.example.test/already-completed", ExpiresAt = DateTime.UtcNow.AddMinutes(25)
        });
        Assert.True(complete is ReservationRefused);
        (await db.ReservationHolds.AsNoTracking().SingleAsync(h => h.Id == holds[0].Id))
            .CheckoutSessionId.Should().Be(checkout.Id);
        await CheckoutProviderState.EndUnpaidAsync(dbFactory, "cs_example_active", CheckoutProviderState.Failed, default);
        await CheckoutProviderState.EndUnpaidAsync(dbFactory, "cs_example_active", CheckoutProviderState.Failed, default);
        (await db.ReservationHolds.AsNoTracking().SingleAsync(h => h.Id == holds[0].Id))
            .CheckoutSessionId.Should().BeNull();
        var next = await CheckoutReservations.ClaimAsync(dbFactory, first, [holds[0]], null, default);
        Assert.True(next is CheckoutSession replacement &&
                    replacement.Id != checkout.Id && replacement.IdempotencyKey != checkout.IdempotencyKey);
    }

    [Fact]
    public async Task CheckoutAndRebooking_CannotBothClaimTheSameUnits()
    {
        await pg.ResetDataAsync();
        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await using var db = pg.CreateDbContext();
        var tenant = Guid.NewGuid();
        var product = Guid.NewGuid();
        var start = PolishRentalTime.ToUtc(PolishRentalTime.TodayLocal.AddDays(12).AddHours(9));
        db.Tenants.Add(new Tenant { Id = tenant, Name = "Przystań" });
        db.Products.Add(new Product { Id = product, TenantId = tenant, Sku = "SUP", Name = "Deska", DailyPrice = 80m });
        await db.SaveChangesAsync();
        var session = Guid.NewGuid().ToString("N");
        var created = await client.PostAsJsonAsync("/api/holds", new CreateHoldRequest
        {
            ProductId = product, StartDateUtc = start, EndDateUtc = start.AddHours(6), SessionId = session
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var checkedHold = await db.ReservationHolds.AsNoTracking().SingleAsync();
        var payload = new CheckoutRentalPayload { HoldIds = [checkedHold.Id], IdempotencyKey = Guid.NewGuid().ToString("N") };
        using var scope = factory.Services.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
        var rebook = client.PostAsJsonAsync("/api/holds/rebook", new RebookHoldsRequest(
            start.AddHours(1), start.AddHours(3), RentalTypeDto.Daily, session, [new(product, 1, checkedHold.Id)]));
        var claim = CheckoutReservations.ClaimAsync(dbFactory, payload, [checkedHold], null, default);
        await Task.WhenAll(claim, rebook);
        var checkout = await claim;
        var revision = await rebook;
        var after = await db.ReservationHolds.AsNoTracking().SingleAsync();
        if (checkout is CheckoutSession order)
        {
            revision.StatusCode.Should().Be(HttpStatusCode.Conflict);
            after.Id.Should().Be(checkedHold.Id);
            after.CheckoutSessionId.Should().Be(order.Id);
            after.ExpiresAtUtc.Should().BeAfter(checkedHold.ExpiresAtUtc);
        }
        else
        {
            Assert.True(checkout is ReservationRefused);
            revision.StatusCode.Should().Be(HttpStatusCode.OK);
            after.Id.Should().NotBe(checkedHold.Id);
            after.CheckoutSessionId.Should().BeNull();
            (await db.CheckoutSessions.CountAsync()).Should().Be(0);
        }
    }

    [Fact]
    public async Task ProfileAndCheckout_CompetingEditsKeepTheWinnerAndLeaveStoredBillingIntact()
    {
        await pg.ResetDataAsync();
        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var guest = await client.PostAsJsonAsync("/api/auth/guest-session", new
        {
            FullName = "Jan Testowy", Email = "profile@example.test", PhoneNumber = "+48500600700",
            CompanyName = "Wypożyczalnia Testowa", Nip = "PL 526 104 08 28"
        });
        guest.StatusCode.Should().Be(HttpStatusCode.OK);
        var created = await guest.Content.ReadFromJsonAsync<SportRental.Shared.Services.GuestSessionResult>();
        var resource = $"/api/customers/{created!.CustomerId:D}";
        var before = (await client.GetFromJsonAsync<CustomerDto>(resource))!;
        var original = CustomerProfileSnapshot.From(before);

        Task<HttpResponseMessage> EditAsync(string address) => client.PutAsJsonAsync(resource, new CreateCustomerRequest
        {
            FullName = before.FullName, PhoneNumber = before.PhoneNumber, Email = before.Email,
            ExpectedProfile = original, Address = address, KeepInvoiceDetails = true
        });
        var writes = await Task.WhenAll(EditAsync("Leśna 1"), EditAsync("Morska 5"));
        writes.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
        var refusal = writes.Single(r => r.StatusCode == HttpStatusCode.Conflict);
        (await refusal.Content.ReadAsStringAsync()).Should().Contain(CustomerProfileSnapshot.ConflictCode);
        var winner = (await writes.Single(r => r.IsSuccessStatusCode).Content.ReadFromJsonAsync<CustomerDto>())!;
        winner.Address.Should().BeOneOf("Leśna 1", "Morska 5");
        winner.Nip.Should().Be("5261040828");
        winner.CompanyName.Should().Be(original.CompanyName);
        var verify = (await client.GetFromJsonAsync<CustomerDto>(resource))!;
        CustomerProfileSnapshot.From(verify).Should().Be(CustomerProfileSnapshot.From(winner));

        // An intentional change on the profile page may clear the company's saved defaults.
        using var clear = await client.PutAsJsonAsync(resource, new CreateCustomerRequest
        {
            FullName = winner.FullName, PhoneNumber = winner.PhoneNumber, Email = winner.Email,
            Address = winner.Address, ExpectedProfile = CustomerProfileSnapshot.From(winner)
        });
        clear.StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = (await client.GetFromJsonAsync<CustomerDto>(resource))!;
        saved.CompanyName.Should().BeNull();
        saved.Nip.Should().BeNull();
        saved.Address.Should().Be(winner.Address);

        // An older checkout updating only the contact must neither restore
        // the old company nor reject a change solely to the saved tax details.
        using var contactOnly = await client.PutAsJsonAsync(resource, new CreateCustomerRequest
        {
            FullName = winner.FullName, PhoneNumber = winner.PhoneNumber, Email = winner.Email,
            Address = "Rynek 5", ExpectedProfile = CustomerProfileSnapshot.From(winner), KeepInvoiceDetails = true
        });
        contactOnly.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = (await client.GetFromJsonAsync<CustomerDto>(resource))!;
        after.Address.Should().Be("Rynek 5");
        after.CompanyName.Should().BeNull();
        after.Nip.Should().BeNull();
    }

    [Fact]
    public async Task OptInCatalog_ShowsBothSampleShopsAndAllowsRealHoldsAndQuotesButNoCheckout()
    {
        await pg.ResetDataAsync();
        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString, "Development", samples: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var catalog = (await client.GetFromJsonAsync<ProductsPagedResponse>("/api/products"))!;
        catalog.TotalCount.Should().Be(8);
        catalog.Items.Select(item => item.TenantId).Distinct().Should().HaveCount(2);
        catalog.Items.Should().OnlyContain(item => SampleCatalog.IsSample(item.TenantId));
        var skis = catalog.Items.Single(item => item.Name == "Narty zjazdowe Sport 165");
        skis.AvailableQuantity.Should().Be(1);
        skis.DailyPrice.Should().Be(115m);
        skis.HourlyPrice.Should().Be(40m);
        foreach (var category in new[] { "Rower", "Rowery" })
        {
            var bikes = (await client.GetFromJsonAsync<ProductsPagedResponse>($"/api/products?category={category}"))!;
            bikes.TotalCount.Should().Be(2);
            bikes.Items.Select(p => p.TenantId).Distinct().Should().HaveCount(2);
        }
        var pickup = PolishRentalTime.TodayLocal.AddDays(3).AddHours(9);
        var start = PolishRentalTime.ToUtc(pickup);
        var end = start.AddHours(3);
        var session = Guid.NewGuid().ToString("N");
        var hold = await client.PostAsJsonAsync("/api/holds", new CreateHoldRequest
        {
            ProductId = skis.Id, SessionId = session, Quantity = 1, StartDateUtc = start, EndDateUtc = end
        });
        hold.StatusCode.Should().Be(HttpStatusCode.Created);
        var holdId = (await hold.Content.ReadFromJsonAsync<CreateHoldResponse>())!.Id;
        var quoted = await client.PostAsJsonAsync("/api/payments/quote", new PaymentQuoteRequest
        {
            StartDateUtc = start, EndDateUtc = end, Items = [new() { ProductId = skis.Id, Quantity = 1 }]
        });
        quoted.StatusCode.Should().Be(HttpStatusCode.OK);
        var quote = (await quoted.Content.ReadFromJsonAsync<PaymentQuoteResponse>())!;
        quote.IsPreview.Should().BeTrue();
        quote.Tenants.Single().IsPreview.Should().BeTrue();
        quote.TotalAmount.Should().Be(115m);
        quote.DepositAmount.Should().Be(34.50m);

        var email = "test-katalog@example.test";
        var guest = await client.PostAsJsonAsync("/api/auth/guest-session", new
        {
            FullName = "Jan Testowy", Email = email, PhoneNumber = "+48500600700"
        });
        guest.StatusCode.Should().Be(HttpStatusCode.OK);
        List<CheckoutItem> items = [new(skis.Id, 1, holdId)];
        var rejected = await client.PostAsJsonAsync("/api/checkout/create-session", new CreateCheckoutSessionRequest(
            start, end, items, email, HoldSessionId: session, AcceptedTermsVersion: LegalDocumentVersions.Terms,
            AcknowledgedPrivacyVersion: LegalDocumentVersions.Privacy,
            RentalGroups: [new(skis.TenantId, start, end, items, AcceptedRegulationsHash: quote.Tenants.Single().RentalTerms.ContentHash)],
            ExpectedPrice: CheckoutPrice.From(quote)));
        rejected.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await rejected.Content.ReadAsStringAsync()).Should().Contain("checkout.preview_only");
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        (await db.CheckoutSessions.CountAsync()).Should().Be(0);
        (await db.ReservationHolds.SingleAsync(h => h.Id == holdId)).CheckoutSessionId.Should().BeNull();

        // Koszyk pyta o płatność bez logowania, bo klient mógł zamknąć stronę potwierdzenia. Zwrócona, porzucona ani odrzucona płatność nie opróżnia koszyka.
        CheckoutSession Session(bool processed, DateTime? refunded = null, string? failure = null) => new()
        {
            Id = Guid.NewGuid(), IdempotencyKey = Guid.NewGuid().ToString("N"), PayloadJson = "{}", CreatedAtUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(30), IsProcessed = processed, RefundedAtUtc = refunded, FailureReason = failure
        };
        var paid = new[] { Session(true), Session(true, failure: "Chwilowy błąd zapisu, poprawiony przy drugiej próbie") };
        CheckoutSession[] unpaid = [Session(false), Session(true, DateTime.UtcNow), Session(true, failure: CheckoutProviderState.Expired), Session(true, failure: CheckoutProviderState.Failed)];
        db.CheckoutSessions.AddRange([.. paid, .. unpaid]);
        await db.SaveChangesAsync();
        foreach (var (reference, expected) in paid.Select(s => (s.Id, true)).Concat(unpaid.Select(s => (s.Id, false))).Append((Guid.NewGuid(), false)))
            (await client.GetFromJsonAsync<bool>($"/api/checkout/paid/{reference}")).Should().Be(expected);
    }

    [Fact]
    public async Task SampleProfile_DoesNotReseedAnExistingCatalogOrApplyOutsideDevelopment()
    {
        await pg.ResetDataAsync();
        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString, "Testing", samples: true);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        (await client.GetFromJsonAsync<ProductsPagedResponse>("/api/products"))!.TotalCount.Should().Be(0);

        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        var owner = Guid.NewGuid();
        var product = new Product { Id = Guid.NewGuid(), TenantId = owner, Name = "Własny rower", Sku = "BIKE", DailyPrice = 77m };
        db.Tenants.Add(new Tenant { Id = owner, Name = "Mój punkt" });
        db.Products.Add(product);
        await db.SaveChangesAsync();
        await using var preview = new UnifiedWebAppFactory(pg.ConnectionString, "Development", samples: true);
        using var second = preview.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var current = (await second.GetFromJsonAsync<ProductsPagedResponse>("/api/products"))!;
        current.TotalCount.Should().Be(1);
        current.Items.Single().Id.Should().Be(product.Id);
        current.Items.Single().DailyPrice.Should().Be(77m);
        (await db.Tenants.AsNoTracking().Select(t => t.Id).ToListAsync()).Should().NotContain(id => SampleCatalog.IsSample(id));
    }

    [Fact]
    public async Task ExampleCatalog_StartingTwiceAfterAPrivateDemoCreatesOnlyOnePublicSet()
    {
        await pg.ResetDataAsync();
        await using var factory = new UnifiedWebAppFactory(pg.ConnectionString, "Development");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
        });
        (await client.GetAsync("/Account/Demo")).StatusCode.Should().Be(HttpStatusCode.Redirect);
        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
        var environment = factory.Services.GetRequiredService<IWebHostEnvironment>();
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Samples:Catalog"] = "true"
        }).Build();

        var results = await Task.WhenAll(SampleCatalog.TrySeedAsync(dbFactory, environment, settings),
            SampleCatalog.TrySeedAsync(dbFactory, environment, settings));
        results.Count(created => created).Should().Be(1);
        await using var db = pg.CreateDbContext().EnableSystemCrossTenantAccess();
        var demoId = (await db.Tenants.SingleAsync(t => t.IsDemo)).Id;
        (await db.Products.AnyAsync(p => p.TenantId == demoId)).Should().BeTrue();
        var catalog = (await client.GetFromJsonAsync<ProductsPagedResponse>("/api/products"))!;
        catalog.TotalCount.Should().Be(8);
        catalog.Items.Should().OnlyContain(p => p.TenantId != demoId && SampleCatalog.IsSample(p.TenantId));
        (await SampleCatalog.TrySeedAsync(dbFactory, environment, settings)).Should().BeFalse();
    }

    private sealed class UnifiedWebAppFactory(string connectionString, string environment = "Testing", bool samples = false) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("Samples:Catalog", samples.ToString());
            if (environment == "Development")
            {
                builder.UseSetting("ConnectionStrings:DefaultConnection", connectionString);
                builder.UseSetting("Storage:Provider", "AppData");
                builder.UseSetting("KeyVault:Url", "");
            }
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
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
