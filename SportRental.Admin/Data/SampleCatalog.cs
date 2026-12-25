using Microsoft.EntityFrameworkCore;
using SportRental.Infrastructure.Data;
using SportRental.Infrastructure.Domain;

namespace SportRental.Admin.Data;

/// <summary>
/// Optional, public-facing inventory for an empty development catalog. These
/// two fixed shop IDs cannot start checkout, even after a normal restart.
/// The private partner sandbox (Tenant.IsDemo) remains excluded from listings.
/// </summary>
internal static class SampleCatalog
{
    internal const string PreviewMessage = "Oferta przykładowa pozwala sprawdzić wycenę. Aby zapłacić za pozostały sprzęt, usuń z koszyka oferty przykładowe.";
    private static readonly Guid Mountain = new("53a46481-105a-4a46-82ad-1535e31f12e8");
    private static readonly Guid Coast = new("16f2e4a4-6dd9-4bf8-ac70-17c0161fccee");

    internal static bool IsSample(Guid tenantId) => tenantId == Mountain || tenantId == Coast;

    internal static bool Requested(IHostEnvironment environment, IConfiguration configuration) =>
        environment.IsDevelopment() && configuration.GetValue<bool>("Samples:Catalog");

    internal static Task<bool> TrySeedAsync(
        IDbContextFactory<ApplicationDbContext> factory, IHostEnvironment environment, IConfiguration configuration,
        CancellationToken ct = default)
    {
        if (!Requested(environment, configuration))
            return Task.FromResult(false);

        return PostgresSerializationRetry.ExecuteConditionalAsync(
            factory, async (db, postgres, token) =>
            {
                db.EnableSystemCrossTenantAccess();
                if (postgres)
                {
                    // This is a startup operation on one local catalog. Two hosts
                    // starting together must not both create the example shops.
                    await db.Database.ExecuteSqlRawAsync(
                        "LOCK TABLE \"Tenants\" IN SHARE ROW EXCLUSIVE MODE", token);
                }
                var privateDemo = db.Tenants.Where(t => t.IsDemo).Select(t => t.Id);
                if (await db.Products.IgnoreQueryFilters().AnyAsync(p => !privateDemo.Contains(p.TenantId), token) ||
                    await db.Rentals.IgnoreQueryFilters().AnyAsync(r => !privateDemo.Contains(r.TenantId), token) ||
                    await db.Tenants.AnyAsync(t => t.Id == Mountain || t.Id == Coast, token))
                    return (false, false);

                AddShop(db, Mountain, "Pod Turnią · przykład", "Zakopane", "Małopolskie",
                    "Polana Przykładowa 1", 49.294, 19.952,
                    [
                        new("SKI-165", "Narty zjazdowe Sport 165", "Narty", 115m, 40m, 1,
                            "Narty na przygotowane trasy. W zestawie kijki i dopasowanie wiązań w punkcie odbioru."),
                        new("SNOW-154", "Snowboard All Mountain 154", "Snowboard", 125m, 35m, 3,
                            "Deska o średniej sztywności z wiązaniami. Ustawienie kąta na miejscu."),
                        new("BOOT-26", "Buty narciarskie 26,5 cm", "Buty", 55m, 18m, 5,
                            "Buty z czterema klamrami i regulacją obwodu cholewki."),
                        new("HELM-M", "Kask narciarski M", "Kaski", 25m, 8m, 6,
                            "Regulowany kask na obwód głowy 54–58 cm. Dopasowanie w punkcie odbioru."),
                        new("BIKE-29", "Rower górski Trail 29", "Rowery", 145m, 34m, 2,
                            "Aluminiowa rama w rozmiarze M, amortyzowany widelec i koła 29 cali.")
                    ]);
                AddShop(db, Coast, "Przystań Północ · przykład", "Gdynia", "Pomorskie",
                    "Aleja Przykładowa 2", 54.516, 18.553,
                    [
                        new("SUP-32", "Deska SUP Laguna 320", "SUP", 95m, 28m, 4,
                            "Pompowana deska turystyczna z regulowanym wiosłem, pompką i plecakiem."),
                        new("KAY-1", "Kajak turystyczny Solo", "Kajaki", 135m, 42m, 2,
                            "Kajak jednoosobowy z regulowanym oparciem, wiosłem i kamizelką."),
                        new("BIKE-28", "Rower miejski Marina", "Rower", 75m, 22m, 3,
                            "Rower z niską ramą, koszykiem na kierownicy i zapięciem.")
                    ]);
                await db.SaveChangesAsync(token);
                return (true, true);
            }, cancellationToken: ct);
    }

    private sealed record Offer(
        string Sku, string Name, string Category, decimal Daily, decimal Hourly, int Quantity, string Description);

    private static void AddShop(
        ApplicationDbContext db, Guid id, string name, string city, string region,
        string address, double lat, double lon, Offer[] offers)
    {
        db.Tenants.Add(new Tenant { Id = id, Name = name });
        db.CompanyInfos.Add(new CompanyInfo
        {
            Id = Guid.NewGuid(), TenantId = id, Name = name, Address = address, City = city, Voivodeship = region,
            OpeningHours = "Codziennie 8:00–20:00", Description = "Fikcyjna wypożyczalnia do sprawdzenia katalogu i wyceny.",
            Lat = lat, Lon = lon
        });
        db.BusinessHoursSchedules.Add(new BusinessHoursSchedule
        {
            Id = Guid.NewGuid(), TenantId = id,
            Days = [.. Enum.GetValues<DayOfWeek>().Select(day => new BusinessHoursDay
            {
                Id = Guid.NewGuid(), DayOfWeek = day, OpenFrom = new TimeOnly(8, 0), OpenTo = new TimeOnly(20, 0)
            })]
        });
        foreach (var offer in offers)
        {
            db.Products.Add(new Product
            {
                Id = Guid.NewGuid(), TenantId = id, Name = offer.Name, Sku = offer.Sku,
                Category = offer.Category, Description = offer.Description, AvailableQuantity = offer.Quantity,
                DailyPrice = offer.Daily, HourlyPrice = offer.Hourly, Lat = lat, Lon = lon, City = city, Voivodeship = region
            });
        }
    }
}
