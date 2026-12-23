using Equibles.EquityMarkets.Data.Catalog;

namespace Equibles.UnitTests.EquityMarkets;

public class EquityQuotationUnitsTests
{
    [Theory]
    [InlineData("EUR", "EUR", 1)]
    [InlineData("NOK", "NOK", 1)]
    [InlineData("GBP", "GBP", 1)]
    [InlineData("CAD", "CAD", 1)]
    [InlineData("JPY", "JPY", 1)]
    [InlineData("INR", "INR", 1)]
    [InlineData("BRL", "BRL", 1)]
    [InlineData("KRW", "KRW", 1)]
    [InlineData("AUD", "AUD", 1)]
    [InlineData("SGD", "SGD", 1)]
    [InlineData("TWD", "TWD", 1)]
    [InlineData("IDR", "IDR", 1)]
    [InlineData("VND", "VND", 1)]
    [InlineData("CZK", "CZK", 1)]
    [InlineData("HUF", "HUF", 1)]
    [InlineData("ZAc", "ZAR", 0.01)]
    [InlineData("KWF", "KWD", 0.001)]
    [InlineData("GBp", "GBP", 0.01)]
    [InlineData("GBX", "GBP", 0.01)]
    public void KnownTokens_ResolveToIsoCurrencyAndMajorUnitMultiplier(
        string token,
        string currency,
        decimal multiplier
    )
    {
        EquityQuotationUnits.TryResolve(token, out var resolved, out var scale).Should().BeTrue();
        resolved.Should().Be(currency);
        scale.Should().Be(multiplier);
        EquityQuotationUnits.Matches(token, currency, multiplier).Should().BeTrue();
    }

    [Theory]
    [InlineData("gbp")]
    [InlineData("ZAC")]
    [InlineData("kwf")]
    [InlineData("ZZZ")]
    [InlineData("")]
    [InlineData(null)]
    public void UnknownTokens_NeverGuessAScale(string token)
    {
        EquityQuotationUnits.TryResolve(token, out var currency, out _).Should().BeFalse();
        currency.Should().BeNull();
        EquityQuotationUnits.Matches(token, "GBP", 1m).Should().BeFalse();
    }

    [Fact]
    public void Matches_RequiresBothTheCurrencyAndTheMultiplierTheListingStates()
    {
        EquityQuotationUnits.Matches("GBp", "GBP", 1m).Should().BeFalse();
        EquityQuotationUnits.Matches("GBP", "GBP", 0.01m).Should().BeFalse();
        EquityQuotationUnits.Matches("EUR", "USD", 1m).Should().BeFalse();
        EquityQuotationUnits.Matches("EUR", "EUR", null).Should().BeFalse();
        EquityQuotationUnits.Matches("ZAc", "ZAR", 1m).Should().BeFalse();
        EquityQuotationUnits.Matches("KWF", "KWD", 1m).Should().BeFalse();
    }
}
