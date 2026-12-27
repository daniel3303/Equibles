using System.Globalization;
using Equibles.Sec.Repositories.Models;

namespace Equibles.UnitTests.Sec;

public class NCenPerShareValuesTests
{
    [Theory]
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

    private static decimal? Number(string value) =>
        value == null ? null : decimal.Parse(value, CultureInfo.InvariantCulture);
}
