using AwesomeAssertions;
using SportRental.Admin.Services;

namespace SportRental.Admin.Tests.Services;

public sealed class ProductSkuTests
{
    [Theory]
    [InlineData("Narty Atomic Redster", "", "NAR-001")]
    [InlineData("Łyżwy Bauer", "", "LYZ-001")]
    [InlineData("Żel 27 do butów", "", "ZEL-001")]
    [InlineData("27 cm", "", "SPR-001")]
    [InlineData("narty dziecięce", "NAR-001,nar-007,NAR-XL,KIJ-099,NAR-2147483647", "NAR-008")]
    public void CodeComesFromTheNameAndTheNextFreeNumber(string name, string taken, string expected) =>
        ProductSku.Next(name, taken.Split(',')).Should().Be(expected);
}
