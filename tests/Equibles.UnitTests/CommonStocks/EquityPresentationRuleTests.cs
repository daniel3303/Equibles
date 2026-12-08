using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;

namespace Equibles.UnitTests.CommonStocks;

// The shapes are recorded production rows (2026-12-06): a capture that withdrew a company's presented line left it out of
// the live directory while another of its lines traded.
public class EquityPresentationRuleTests
{
    private static readonly string[] MilanAfterHours = ["MTAH"];
    private static readonly IReadOnlyDictionary<string, string> Currencies =
        EquityMarketCatalog.MarketCurrencies;

    [Fact]
    public void Replacement_WithdrawnLineBesideANewIsin_MovesToTheNewShare()
    {
        // Commerzbank: XETR:CBK0 on the old ISIN is withdrawn, XETR:CBK trades on the new one.
        var issuer = Issuer();
        var old = Line(issuer, "DE000A41YE64", "DE", "XETR", "CBK0", active: false);
        var current = Line(issuer, "DE000CBK1001", "DE", "XETR", "CBK");
        Present(issuer, old);

        EquityPresentationRule
            .Replacement(issuer, MilanAfterHours, Currencies)
            .Should()
            .BeSameAs(current);
    }

    [Fact]
    public void Replacement_SameTickerUnderANewIsin_MovesToTheReissuedLine()
    {
        // Most of the cohort: a venue renumbers a share, so the same MIC:TICKER now trades under a new ISIN.
        var issuer = Issuer();
        var old = Line(issuer, "FR0010641449", "FR", "ALXP", "ALAGR", active: false);
        var reissued = Line(issuer, "FR001401BA75", "FR", "ALXP", "ALAGR");
        Present(issuer, old);

        EquityPresentationRule
            .Replacement(issuer, MilanAfterHours, Currencies)
            .Should()
            .BeSameAs(reissued);
    }

    [Fact]
    public void Replacement_UnverifiedLine_MovesToAVerifiedLineOfTheSameShare()
    {
        // Euronext: XLIS:ENXP is active but was never verified; XPAR:ENX is the same share, verified and trading.
        var issuer = Issuer();
        var lisbon = Line(issuer, "NL0006294274", "PT", "XLIS", "ENXP", verified: false);
        var paris = Line(lisbon.Security, "FR", "XPAR", "ENX");
        Present(issuer, lisbon);

        EquityPresentationRule
            .Replacement(issuer, MilanAfterHours, Currencies)
            .Should()
            .BeSameAs(paris);
    }

    [Fact]
    public void Replacement_TwoLinesOfTheNewShare_PrefersTheIsinsHomeMarket()
    {
        // UPM: the reissued share trades in Helsinki and on Borsa Italiana's global segment; Helsinki is its home.
        var issuer = Issuer();
        var old = Line(issuer, "FI0009005987", "FI", "XHEL", "UPM", active: false);
        var milan = Line(issuer, "FI4000603337", "IT", "BGEM", "1UPM");
        var helsinki = Line(milan.Security, "FI", "XHEL", "UPM");
        Present(issuer, old);

        EquityPresentationRule
            .Replacement(issuer, MilanAfterHours, Currencies)
            .Should()
            .BeSameAs(helsinki);
    }

    [Fact]
    public void Replacement_HealthyPresentedLine_StaysWhenAnotherLineArrives()
    {
        var issuer = Issuer();
        var presented = Line(issuer, "DE000CBK1001", "DE", "XETR", "CBK");
        Line(presented.Security, "IT", "BGEM", "1CBK");
        Present(issuer, presented);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours, Currencies).Should().BeNull();
    }

    [Fact]
    public void Replacement_CompanyWithACik_IsNeverMoved()
    {
        var issuer = Issuer();
        issuer.Cik = "0001234567";
        var old = Line(issuer, "DE000A41YE64", "DE", "XETR", "CBK0", active: false);
        Line(issuer, "DE000CBK1001", "DE", "XETR", "CBK");
        Present(issuer, old);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours, Currencies).Should().BeNull();
    }

    [Fact]
    public void Replacement_ExchangeTradedProduct_IsNeverChosen()
    {
        var issuer = Issuer();
        var old = Line(issuer, "DE000A41YE64", "DE", "XETR", "CBK0", active: false);
        var note = Line(issuer, "DE000CBK1NOT", "DE", "XETR", "CBKN");
        note.Security.SecurityType = EquitySecurityKind.ExchangeTradedNote;
        Present(issuer, old);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours, Currencies).Should().BeNull();
    }

    [Fact]
    public void Replacement_NoLineThatCanPresent_LeavesThePresentation()
    {
        var issuer = Issuer();
        var old = Line(issuer, "DE000A41YE64", "DE", "XETR", "CBK0", active: false);
        Line(issuer, "DE000CBK1001", "DE", "XETR", "CBK", verified: false);
        Present(issuer, old);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours, Currencies).Should().BeNull();
    }

    [Fact]
    public void Replacement_ExtendedSessionLine_GivesWayToARegularLineOfItsOwnShareOnly()
    {
        var issuer = Issuer();
        var afterHours = Line(issuer, "IT0003128367", "IT", "MTAH", "2ENEL");
        var otherShare = Line(issuer, "IT0003128999", "IT", "MTAA", "ENELX");
        Present(issuer, afterHours);

        EquityPresentationRule
            .Replacement(issuer, MilanAfterHours, Currencies)
            .Should()
            .BeNull("another share's regular line never takes an extended-session presentation");
        EquityPresentationRule
            .Replacement(issuer, [], Currencies)
            .Should()
            .BeNull("without session codes the after-hours line is a regular line");

        var regular = Line(afterHours.Security, "IT", "MTAA", "ENEL");
        EquityPresentationRule
            .Replacement(issuer, MilanAfterHours, Currencies)
            .Should()
            .BeSameAs(regular);
        otherShare.Should().NotBeSameAs(regular);
    }

    [Fact]
    public void Replacement_BrokenLine_NeverMovesOntoAnExtendedSessionLine()
    {
        var issuer = Issuer();
        var old = Line(issuer, "IT0003128367", "IT", "MTAA", "ENEL", active: false);
        Line(old.Security, "IT", "MTAH", "2ENEL");
        Present(issuer, old);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours, Currencies).Should().BeNull();
    }

    [Fact]
    public void Replacement_UsPresentation_IsNeverMoved()
    {
        var issuer = Issuer();
        var us = Line(issuer, null, "US", null, "CBKGY", active: false);
        Line(issuer, "DE000CBK1001", "DE", "XETR", "CBK");
        Present(issuer, us);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours, Currencies).Should().BeNull();
    }

    // Recorded 2026-12-08: Eiffage was presented by its dollar line on a Paris segment beside its euro line on Paris.
    [Fact]
    public void Replacement_LineQuotedOutsideItsMarketsCurrency_MovesToItsSharesLineInIt()
    {
        var issuer = Issuer();
        var dollars = Line(issuer, "FR0000130452", "FR", "XPMC", "FGRMC", currency: "USD");
        var euros = Line(dollars.Security, "FR", "XPAR", "FGR", currency: "EUR");
        Present(issuer, dollars);

        EquityPresentationRule
            .Replacement(issuer, MilanAfterHours, Currencies)
            .Should()
            .BeSameAs(euros);
    }

    // Recorded 2026-12-08: a Toronto unit's -U line trades in dollars beside its Canadian-dollar -UN line, with no ISIN
    // stated on the security.
    [Fact]
    public void Replacement_TorontoDollarUnitLine_MovesToTheCanadianDollarLine()
    {
        var issuer = Issuer();
        var dollars = Line(issuer, null, "CA", "XTSX", "PINE-U", currency: "USD");
        var loonies = Line(dollars.Security, "CA", "XTSX", "PINE-UN", currency: "CAD");
        Present(issuer, dollars);

        EquityPresentationRule
            .Replacement(issuer, MilanAfterHours, Currencies)
            .Should()
            .BeSameAs(loonies);
    }

    // Recorded 2026-12-08: Konami was presented by a yen-quoted London line; its share trades in yen in Tokyo, its ISIN's
    // country.
    [Fact]
    public void Replacement_LineQuotedInItsHomeCurrencyAbroad_MovesToItsHomeMarket()
    {
        var issuer = Issuer();
        var london = Line(issuer, "JP3300200007", "GB", "XLON", "KNM", currency: "JPY");
        var tokyo = Line(london.Security, "JP", "XTKS", "9766", currency: "JPY");
        Present(issuer, london);

        EquityPresentationRule
            .Replacement(issuer, MilanAfterHours, Currencies)
            .Should()
            .BeSameAs(tokyo);
    }

    // Recorded 2026-12-08: Tetragon's Amsterdam line trades only in dollars; its sterling London line is neither on that
    // market nor in its Guernsey ISIN's country, so Amsterdam keeps the company.
    [Fact]
    public void Replacement_DollarLineWithNoLineInItsMarketsCurrencyAtHome_IsKept()
    {
        var issuer = Issuer();
        var amsterdam = Line(issuer, "GG00B1RMC548", "NL", "XAMS", "TFG", currency: "USD");
        Line(amsterdam.Security, "GB", "XLON", "TFGS", currency: "GBP");
        Present(issuer, amsterdam);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours, Currencies).Should().BeNull();
    }

    private static EquityIssuer Issuer() => new() { Name = "Test AG" };

    private static void Present(EquityIssuer issuer, EquityListing listing) =>
        issuer.Presentation = new EquityIssuerPresentation
        {
            Issuer = issuer,
            Listing = listing,
            EquityListingId = listing.Id,
        };

    private static EquityListing Line(
        EquityIssuer issuer,
        string isin,
        string country,
        string mic,
        string ticker,
        bool active = true,
        bool verified = true,
        string currency = null
    )
    {
        var security = new EquitySecurity { Issuer = issuer, Isin = isin };
        issuer.Securities.Add(security);
        return Line(security, country, mic, ticker, active, verified, currency);
    }

    private static EquityListing Line(
        EquitySecurity security,
        string country,
        string mic,
        string ticker,
        bool active = true,
        bool verified = true,
        string currency = null
    )
    {
        var listing = new EquityListing
        {
            Security = security,
            MarketCountryCode = country,
            MarketIdentifierCode = mic,
            Ticker = ticker,
            TradingCurrency = currency,
            Active = active,
            IsDirectoryListed = active,
            IdentityState = verified ? EquityIdentityState.Verified : EquityIdentityState.Legacy,
        };
        security.Listings.Add(listing);
        return listing;
    }
}
