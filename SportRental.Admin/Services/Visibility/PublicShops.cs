using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using SportRental.Admin.Api;
using SportRental.Admin.Data;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;
using SportRental.Shared.Models;
using SportRental.Shared.Services;
using SportRental.Shared.Time;

namespace SportRental.Admin.Services.Visibility;

public sealed record ShopDay(DayOfWeek Day, TimeOnly Open, TimeOnly Close);
public sealed record ShopSpecialDay(DateOnly Date, TimeOnly? Open, TimeOnly? Close, string? Reason);
public sealed record ShopOpinion(string Author, double Score, string Comment, DateTime AtUtc);

/// <summary>Sprzęt do wypożyczenia albo towar na sprzedaż w publicznym opisie.</summary>
public sealed record ShopItem(
    Guid Id, string Name, string? Category, string? Producer, string? Description, string? ImageUrl,
    decimal Price, decimal? HourlyPrice, int Quantity);

/// <summary>Wszystko, co o wypożyczalni może przeczytać każdy. Nie ma tu nic, czego nie pokazuje już katalog lub kontakt.</summary>
public sealed class PublicShop
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required bool? SearchVisible { get; init; }
    public string? Address { get; init; }
    public string? PostalCode { get; init; }
    public string? City { get; init; }
    public string? Region { get; init; }
    public string? Phone { get; init; }
    public string? Email { get; init; }
    public string? Description { get; init; }
    public string? LogoUrl { get; init; }
    public string? PrimaryColor { get; init; }
    public string? SecondaryColor { get; init; }
    public double? Lat { get; init; }
    public double? Lon { get; init; }
    public decimal? ShippingPrice { get; init; }

    /// <summary>Null, gdy właściciel nie ustawił godzin. Domyślnych 8:00–20:00 nie podajemy jako faktu.</summary>
    public IReadOnlyList<ShopDay>? Week { get; init; }
    public string? WeekText { get; init; }
    public IReadOnlyList<ShopSpecialDay> SpecialDays { get; init; } = [];
    public IReadOnlyList<ShopItem> Gear { get; init; } = [];
    public IReadOnlyList<ShopItem> Goods { get; init; } = [];
    public int ReviewCount { get; init; }
    public double ReviewAverage { get; init; }
    public IReadOnlyList<ShopOpinion> Opinions { get; init; } = [];

    public string Path => ShopLink.Path(Id, Name, City);
    public bool HasPlace => !string.IsNullOrWhiteSpace(Address) && !string.IsNullOrWhiteSpace(City);
    public string? Street => PublicShops.StreetOnly(Address, City);

    /// <summary>Adres w jednej linii, np. „Słoneczna 5, 76-150 Wicie”.</summary>
    public string? PlaceText => string.Join(", ", new[] { Street, $"{PostalCode} {City}".Trim() }
        .Where(part => !string.IsNullOrWhiteSpace(part)).Distinct(StringComparer.CurrentCultureIgnoreCase)) is { Length: > 0 } text ? text : null;

    /// <summary>Godziny w podanym dniu. Null, gdy sklep ma wtedy zamknięte albo nie podał godzin.</summary>
    public (TimeOnly Open, TimeOnly Close)? HoursOn(DateOnly date)
    {
        if (Week is null)
            return null;
        if (SpecialDays.FirstOrDefault(day => day.Date == date) is { } special)
            return special is { Open: { } from, Close: { } to } ? (from, to) : null;
        return Week.FirstOrDefault(day => day.Day == date.DayOfWeek) is { } regular ? (regular.Open, regular.Close) : null;
    }

    /// <summary>Krótka informacja, czy teraz ktoś tam jest. Null, gdy godzin nie ma.</summary>
    public (bool Open, string Text)? StateAt(DateTime local)
    {
        if (Week is not { Count: > 0 })
            return null;
        var (today, now) = (DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local));
        if (HoursOn(today) is { } hours && now < hours.Close)
            return now >= hours.Open ? (true, $"Otwarte do {hours.Close:HH\\:mm}") : (false, $"Zamknięte. Otwiera dziś o {hours.Open:HH\\:mm}");
        for (var ahead = 1; ahead <= 7; ahead++)
            if (HoursOn(today.AddDays(ahead)) is { } next)
                return (false, ahead == 1 ? $"Zamknięte. Otwiera jutro o {next.Open:HH\\:mm}"
                    : $"Zamknięte. Otwiera {today.AddDays(ahead):dd.MM} o {next.Open:HH\\:mm}");
        return (false, "Zamknięte w najbliższych dniach");
    }
}

public sealed record ShopCard(Guid Id, string Name, string? City, string? Region, string? Place, string? LogoUrl, int Gear, int Goods, decimal? From)
{
    public string Path => ShopLink.Path(Id, Name, City);
}

/// <summary>Czyta publiczne strony wypożyczalni, sprzętu i towarów. Opis sklepu trzyma przez minutę, bo czyta go każda strona jego oferty.</summary>
public sealed class PublicShops(IDbContextFactory<ApplicationDbContext> factory, IMemoryCache cache)
{
    private const int ItemLimit = 200;
    private static readonly TimeSpan Kept = TimeSpan.FromMinutes(1);

    public async Task<PublicShop?> FindAsync(string? slug, CancellationToken ct = default)
    {
        if (ShopLink.Key(slug) is not { } key)
            return null;
        await using var db = await factory.CreateSystemDbContextAsync(ct);
        var ids = await db.Tenants.AsNoTracking().Where(t => !t.IsDemo && t.Id.ToString().StartsWith(key))
            .Select(t => t.Id).Take(2).ToListAsync(ct);
        return ids is [var id] ? await ReadAsync(id, ct) : null;
    }

    public async Task<PublicShop?> ReadAsync(Guid id, CancellationToken ct = default)
    {
        if (cache.TryGetValue<PublicShop>(CacheKey(id), out var known))
            return known;
        var shop = await LoadAsync(id, ct);
        return shop is null ? null : cache.Set(CacheKey(id), shop, Kept);
    }

    /// <summary>Stan prosto z bazy, dla właściciela, który przed chwilą coś zmienił.</summary>
    public Task<PublicShop?> ReadNowAsync(Guid id, CancellationToken ct = default)
    {
        cache.Remove(CacheKey(id));
        cache.Remove(ListKey);
        return ReadAsync(id, ct);
    }

    private const string ListKey = "public-shops";
    private static string CacheKey(Guid id) => $"public-shop:{id:N}";

    /// <summary>
    /// Wypożyczalnie z ofertą i podanym miastem, których właściciel włączył widoczność. Tę listę czytają też wyszukiwarki
    /// i asystenci AI. Resztę da się znaleźć przez katalog i mapę.
    /// </summary>
    public async Task<IReadOnlyList<ShopCard>> ListAsync(CancellationToken ct = default) =>
        cache.TryGetValue<IReadOnlyList<ShopCard>>(ListKey, out var known) && known is not null ? known : cache.Set(ListKey, await LoadListAsync(ct), Kept);

    private async Task<IReadOnlyList<ShopCard>> LoadListAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateSystemDbContextAsync(ct);
        var rows = await db.Tenants.AsNoTracking().Where(t => !t.IsDemo && t.SearchVisible == true)
            .Join(db.CompanyInfos.AsNoTracking().Where(c => c.City != null && c.City != ""), t => t.Id, c => c.TenantId, (t, c) => new
            {
                t.Id, t.Name, t.LogoUrl, t.SearchVisible, CompanyName = c.Name, c.City, c.Voivodeship, c.Address,
                Gear = db.Products.Count(p => p.TenantId == t.Id && p.IsActive && !p.Disabled && !p.IsDeleted),
                From = db.Products.Where(p => p.TenantId == t.Id && p.IsActive && !p.Disabled && !p.IsDeleted && p.DailyPrice > 0m).Min(p => (decimal?)p.DailyPrice),
                Goods = db.SaleProducts.Count(p => p.TenantId == t.Id && p.IsActive && !p.IsDeleted && p.Price > 0m && p.StockQuantity > 0)
            })
            .Where(row => row.Gear + row.Goods > 0).ToListAsync(ct);
        return [.. rows.DistinctBy(row => row.Id).Where(row => !SampleCatalog.IsSample(row.Id)).Select(row => new ShopCard(row.Id, Sales.SaleCatalog.ShopName(row.CompanyName, row.Name), Text(row.City), Text(row.Voivodeship),
                StreetOnly(Text(row.Address), Text(row.City)), Text(row.LogoUrl), row.Gear, row.Goods, row.From))
            .OrderBy(card => card.City, StringComparer.CurrentCultureIgnoreCase).ThenBy(card => card.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    private async Task<PublicShop?> LoadAsync(Guid id, CancellationToken ct)
    {
        await using var db = await factory.CreateSystemDbContextAsync(ct);
        var row = await db.Tenants.AsNoTracking().Where(t => t.Id == id)
            .LeftJoin(db.CompanyInfos.AsNoTracking(), t => t.Id, c => c.TenantId, (t, c) => new { Shop = t, Company = c })
            .FirstOrDefaultAsync(ct);
        if (row is null)
            return null;

        var gear = await db.Products.AsNoTracking()
            .Where(p => p.TenantId == id && p.IsActive && !p.Disabled && !p.IsDeleted)
            .OrderBy(p => p.Category).ThenBy(p => p.Name).ThenBy(p => p.Id).Take(ItemLimit)
            .Select(GearRow).ToListAsync(ct);
        var goods = await db.SaleProducts.AsNoTracking()
            .Where(p => p.TenantId == id && p.IsActive && !p.IsDeleted && p.Price > 0m && p.StockQuantity > 0)
            .OrderBy(p => p.Name).ThenBy(p => p.Id).Take(ItemLimit)
            .Select(GoodRow).ToListAsync(ct);
        var schedule = await db.BusinessHoursSchedules.AsNoTracking().Include(s => s.Days).FirstOrDefaultAsync(s => s.TenantId == id, ct);
        var today = DateOnly.FromDateTime(PolishRentalTime.TodayLocal);
        var until = today.AddDays(90);
        var special = await db.BusinessHoursExceptions.AsNoTracking()
            .Where(e => e.TenantId == id && e.Date >= today && e.Date <= until).OrderBy(e => e.Date).Take(20).ToListAsync(ct);
        var reviews = db.RentalReviews.AsNoTracking().Where(r => r.TenantId == id && !r.IsHidden);
        var score = await reviews.GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Average = g.Average(r => (r.QualityScore + r.PriceScore + r.ServiceScore) / 3.0) })
            .FirstOrDefaultAsync(ct);
        var opinions = score is null ? [] : await reviews.Where(r => r.Comment != null && r.Comment != "")
            .OrderByDescending(r => r.CreatedAtUtc).Take(3)
            .Select(r => new { Name = r.Customer == null ? null : r.Customer.FullName, r.QualityScore, r.PriceScore, r.ServiceScore, r.Comment, r.CreatedAtUtc })
            .ToListAsync(ct);

        var (shop, company) = (row.Shop, row.Company);
        var week = Week(schedule);
        return new PublicShop
        {
            Id = shop.Id,
            Name = Sales.SaleCatalog.ShopName(company?.Name, shop.Name),
            SearchVisible = shop.SearchVisible,
            Address = Text(company?.Address),
            PostalCode = Text(company?.PostalCode),
            City = CityOf(company?.City, gear.Select(p => p.City)),
            Region = Text(company?.Voivodeship),
            Phone = Text(company?.PhoneNumber),
            Email = Text(company?.Email),
            Description = Text(company?.Description),
            LogoUrl = Text(shop.LogoUrl),
            PrimaryColor = shop.PrimaryColorHex,
            SecondaryColor = shop.SecondaryColorHex,
            Lat = company is { Lat: { } lat and not 0, Lon: not (null or 0) } ? lat : null,
            Lon = company is { Lat: not (null or 0), Lon: { } lon and not 0 } ? lon : null,
            ShippingPrice = shop.SaleShippingPrice,
            Week = week,
            WeekText = week is null ? null : ShopCalendar.DescribeWeek(schedule),
            SpecialDays = [.. special.Where(e => e.IsClosed || e is { CustomOpen: not null, CustomClose: not null })
                .Select(e => new ShopSpecialDay(e.Date, e.IsClosed ? null : e.CustomOpen, e.IsClosed ? null : e.CustomClose, Text(e.Reason)))],
            Gear = [.. gear.Select(Item)],
            Goods = [.. goods.Select(Item)],
            ReviewCount = score?.Count ?? 0,
            ReviewAverage = score is null ? 0 : Math.Round(score.Average, 1),
            Opinions = [.. opinions.Select(o => new ShopOpinion(
                Endpoints.AnonymizeName(o.Name), Math.Round((o.QualityScore + o.PriceScore + o.ServiceScore) / 3.0, 1), o.Comment!, o.CreatedAtUtc))]
        };
    }

    public async Task<(PublicShop Shop, ShopItem Item)?> ReadGearAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateSystemDbContextAsync(ct);
        var product = await db.Products.AsNoTracking()
            .Where(p => p.Id == id && p.IsActive && !p.Disabled && !p.IsDeleted && db.Tenants.Any(t => t.Id == p.TenantId && !t.IsDemo))
            .Select(GearRow).FirstOrDefaultAsync(ct);
        return product is not null && await ReadAsync(product.TenantId, ct) is { } shop ? (shop, Item(product)) : null;
    }

    public async Task<(PublicShop Shop, ShopItem Item)?> ReadGoodAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateSystemDbContextAsync(ct);
        var product = await db.SaleProducts.AsNoTracking()
            .Where(p => p.Id == id && p.IsActive && !p.IsDeleted && p.Price > 0m && db.Tenants.Any(t => t.Id == p.TenantId && !t.IsDemo))
            .Select(GoodRow).FirstOrDefaultAsync(ct);
        return product is not null && await ReadAsync(product.TenantId, ct) is { } shop ? (shop, Item(product)) : null;
    }

    private sealed record Row(Guid Id, Guid TenantId, string Name, string? Category, string? Producer, string? Description, string? City,
        string? ImageUrl, string? ImageBasePath, int[]? ImageVariantWidths, decimal Price, decimal? HourlyPrice, int Quantity);

    // Starsze zdjęcie bywa zapisane jako tekst „data:…” do 2 MB. Strona z 200 takimi ważyłaby setki megabajtów, więc ich nie czytamy.
    private static readonly Expression<Func<Product, Row>> GearRow = p => new(p.Id, p.TenantId, p.Name, p.Category, p.Producer, p.Description, p.City,
        p.ImageUrl != null && p.ImageUrl.StartsWith("data:") ? null : p.ImageUrl, p.ImageBasePath, p.ImageVariantWidths,
        p.DailyPrice, p.HourlyPrice, p.Available ? p.AvailableQuantity : 0);

    private static readonly Expression<Func<SaleProduct, Row>> GoodRow = p => new(p.Id, p.TenantId, p.Name, p.Category, p.Producer, p.Description, null,
        p.ImageUrl != null && p.ImageUrl.StartsWith("data:") ? null : p.ImageUrl, p.ImageBasePath, p.ImageVariantWidths,
        p.Price, null, p.StockQuantity);

    private static ShopItem Item(Row p) => new(p.Id, Text(p.Name) ?? p.Name, Text(p.Category), Text(p.Producer), Text(p.Description),
        Picture(p.ImageUrl, p.ImageBasePath, p.ImageVariantWidths), p.Price, p.HourlyPrice is > 0m ? p.HourlyPrice : null, p.Quantity);

    /// <summary>Miasto z danych firmy, a gdy go brak, ze sprzętu. Wchodzi do adresu strony, więc każda lista musi liczyć je tak samo.</summary>
    internal static string? CityOf(string? company, IEnumerable<string?> gear) =>
        Text(company) ?? gear.Select(Text).OfType<string>().Order(StringComparer.Ordinal).FirstOrDefault();

    private static string? Picture(string? url, string? basePath, int[]? widths) =>
        new ProductDto { ImageUrl = url, ImageBasePath = basePath, ImageVariantWidths = widths }.GetImageUrl(800) is { Length: > 0 } image ? image : null;

    private static List<ShopDay>? Week(BusinessHoursSchedule? schedule) => schedule is not { Days.Count: > 0, IsUnconfirmedDefault: false } ? null :
        [.. schedule.Days.Where(d => d is { IsClosed: false, OpenFrom: not null, OpenTo: not null } && d.OpenFrom < d.OpenTo)
            .OrderBy(d => ((int)d.DayOfWeek + 6) % 7).Select(d => new ShopDay(d.DayOfWeek, d.OpenFrom!.Value, d.OpenTo!.Value))];

    private static string? Text(string? value) =>
        LegacyPublicTextNormalizer.Normalize(value?.Trim()) is { Length: > 0 } text ? text : null;

    /// <summary>Adres z mapy bywa zapisany jako „Słoneczna 5, Wicie, gmina Darłowo…”. Ulicą jest część przed nazwą miasta.</summary>
    internal static string? StreetOnly(string? address, string? city)
    {
        if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(city))
            return address;
        var parts = address.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var place = Array.FindIndex(parts, part => part.EndsWith(city.Trim(), StringComparison.OrdinalIgnoreCase) &&
            (part.Length == city.Trim().Length || System.Text.RegularExpressions.Regex.IsMatch(part, @"^\d{2}-\d{3}\s", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(100))));
        return place > 0 ? string.Join(", ", parts[..place]) : address;
    }
}
