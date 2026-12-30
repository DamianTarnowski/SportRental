using AwesomeAssertions;
using SportRental.Shared.Models;
using SportRental.Shared.Time;

namespace SportRental.Client.Tests.Models;

public sealed class ProductFilterRequestTests
{
    [Fact]
    public void CatalogLinks_PreservePolishFiltersAndDatesButNeverIncludeDeviceCoordinates()
    {
        var pickup = new DateTime(2027, 7, 24, 9, 0, 0);
        var window = RentalPeriod.FromLocal(pickup, pickup.AddDays(1));
        var product = Guid.NewGuid();
        var request = new ProductFilterRequest
        {
            City = "Łódź", Search = "SUP & wiosło", MinPrice = 19.95m,
            Sort = "distance", UserLat = 52.125, UserLon = 18.875,
            Page = 2, PageSize = 12, Available = true,
            Period = window is RentalPeriod period ? period : null
        };
        request.ToQueryString().Should().Contain("userLat=52.125").And.Contain("userLon=18.875");
        var path = request.ToCatalogPath();
        path.Should().StartWith("products?page=2&").And.Contain("minPrice=19.95");
        path.Should().Contain("search=SUP%20%26%20wios%C5%82o").And.Contain("city=%C5%81%C3%B3d%C5%BA");
        path.Should().Contain("pickup=2027-07-24T09%3A00&returnAt=2027-07-25T09%3A00");
        path.Should().NotContain("userLat").And.NotContain("userLon").And.NotContain("pageSize");
        request.ToCatalogPath(product).Should().Be(path.Replace("products?", $"products/{product:D}?"));
        new ProductFilterRequest().ToCatalogPath().Should().Be("products");
    }

    [Fact]
    public void ToQueryString_UsesTenantIdInsteadOfTenantDisplayName()
    {
        var tenantId = Guid.NewGuid();
        var request = new ProductFilterRequest
        {
            Page = 2,
            PageSize = 12,
            TenantId = tenantId
        };

        var query = request.ToQueryString();

        query.Should().Contain($"tenantId={tenantId:D}");
        query.Should().NotContain("tenant=");
    }
}
