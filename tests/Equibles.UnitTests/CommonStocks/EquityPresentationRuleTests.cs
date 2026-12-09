using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks;

// The shapes are recorded production rows (2026-12-06): a capture that withdrew a company's presented line left it out of
// the live directory while another of its lines traded.
public class EquityPresentationRuleTests
{
    private static readonly string[] MilanAfterHours = ["MTAH"];

    [Fact]
    public void Replacement_WithdrawnLineBesideANewIsin_MovesToTheNewShare()
    {
        // Commerzbank: XETR:CBK0 on the old ISIN is withdrawn, XETR:CBK trades on the new one.
        var issuer = Issuer();
        var old = Line(issuer, "DE000A41YE64", "DE", "XETR", "CBK0", active: false);
        var current = Line(issuer, "DE000CBK1001", "DE", "XETR", "CBK");
        Present(issuer, old);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeSameAs(current);
    }

    [Fact]
    public void Replacement_SameTickerUnderANewIsin_MovesToTheReissuedLine()
    {
        // Most of the cohort: a venue renumbers a share, so the same MIC:TICKER now trades under a new ISIN.
        var issuer = Issuer();
        var old = Line(issuer, "FR0010641449", "FR", "ALXP", "ALAGR", active: false);
        var reissued = Line(issuer, "FR001401BA75", "FR", "ALXP", "ALAGR");
        Present(issuer, old);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeSameAs(reissued);
    }

    [Fact]
    public void Replacement_UnverifiedLine_MovesToAVerifiedLineOfTheSameShare()
    {
        // Euronext: XLIS:ENXP is active but was never verified; XPAR:ENX is the same share, verified and trading.
        var issuer = Issuer();
        var lisbon = Line(issuer, "NL0006294274", "PT", "XLIS", "ENXP", verified: false);
        var paris = Line(lisbon.Security, "FR", "XPAR", "ENX");
        Present(issuer, lisbon);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeSameAs(paris);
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

        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeSameAs(helsinki);
    }

    [Fact]
    public void Replacement_EeaShareWithNoLineInItsOwnCountry_PrefersAnotherEeaMarketOverAnEarlierForeignOne()
    {
        // A Dutch share on Brussels is home under the EEA passport; its Zurich line, admitted earlier, trades abroad.
        var issuer = Issuer();
        var old = Line(issuer, "NL0010832176", "BE", "XBRU", "ARGX", active: false);
        var zurich = Line(issuer, "NL0010832999", "CH", "XSWX", "ARGX");
        zurich.ListedOn = new DateOnly(2014, 7, 9);
        var brussels = Line(zurich.Security, "BE", "XBRU", "ARGX");
        brussels.ListedOn = new DateOnly(2016, 1, 4);
        Present(issuer, old);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeSameAs(brussels);
    }

    [Fact]
    public void Replacement_HealthyPresentedLine_StaysWhenAnotherLineArrives()
    {
        var issuer = Issuer();
        var presented = Line(issuer, "DE000CBK1001", "DE", "XETR", "CBK");
        Line(presented.Security, "IT", "BGEM", "1CBK");
        Present(issuer, presented);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeNull();
    }

    [Fact]
    public void Replacement_CompanyWithACik_IsNeverMoved()
    {
        var issuer = Issuer();
        issuer.Cik = "0001234567";
        var old = Line(issuer, "DE000A41YE64", "DE", "XETR", "CBK0", active: false);
        Line(issuer, "DE000CBK1001", "DE", "XETR", "CBK");
        Present(issuer, old);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeNull();
    }

    [Fact]
    public void Replacement_ExchangeTradedProduct_IsNeverChosen()
    {
        var issuer = Issuer();
        var old = Line(issuer, "DE000A41YE64", "DE", "XETR", "CBK0", active: false);
        var note = Line(issuer, "DE000CBK1NOT", "DE", "XETR", "CBKN");
        note.Security.SecurityType = EquitySecurityKind.ExchangeTradedNote;
        Present(issuer, old);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeNull();
    }

    [Fact]
    public void Replacement_NoLineThatCanPresent_LeavesThePresentation()
    {
        var issuer = Issuer();
        var old = Line(issuer, "DE000A41YE64", "DE", "XETR", "CBK0", active: false);
        Line(issuer, "DE000CBK1001", "DE", "XETR", "CBK", verified: false);
        Present(issuer, old);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeNull();
    }

    [Fact]
    public void Replacement_ExtendedSessionLine_GivesWayToARegularLineOfItsOwnShareOnly()
    {
        var issuer = Issuer();
        var afterHours = Line(issuer, "IT0003128367", "IT", "MTAH", "2ENEL");
        var otherShare = Line(issuer, "IT0003128999", "IT", "MTAA", "ENELX");
        Present(issuer, afterHours);

        EquityPresentationRule
            .Replacement(issuer, MilanAfterHours)
            .Should()
            .BeNull("another share's regular line never takes an extended-session presentation");
        EquityPresentationRule
            .Replacement(issuer, [])
            .Should()
            .BeNull("without session codes the after-hours line is a regular line");

        var regular = Line(afterHours.Security, "IT", "MTAA", "ENEL");
        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeSameAs(regular);
        otherShare.Should().NotBeSameAs(regular);
    }

    [Fact]
    public void Replacement_BrokenLine_NeverMovesOntoAnExtendedSessionLine()
    {
        var issuer = Issuer();
        var old = Line(issuer, "IT0003128367", "IT", "MTAA", "ENEL", active: false);
        Line(old.Security, "IT", "MTAH", "2ENEL");
        Present(issuer, old);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeNull();
    }

    [Fact]
    public void Replacement_UsPresentation_IsNeverMoved()
    {
        var issuer = Issuer();
        var us = Line(issuer, null, "US", null, "CBKGY", active: false);
        Line(issuer, "DE000CBK1001", "DE", "XETR", "CBK");
        Present(issuer, us);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeNull();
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
        bool verified = true
    )
    {
        var security = new EquitySecurity { Issuer = issuer, Isin = isin };
        issuer.Securities.Add(security);
        return Line(security, country, mic, ticker, active, verified);
    }

    private static EquityListing Line(
        EquitySecurity security,
        string country,
        string mic,
        string ticker,
        bool active = true,
        bool verified = true
    )
    {
        var listing = new EquityListing
        {
            Security = security,
            MarketCountryCode = country,
            MarketIdentifierCode = mic,
            Ticker = ticker,
            Active = active,
            IsDirectoryListed = active,
            IdentityState = verified ? EquityIdentityState.Verified : EquityIdentityState.Legacy,
        };
        security.Listings.Add(listing);
        return listing;
    }
}
