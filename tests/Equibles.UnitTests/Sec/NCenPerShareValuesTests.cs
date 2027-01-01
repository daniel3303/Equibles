using System.Globalization;
using Equibles.Sec.Repositories.Models;

namespace Equibles.UnitTests.Sec;

public class NCenPerShareValuesTests
{
    [Theory]
    [InlineData("10.05", "9.59", "-4.58")]
    [InlineData("20", "22", "10")]
    [InlineData("20", "17", "-15")]
    [InlineData("12.34", "11.05", "-10.45")]
    [InlineData("20", "20", "0")]
    [InlineData("20", null, null)]
    [InlineData(null, "17", null)]
    [InlineData(null, null, null)]
    public void PremiumOrDiscount_NeedsBothValuesOfTheReport(
        string nav,
        string price,
        string expected
    )
    {
        new NCenPerShareValues(Number(nav), Number(price))
            .PremiumOrDiscountPercent.Should()
            .Be(Number(expected));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonpositiveValue_WithholdsOnlyThatAmountAndTheComparison(int invalid)
    {
        var noPrice = new NCenPerShareValues(20m, invalid);
        noPrice.NavPerShare.Should().Be(20m);
        noPrice.MarketPricePerShare.Should().BeNull();
        noPrice.PremiumOrDiscountPercent.Should().BeNull();

        var noNav = new NCenPerShareValues(invalid, 17m);
        noNav.NavPerShare.Should().BeNull();
        noNav.MarketPricePerShare.Should().Be(17m);
        noNav.PremiumOrDiscountPercent.Should().BeNull();
    }

    [Fact]
    public void PremiumOrDiscount_Overflow_WithholdsTheComparison()
    {
        new NCenPerShareValues(0.1m, decimal.MaxValue).PremiumOrDiscountPercent.Should().BeNull();
        new NCenPerShareValues(1m, decimal.MaxValue).PremiumOrDiscountPercent.Should().BeNull();
    }

    private static decimal? Number(string value) =>
        value == null ? null : decimal.Parse(value, CultureInfo.InvariantCulture);
}
