using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.CommonStocks;

public class DatedUsSymbolTests
{
    [Theory]
    [InlineData("LO@2015-06-15", "LO", 2015, "LO@2015-06-15")]
    [InlineData("  lo@2015-06-15 ", "LO", 2015, "LO@2015-06-15")]
    [InlineData("brk.b@2015", "BRK.B", 2015, "BRK.B@2015")]
    public void TryParse_DateOrYear_ReadsTheTickerApartFromTheDate(
        string symbol,
        string ticker,
        int year,
        string canonical
    )
    {
        DatedUsSymbol.TryParse(symbol, out var parsed).Should().BeTrue();

        parsed.Ticker.Should().Be(ticker);
        parsed.Year.Should().Be(year);
        parsed.ToString().Should().Be(canonical);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("LO")]
    [InlineData("LO@")]
    [InlineData("@2015-06-15")]
    [InlineData("LO@2015-6-15")]
    [InlineData("LO@2015-02-30")]
    [InlineData("LO@15")]
    [InlineData("LO@0000")]
    [InlineData("LO@2015-06-15@2015")]
    [InlineData("LO @ 2015")]
    [InlineData("XPAR:AIR@2015-06-15")]
    public void TryParse_AnythingElse_IsNoDatedSymbol(string symbol)
    {
        DatedUsSymbol.TryParse(symbol, out var parsed).Should().BeFalse();
        parsed.Should().BeNull();
    }

    // No spelling can name both a retired US line and a listing abroad, or pass for a plain ticker.
    [Theory]
    [InlineData("LO@2015-06-15", true)]
    [InlineData("XPAR:AIR", false)]
    [InlineData("XPAR:AIR@2015", false)]
    [InlineData("LO", false)]
    public void TryParse_IsDisjointFromVenueSymbolsAndPlainTickers(string symbol, bool dated)
    {
        DatedUsSymbol.TryParse(symbol, out _).Should().Be(dated);

        if (dated)
        {
            EquityListingSymbol.TryParse(symbol, out _, out _).Should().BeFalse();
            TickerNormalizer.Normalize(symbol).Should().BeNull();
        }
    }

    [Theory]
    [InlineData("LO")]
    [InlineData("BRK-B")]
    [InlineData("M&M")]
    public void Of_ReadsBackFromAUrlPathSegment(string ticker)
    {
        var symbol = DatedUsSymbol.Of(Retired(ticker, new DateOnly(2015, 6, 15)));

        var typed = new Uri($"https://example.test/v1/stocks/{symbol}/prices");
        var escaped = new Uri(
            $"https://example.test/v1/stocks/{Uri.EscapeDataString(symbol)}/prices"
        );

        typed.Segments[3].TrimEnd('/').Should().Be(symbol);
        Uri.UnescapeDataString(escaped.Segments[3].TrimEnd('/')).Should().Be(symbol);
        DatedUsSymbol.TryParse(symbol, out var parsed).Should().BeTrue();
        parsed.Ticker.Should().Be(ticker);
        parsed.DelistedOn.Should().Be(new DateOnly(2015, 6, 15));
    }

    [Fact]
    public void Of_OnlyARetiredUsLineWithADelistingDateHasOne()
    {
        var day = new DateOnly(2015, 6, 15);
        var trading = Retired("LO", day);
        trading.Active = true;
        var abroad = Retired("LO", day);
        abroad.MarketCountryCode = "FR";

        DatedUsSymbol.Of(Retired("LO", day)).Should().Be("LO@2015-06-15");
        DatedUsSymbol.Of(Retired("LO", null)).Should().BeNull();
        DatedUsSymbol.Of(trading).Should().BeNull();
        DatedUsSymbol.Of(abroad).Should().BeNull();
        DatedUsSymbol.Of(null).Should().BeNull();
    }

    private static EquityListing Retired(string ticker, DateOnly? delistedOn) =>
        new()
        {
            Ticker = ticker,
            MarketCountryCode = "US",
            Active = false,
            DelistedOn = delistedOn,
        };
}
