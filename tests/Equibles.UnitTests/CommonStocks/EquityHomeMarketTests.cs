using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks;

// The in-memory rule and the query predicate give one answer for every shape; ISINs are recorded production rows.
public class EquityHomeMarketTests
{
    [Theory]
    [InlineData("DE0007164600", "DE", true)] // SAP in Frankfurt: its own country
    [InlineData("NL0010832176", "BE", true)] // argenx in Brussels: an EEA share on another EEA market
    [InlineData("LU1598757687", "NL", true)] // ArcelorMittal in Amsterdam
    [InlineData("IS0000000040", "DK", true)] // Embla Medical in Copenhagen: Iceland is in the EEA
    [InlineData("JE00BRX98089", "NL", true)] // CVC in Amsterdam: a Jersey company lists wherever it trades
    [InlineData("KYG017191142", "HK", true)] // Alibaba in Hong Kong: Cayman
    [InlineData("MHY1096C1093", "NO", true)] // a Marshall Islands shipper in Oslo
    [InlineData("US0378331005", "GB", false)] // a US share quoted in London
    [InlineData("CH0012032048", "SE", false)] // a Swiss share in Stockholm: Switzerland is outside the EEA
    [InlineData("GB00B10RZP78", "SE", false)] // a UK share in Stockholm
    [InlineData("NL0010832176", "CH", false)] // an EEA share on a market outside it
    [InlineData("JE00BRX98089", null, false)] // a line whose market states no country is never home
    public void HomeListing_AgreesWithIsHome(string isin, string market, bool home)
    {
        EquityHomeMarket.IsHome(isin, market).Should().Be(home);
        EquityHomeMarket.HomeListing().Compile()(Listing(isin, market, null)).Should().Be(home);
    }

    [Theory]
    [InlineData("A1", true)] // incorporated in Canada: a Canadian line, which states no ISIN, is home
    [InlineData("NV", false)]
    public void HomeListing_CanadianLineWithoutAnIsin_IsHomeForACanadianCompany(
        string state,
        bool home
    ) => EquityHomeMarket.HomeListing().Compile()(Listing(null, "CA", state)).Should().Be(home);

    // Nokia on Xetra: an EEA share on an EEA market, quoted there without the company asking.
    [Fact]
    public void HomeListing_SecondLine_IsNeverHome()
    {
        var line = Listing("FI0009000681", "DE", null);
        EquityHomeMarket.HomeListing().Compile()(line).Should().BeTrue();

        line.IsSecondLine = true;

        EquityHomeMarket.HomeListing().Compile()(line).Should().BeFalse();
    }

    private static EquityListing Listing(string isin, string market, string state)
    {
        var issuer = new EquityIssuer { Name = "Test plc", StateOfIncorporation = state };
        var security = new EquitySecurity { Issuer = issuer, Isin = isin };
        return new EquityListing { Security = security, MarketCountryCode = market };
    }
}
