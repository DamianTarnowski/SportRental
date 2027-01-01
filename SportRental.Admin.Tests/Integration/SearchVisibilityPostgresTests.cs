using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SportRental.Admin.Services;
using SportRental.Admin.Services.Ai;
using SportRental.Admin.Services.Chat;
using SportRental.Admin.Services.Concurrency;
using SportRental.Admin.Services.Visibility;
using SportRental.Admin.Tests.Integration.Infrastructure;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Services;
using SportRental.Shared.Time;

namespace SportRental.Admin.Tests.Integration;

[Collection("postgres")]
[Trait("Category", "KombajnIntegration")]
public sealed class SearchVisibilityPostgresTests(PostgresFixture pg)
{
    private const string Site = "https://rentspot.test";
    private readonly Guid _shop = Guid.NewGuid();
    private readonly Guid _skis = Guid.NewGuid();
    private readonly Guid _wax = Guid.NewGuid();
    private readonly Guid _demo = Guid.NewGuid();
    private readonly Guid _demoSkis = Guid.NewGuid();

    [Theory]
    [InlineData("/api/goods?search=%00")]
    [InlineData("/api/products?search=narty%00")]
    [InlineData("/products?search=%00")]
    public async Task NulCharacterInTheAddressIsAWrongQuestionNotAFailure(string path)
    {
        using var errors = new ErrorLog();
        using var app = new App(pg.ConnectionString, errors: errors);
        using var web = app.Browser();

        using var answer = await web.GetAsync(path);

        answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        errors.Seen.Should().BeEmpty();
    }

    [Theory]
    [InlineData("/nie-ma-takiej-strony")]
    [InlineData("/wypozyczalnie/nie-ma-00000000")]
    public async Task WrongAddressShowsAPageToPeopleAndOnlyTheCodeToPrograms(string path)
    {
        await SeedAsync(visible: true);
        using var app = new App(pg.ConnectionString);
        using var client = app.Browser();
        using var person = new HttpRequestMessage(HttpMethod.Get, path) { Headers = { { "Accept", "text/html,application/xhtml+xml" } } };

        var page = await client.SendAsync(person);
        var api = await client.GetAsync("/api/nie-ma");

        page.StatusCode.Should().Be(HttpStatusCode.NotFound);
        WebUtility.HtmlDecode(await page.Content.ReadAsStringAsync()).Should().Contain("Strona nie znaleziona").And.Contain("Katalog produktów");
        api.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await api.Content.ReadAsStringAsync()).Should().NotContain("<html");
    }

    [Fact]
    public async Task VisibleShopPageShowsTheOfferAndDescribesTheSameFactsForSearchEngines()
    {
        await SeedAsync(visible: true);
        using var app = new App(pg.ConnectionString);
        using var client = app.Browser();

        var html = await client.GetStringAsync(ShopPath);

        WebUtility.HtmlDecode(html).Should().Contain("Narty Atomic Redster").And.Contain("60 zł").And.Contain("Wosk uniwersalny").And.Contain("+48 600 700 800")
            .And.Contain("Słoneczna 5, 76-150 Wicie").And.Contain("09:00–17:00");
        html.Should().Contain($"<link rel=\"canonical\" href=\"{Site}{ShopPath}\"").And.NotContain("content=\"noindex\"");
        Regex.Count(html, "<meta name=\"description\"").Should().Be(1);

        var shop = Data(html).Single(node => (string?)node["@type"] == "SportingGoodsStore");
        ((string?)shop["name"]).Should().Be("Narty Wicie");
        ((string?)shop["telephone"]).Should().Be("+48 600 700 800");
        ((string?)shop["address"]!["streetAddress"]).Should().Be("Słoneczna 5");
        ((string?)shop["address"]!["addressLocality"]).Should().Be("Wicie");
        shop["openingHoursSpecification"]!.AsArray().Should().ContainSingle()
            .Which!["dayOfWeek"]!.AsArray().Should().HaveCount(6, "w niedzielę jest zamknięte");
        ((string?)shop["aggregateRating"]!["reviewCount"]?.ToString()).Should().Be("1");
        var offers = shop["makesOffer"]!.AsArray();
        offers.Should().HaveCount(2);
        offers[0]!["price"].Should().BeNull("stawka dzienna nie może wyglądać jak cena sprzedaży");
        ((string?)offers[0]!["businessFunction"]).Should().EndWith("LeaseOut");
        ((string?)offers[0]!["priceSpecification"]![0]!["price"]).Should().Be("60");
        ((string?)offers[1]!["price"]).Should().Be("59.9");
    }

    [Fact]
    public async Task ShopWithoutTheOwnersDecisionWorksFromALinkButIsNotOfferedToSearchEngines()
    {
        await SeedAsync(visible: null);
        using var app = new App(pg.ConnectionString);
        using var client = app.Browser();

        var page = await client.GetAsync(ShopPath);
        var html = await page.Content.ReadAsStringAsync();
        var sitemap = await client.GetStringAsync("/sitemap.xml");

        page.StatusCode.Should().Be(HttpStatusCode.OK);
        html.Should().Contain("Narty Atomic Redster").And.Contain("<meta name=\"robots\" content=\"noindex\"").And.NotContain("application/ld+json");
        sitemap.Should().NotContain("/wypozyczalnie/").And.Contain($"/products/{_skis}</loc>", "katalog działa jak dotąd");
    }

    [Theory]
    [InlineData("?1", "product-mobile-card", "product-mobile-title")]
    [InlineData("?0", "product-card", "product-details-title")]
    public async Task FirstPictureHasTheLayoutOfThisDeviceAndTheSameLinks(string mobile, string card, string title)
    {
        await SeedAsync(visible: true);
        using var app = new App(pg.ConnectionString);
        using var client = app.Browser();
        client.DefaultRequestHeaders.Add("Sec-CH-UA-Mobile", mobile);

        var catalog = await client.GetStringAsync("/products?search=Redster");
        var details = await client.GetStringAsync($"/products/{_skis}");

        catalog.Should().Contain($"class=\"{card}\"").And.Contain($"href=\"products/{_skis}");
        details.Should().Contain($"class=\"{title}\"").And.Contain($"href=\"{ShopPath[1..]}\"");
    }

    [Fact]
    public async Task HiddenShopLeavesTheSitemapTogetherWithItsWholeOffer()
    {
        await SeedAsync(visible: false);
        using var app = new App(pg.ConnectionString);
        using var client = app.Browser();

        var sitemap = await client.GetStringAsync("/sitemap.xml");

        sitemap.Should().NotContain(_skis.ToString()).And.NotContain(_wax.ToString()).And.NotContain("/wypozyczalnie/");
        (await client.GetStringAsync($"/products/{_skis}")).Should().Contain("content=\"noindex\"");
        (await client.GetStringAsync($"/goods/{_wax}")).Should().Contain("content=\"noindex\"");
        (await client.GetStringAsync("/wypozyczalnie")).Should().NotContain("Narty Wicie");
    }

    [Fact]
    public async Task SitemapListsTheVisibleShopItsGearAndGoodsButNeverADemo()
    {
        await SeedAsync(visible: true);
        using var app = new App(pg.ConnectionString);
        using var client = app.Browser();

        var sitemap = await client.GetStringAsync("/sitemap.xml");

        sitemap.Should().Contain($"<loc>{Site}{ShopPath}</loc>").And.Contain($"<loc>{Site}/products/{_skis}</loc>")
            .And.Contain($"<loc>{Site}/goods/{_wax}</loc>").And.Contain($"<loc>{Site}/wypozyczalnie</loc>").And.Contain("<lastmod>2026-12-20</lastmod>");
        sitemap.Should().NotContain(_demo.ToString()[..8]).And.NotContain(_demoSkis.ToString());
        (await client.GetAsync($"/{ShopLink.Path(_demo, "Sklep demo", "Zakopane")}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task OldShopAddressRedirectsPermanentlyAndUnknownPagesAre404()
    {
        await SeedAsync(visible: true);
        using var app = new App(pg.ConnectionString);
        using var client = app.Browser();

        var moved = await client.GetAsync($"/{ShopLink.Path(_shop, "Dawna nazwa", "Darłowo")}?utm_source=chatgpt.com");

        moved.StatusCode.Should().Be(HttpStatusCode.MovedPermanently);
        moved.Headers.Location!.ToString().Should().Be($"{ShopPath}?utm_source=chatgpt.com");
        foreach (var missing in new[] { "/wypozyczalnie/nie-ma-00000000", "/wypozyczalnie/abc", $"/goods/{Guid.NewGuid()}", $"/products/{Guid.NewGuid()}", $"/products/{_demoSkis}" })
            (await client.GetAsync(missing)).StatusCode.Should().Be(HttpStatusCode.NotFound, missing);
    }

    [Fact]
    public async Task GoodsAreReadableWithoutRunningScriptsAndCarryThePrice()
    {
        await SeedAsync(visible: true);
        using var app = new App(pg.ConnectionString);
        using var client = app.Browser();

        var list = await client.GetStringAsync("/goods");
        var html = await client.GetStringAsync($"/goods/{_wax}");

        list.Should().Contain("Wosk uniwersalny").And.Contain($"goods/{_wax}");
        WebUtility.HtmlDecode(html).Should().Contain("Wosk uniwersalny").And.Contain("59,90 zł").And.Contain($"href=\"{ShopPath[1..]}\"");
        var offer = Data(html).Single(node => (string?)node["@type"] == "Product")["offers"]!;
        ((string?)offer["price"]).Should().Be("59.9");
        ((string?)offer["priceCurrency"]).Should().Be("PLN");
        ((string?)offer["availability"]).Should().EndWith("InStock");
        ((string?)offer["shippingDetails"]!["shippingRate"]!["value"]).Should().Be("15");
        ((string?)offer["hasMerchantReturnPolicy"]!["merchantReturnDays"]?.ToString()).Should().Be("14");
        ((string?)offer["seller"]!["name"]).Should().Be("Narty Wicie");
    }

    [Fact]
    public async Task TextTypedByAShopCannotBreakOutOfTheStructuredData()
    {
        await SeedAsync(visible: true, description: "</script><script>alert(1)</script> \"Zażółć\" & gęślą jaźń, wypożyczamy od 20 lat");
        using var app = new App(pg.ConnectionString);
        using var client = app.Browser();

        var html = await client.GetStringAsync(ShopPath);

        html.Should().NotContain("<script>alert(1)");
        ((string?)Data(html).Single(node => (string?)node["@type"] == "SportingGoodsStore")["description"]).Should().StartWith("</script><script>alert(1)</script> \"Zażółć\"");
    }

    [Fact]
    public async Task VisitsAreCountedPerShopAndSourceWithoutAnythingAboutThePerson()
    {
        await SeedAsync(visible: true);
        using var app = new App(pg.ConnectionString);
        using var client = app.Browser();
        async Task Open(string path, string? referer, string agent = "Mozilla/5.0 (iPhone)")
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.TryAddWithoutValidation("User-Agent", agent);
            if (referer is not null)
                request.Headers.Referrer = new Uri(referer);
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
        }

        await Open(ShopPath, "https://www.google.com/");
        await Open($"/products/{_skis}", "https://www.google.pl/");
        await Open($"/goods/{_wax}?utm_source=chatgpt.com", null);
        await Open(ShopPath, null, "Mozilla/5.0; compatible; ChatGPT-User/1.0; +https://openai.com/bot");
        await Open(ShopPath, $"{Site}/home");
        await Open(ShopPath, "https://www.google.com/", "SomeCrawler/1.0");
        var visits = app.Services.GetRequiredService<SearchVisits>();
        await visits.SaveAsync(default);
        await Open(ShopPath, "https://www.google.com/");
        await visits.SaveAsync(default);

        var totals = await visits.ReadAsync(_shop, 30);
        totals.Select(total => (total.Source.Key, total.Count)).Should().BeEquivalentTo([("google", 3), ("chatgpt", 1), ("ai-chatgpt", 1)]);
        (await visits.ReadAsync(_demo, 30)).Should().BeEmpty();
    }

    [Fact]
    public async Task OwnerSwitchesVisibilityAndADemoShopCannotChangeIt()
    {
        await SeedAsync(visible: null);
        using var app = new App(pg.ConnectionString);
        using var scope = app.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ShopVisibility>();
        var owner = new AiActor(Guid.NewGuid(), "wlasciciel@example.test");

        (await service.SetAsync(_shop, true, owner)).Should().BeTrue();
        (await service.SetAsync(_demo, false, owner)).Should().BeFalse();

        var report = (await service.ReadAsync(_shop))!;
        report.Shop.SearchVisible.Should().BeTrue();
        report.Checks.Where(check => !check.Done).Select(check => check.Key).Should().Equal("photos", "texts", "reviews");
        await using var db = pg.CreateDbContext();
        (await db.Tenants.Where(t => t.Id == _demo).Select(t => t.SearchVisible).SingleAsync()).Should().BeTrue("sklep demo nie ma tego ustawienia");
        (await db.AuditLogs.IgnoreQueryFilters().Where(log => log.TenantId == _shop && log.Action == "SearchVisible").CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ChangesAreAnnouncedOnceAndRepeatedOnlyAfterTheSearchEngineAcceptsThem()
    {
        await SeedAsync(visible: true);
        var receiver = new Receiver { Status = HttpStatusCode.ServiceUnavailable };
        using var app = new App(pg.ConnectionString, new() { [SearchAnnouncer.KeySetting] = "0123456789abcdef" });
        using var client = app.Browser();
        (await client.GetStringAsync("/0123456789abcdef.txt")).Should().Be("0123456789abcdef");
        (await client.GetAsync("/inny-klucz.txt")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var announcer = new SearchAnnouncer(app.Services.GetRequiredService<IServiceScopeFactory>(), receiver,
            app.Services.GetRequiredService<IConfiguration>(), app.Services.GetRequiredService<IHostEnvironment>(), NullLogger<SearchAnnouncer>.Instance);

        (await announcer.RunOnceAsync(default)).Should().BeFalse();
        receiver.Status = HttpStatusCode.Accepted;
        (await announcer.RunOnceAsync(default)).Should().BeTrue();
        (await announcer.RunOnceAsync(default)).Should().BeTrue();
        receiver.Sent.Should().HaveCount(2, "drugi przebieg powtarza odrzucone zgłoszenie, a trzeci nie ma nic nowego");
        receiver.Sent[1].Should().BeEquivalentTo([$"{Site}{ShopPath}", $"{Site}/products/{_skis}", $"{Site}/goods/{_wax}"]);

        await using (var db = pg.CreateDbContext())
        {
            await db.SaleProducts.IgnoreQueryFilters().Where(p => p.Id == _wax).ExecuteUpdateAsync(set => set.SetProperty(p => p.IsActive, false));
        }
        await announcer.RunOnceAsync(default);
        receiver.Sent[2].Should().BeEquivalentTo([$"{Site}{ShopPath}", $"{Site}/goods/{_wax}"], "zniknął towar i zmieniła się oferta sklepu");
    }

    [Fact]
    public async Task OutsideAssistantFindsFreeGearWithThePriceForThePeriodAndALinkToBookIt()
    {
        await SeedAsync(visible: true);
        using var app = new App(pg.ConnectionString);
        using var web = app.Browser();
        await using var assistant = await AssistantAsync(web);
        var day = NextWorkingDay();

        var tools = await assistant.ListToolsAsync();
        var gear = await AskAsync(assistant, "find_gear", new()
        {
            ["query"] = "narty REDSTER", ["city"] = "wicie", ["pickup"] = $"{day:yyyy-MM-dd}T10:00", ["returnAt"] = $"{day.AddDays(1):yyyy-MM-dd}T10:00"
        });
        var goods = await AskAsync(assistant, "find_goods", new() { ["query"] = "wosk" });
        var shops = await AskAsync(assistant, "find_shops", new() { ["place"] = "Zachodniopomorskie" });
        var shop = await AskAsync(assistant, "get_shop", new() { ["url"] = (string?)shops["items"]![0]!["url"] });

        tools.Should().HaveCount(4).And.OnlyContain(tool => tool.ProtocolTool.Annotations!.ReadOnlyHint == true);
        var found = gear["items"]!.AsArray().Should().ContainSingle().Which!;
        ((bool)found["available"]!).Should().BeTrue();
        ((int)found["freeUnits"]!).Should().Be(2);
        ((decimal)found["priceForPeriod"]!).Should().Be(60m);
        ((string?)found["url"]).Should().StartWith($"{Site}/products/{_skis:D}?pickup=");
        ((decimal)goods["items"]!.AsArray().Should().ContainSingle().Which!["price"]!).Should().Be(59.9m);
        ((string?)shop["phone"]).Should().Be("+48 600 700 800");
        ((string?)shop["url"]).Should().Be($"{Site}{ShopPath}");
        shop.ToJsonString().Should().NotContain("anna@example.test").And.NotContain("Testowa");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task OutsideAssistantDoesNotKnowAShopWhoseOwnerDidNotAgree(bool? visible)
    {
        await SeedAsync(visible);
        using var app = new App(pg.ConnectionString);
        using var web = app.Browser();
        await using var assistant = await AssistantAsync(web);

        foreach (var tool in new[] { "find_gear", "find_goods", "find_shops" })
            (await AskAsync(assistant, tool, []))["items"]!.AsArray().Should().BeEmpty(tool);
        var hidden = await assistant.CallToolAsync("get_shop", new Dictionary<string, object?> { ["url"] = $"{Site}{ShopPath}" });
        hidden.IsError.Should().BeTrue();
    }

    [Fact]
    public async Task OutsideAssistantLearnsWhatToCorrectInsteadOfGettingAnEmptyAnswer()
    {
        await SeedAsync(visible: true);
        using var app = new App(pg.ConnectionString);
        using var web = app.Browser();
        await using var assistant = await AssistantAsync(web);

        var city = await AskAsync(assistant, "find_gear", new() { ["query"] = "narty", ["city"] = "Gdańsk" });
        var date = await assistant.CallToolAsync("find_gear", new Dictionary<string, object?> { ["pickup"] = "jutro", ["returnAt"] = "pojutrze" });
        var past = await assistant.CallToolAsync("find_gear", new Dictionary<string, object?> { ["pickup"] = "2020-01-01T10:00", ["returnAt"] = "2020-01-02T10:00" });
        var broad = await AskAsync(assistant, "find_gear", []);

        ((string?)city["hint"]).Should().Contain("Wicie").And.NotContain("Zakopane", "sklep demo nie jest częścią oferty");
        date.IsError.Should().BeTrue();
        Text(date).Should().Contain("RRRR-MM-DDTGG:MM");
        past.IsError.Should().BeTrue();
        Text(past).Should().Contain("Zaplanuj odbiór");
        broad["items"]!.AsArray().Should().ContainSingle().Which!["available"].Should().BeNull("bez terminu nie obiecujemy wolnych sztuk");
        ((string?)broad["hint"]).Should().Contain("termin");
    }

    [Theory]
    [InlineData("get_shop", "{}", "„url”")]
    [InlineData("get_shop", """{"url":"nie-ma-takiej"}""", "Nie ma takiej wypożyczalni")]
    [InlineData("find_gear", """{"limit":"dużo"}""", "zły typ")]
    [InlineData("find_gear", """{"pickup":"jutro","returnAt":"pojutrze"}""", "RRRR-MM-DDTGG:MM")]
    [InlineData("find_goods", """{"query":"wosk\u0000"}""", "niedozwolony znak")]
    [InlineData("usun_wszystko", "{}", "usun_wszystko")]
    public async Task MistakeOfAnOutsideProgramIsAnsweredAndIsNotReportedAsAFailureOfTheApp(string tool, string question, string answer)
    {
        using var errors = new ErrorLog();
        using var app = new App(pg.ConnectionString, errors: errors);
        using var web = app.Browser();
        await using var assistant = await AssistantAsync(web);

        var result = await assistant.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(question));

        result.IsError.Should().BeTrue();
        Text(result).Should().Contain(answer);
        errors.Seen.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, "nie włączył")]
    [InlineData(true, "jest włączona")]
    public async Task OwnersAssistantKnowsThisShopInsteadOfGivingGeneralAdvice(bool? visible, string status)
    {
        await SeedAsync(visible);
        using var app = new App(pg.ConnectionString);
        using var scope = app.Services.CreateScope();

        var answer = JsonNode.Parse(await scope.ServiceProvider.GetRequiredService<ChatToolHandler>()
            .HandleAsync("get_visibility", "{}", new ChatToolContext { TenantId = _shop, UserId = Guid.NewGuid().ToString(), UserEmail = "wlasciciel@example.test" }))!;

        ((string?)answer["shopPage"]).Should().Be($"{Site}{ShopPath}");
        ((string?)answer["status"]).Should().Contain(status);
        answer["missing"]!.AsArray().Select(item => (string?)item!["title"]).Should().Contain(["Zdjęcia sprzętu", "Opisy sprzętu"]).And.NotContain("Telefon");
        answer["ready"]!.AsArray().Select(item => (string?)item).Should().Contain("Godziny otwarcia");
        await using var db = pg.CreateDbContext();
        db.EnableSystemCrossTenantAccess();
        (await db.Tenants.Where(t => t.Id == _shop).Select(t => t.SearchVisible).SingleAsync()).Should().Be(visible, "asystent tylko radzi, włącza właściciel");
    }

    [Fact]
    public async Task HoursWrittenByAnOlderVersionAreNotAFactUntilTheOwnerSavesThem()
    {
        await SeedAsync(visible: true);
        var opened = new DateTime(2026, 6, 17, 11, 51, 26, DateTimeKind.Utc);
        await using (var db = pg.CreateDbContext())
        {
            db.EnableSystemCrossTenantAccess();
            var schedule = await db.BusinessHoursSchedules.Include(s => s.Days).SingleAsync(s => s.TenantId == _shop);
            (schedule.CreatedAtUtc, schedule.UpdatedAtUtc) = (opened, opened);
            foreach (var day in schedule.Days)
                (day.IsClosed, day.OpenFrom, day.OpenTo) = (false, new TimeOnly(8, 0), new TimeOnly(20, 0));
            await db.SaveChangesAsync();
        }
        using var app = new App(pg.ConnectionString);
        using var scope = app.Services.CreateScope();
        var visibility = scope.ServiceProvider.GetRequiredService<ShopVisibility>();
        var hours = scope.ServiceProvider.GetRequiredService<IBusinessHoursService>();
        using var web = app.Browser();

        (await visibility.ReadAsync(_shop, default))!.Checks.Single(check => check.Key == "hours").Done.Should().BeFalse();
        (await web.GetStringAsync(ShopPath)).Should().NotContain("openingHoursSpecification");

        await hours.SaveScheduleAsync(_shop, (await hours.ReadScheduleAsync(_shop)).Days);

        (await visibility.ReadAsync(_shop, default))!.Checks.Single(check => check.Key == "hours").Done.Should().BeTrue();
        (await web.GetStringAsync(ShopPath)).Should().Contain("openingHoursSpecification");
    }

    private static DateTime NextWorkingDay()
    {
        var day = PolishRentalTime.TodayLocal.AddDays(3);
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            day = day.AddDays(1);
        return day;
    }

    private static Task<McpClient> AssistantAsync(HttpClient web) =>
        McpClient.CreateAsync(new HttpClientTransport(new() { Endpoint = new Uri($"{Site}/mcp"), TransportMode = HttpTransportMode.StreamableHttp }, web));

    private static async Task<JsonNode> AskAsync(McpClient assistant, string tool, Dictionary<string, object?> question)
    {
        var answer = await assistant.CallToolAsync(tool, question);
        answer.IsError.Should().NotBe(true, Text(answer));
        return JsonNode.Parse(answer.StructuredContent!.Value.GetRawText())!;
    }

    private static string Text(CallToolResult answer) => string.Join('\n', answer.Content.OfType<TextContentBlock>().Select(part => part.Text));

    private string ShopPath => $"/{ShopLink.Path(_shop, "Narty Wicie", "Wicie")}";

    private static List<JsonNode> Data(string html) =>
        [.. Regex.Matches(html, "<script type=\"application/ld\\+json\">(.*?)</script>", RegexOptions.Singleline).Select(match => JsonNode.Parse(match.Groups[1].Value)!)];

    private async Task SeedAsync(bool? visible, string? description = null)
    {
        await pg.ResetDataAsync();
        await using var db = pg.CreateDbContext();
        var changed = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        db.Tenants.AddRange(
            new Tenant { Id = _shop, Name = "Konto 7", SearchVisible = visible, SaleShippingPrice = 15m },
            new Tenant { Id = _demo, Name = "Sklep demo", IsDemo = true, SearchVisible = true });
        db.CompanyInfos.AddRange(
            new CompanyInfo
            {
                Id = Guid.NewGuid(), TenantId = _shop, Name = "Narty Wicie", Address = "Słoneczna 5, Wicie, gmina Darłowo", PostalCode = "76-150", City = "Wicie",
                Voivodeship = "zachodniopomorskie", PhoneNumber = "+48 600 700 800", Email = "biuro@example.test", Lat = 54.5, Lon = 16.46,
                Description = description ?? "Rodzinna wypożyczalnia nart i desek nad samym morzem. Smarujemy, ostrzymy i dobieramy sprzęt na miejscu.", UpdatedAtUtc = changed
            },
            new CompanyInfo { Id = Guid.NewGuid(), TenantId = _demo, Name = "Sklep demo", City = "Zakopane", Address = "Testowa 1" });
        db.BusinessHoursSchedules.Add(new BusinessHoursSchedule
        {
            Id = Guid.NewGuid(), TenantId = _shop, CreatedAtUtc = changed, UpdatedAtUtc = changed,
            Days = [.. Enum.GetValues<DayOfWeek>().Select(day => new BusinessHoursDay
            {
                Id = Guid.NewGuid(), DayOfWeek = day, IsClosed = day == DayOfWeek.Sunday,
                OpenFrom = day == DayOfWeek.Sunday ? null : new TimeOnly(9, 0), OpenTo = day == DayOfWeek.Sunday ? null : new TimeOnly(17, 0)
            })]
        });
        db.Products.AddRange(
            new Product { Id = _skis, TenantId = _shop, Name = "Narty Atomic Redster", Sku = "N-1", Category = "Narty", DailyPrice = 60m, AvailableQuantity = 2, CreatedAtUtc = changed, UpdatedAtUtc = changed },
            new Product { Id = _demoSkis, TenantId = _demo, Name = "Narty demo", Sku = "D-1", Category = "Narty", DailyPrice = 10m, AvailableQuantity = 2 });
        db.SaleProducts.Add(new SaleProduct
        {
            Id = _wax, TenantId = _shop, Name = "Wosk uniwersalny", Category = "Woski", Producer = "Swix", Price = 59.90m, StockQuantity = 8, IsActive = true, CreatedAtUtc = changed
        });
        var customer = new Customer { Id = Guid.NewGuid(), TenantId = _shop, FullName = "Anna Testowa", Email = "anna@example.test", PhoneNumber = "600100200" };
        db.Customers.Add(customer);
        var rental = new Rental
        {
            Id = Guid.NewGuid(), TenantId = _shop, CustomerId = customer.Id, StartDateUtc = changed, EndDateUtc = changed.AddDays(1), Status = RentalStatus.Completed
        };
        db.Rentals.Add(rental);
        db.RentalReviews.Add(new RentalReview
        {
            Id = Guid.NewGuid(), TenantId = _shop, CustomerId = customer.Id, RentalId = rental.Id, QualityScore = 9, PriceScore = 9, ServiceScore = 9,
            Comment = "Narty naostrzone, polecam.", CreatedAtUtc = changed
        });
        await db.SaveChangesAsync();
    }

    private sealed class Receiver : HttpMessageHandler, IHttpClientFactory
    {
        public HttpStatusCode Status { get; set; }
        public List<string[]> Sent { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            body.RootElement.GetProperty("host").GetString().Should().Be("rentspot.test");
            body.RootElement.GetProperty("keyLocation").GetString().Should().Be($"{Site}/0123456789abcdef.txt");
            Sent.Add([.. body.RootElement.GetProperty("urlList").EnumerateArray().Select(url => url.GetString()!)]);
            return new(Status);
        }
    }

    private sealed class ErrorLog : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Seen { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                Seen.Enqueue(formatter(state, exception));
        }
        public void Dispose() { }
    }

    private sealed class App(string connectionString, Dictionary<string, string?>? extra = null, ILoggerProvider? errors = null) : WebApplicationFactory<Program>
    {
        public HttpClient Browser() => CreateClient(new() { BaseAddress = new Uri(Site), AllowAutoRedirect = false });

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            if (errors is not null)
                builder.ConfigureLogging(logging => logging.AddProvider(errors));
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>(extra ?? [])
            {
                ["ConnectionStrings:DefaultConnection"] = connectionString,
                ["App:PublicBaseUrl"] = Site,
                ["ClientApp:PublicBaseUrl"] = Site,
                ["AllowedHosts"] = "*",
                ["Email:Smtp:Enabled"] = "false",
                ["Sms:Provider"] = "Console",
                ["BackgroundServices:Enabled"] = "false"
            }));
        }
    }
}
