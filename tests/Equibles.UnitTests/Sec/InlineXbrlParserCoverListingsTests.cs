using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Pins ParseEnvelope's cover-page 12(b) extraction: the three whitelisted
/// dei nonNumeric tags pair into listings by shared contextRef — the
/// per-security context a multi-listing cover dimensions on a class axis, or
/// the dimensionless context of a single-listing cover — with no context
/// resolution at all, so listings survive documents whose contexts the numeric
/// path would reject. General narrative nonNumeric text must never leak in.
/// </summary>
public class InlineXbrlParserCoverListingsTests
{
    private const string DocOpen =
        "<html "
        + "xmlns=\"http://www.w3.org/1999/xhtml\" "
        + "xmlns:ix=\"http://www.xbrl.org/2013/inlineXBRL\" "
        + "xmlns:xbrli=\"http://www.xbrl.org/2003/instance\" "
        + "xmlns:xbrldi=\"http://xbrl.org/2006/xbrldi\" "
        + "xmlns:dei=\"http://xbrl.sec.gov/dei/2023\" "
        + "xmlns:us-gaap=\"http://fasb.org/us-gaap/2023\""
        + "><body>";

    private const string DocClose = "</body></html>";

    [Fact]
    public void ParseEnvelope_MultiListingCover_PairsTitleSymbolExchangeByContext()
    {
        // A bankrupt-retailer shape: common stock plus two listed baby bonds,
        // each 12(b) row in its own per-security context.
        var html =
            DocOpen
            + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Common\">Common Stock, par value $0.01 per share</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Common\">QVCGA</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Common\">NASDAQ</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Notes68\">6.875% Senior Secured Notes due 2068</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Notes68\">QVCC</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Notes68\">NASDAQ</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Notes67\">6.375% Senior Secured Notes due 2067</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Notes67\">QVCD</ix:nonNumeric>"
            + DocClose;

        var listings = new InlineXbrlParser().ParseEnvelope(html).CoverListings;

        listings.Should().HaveCount(3);
        listings[0].Title.Should().Be("Common Stock, par value $0.01 per share");
        listings[0].TradingSymbol.Should().Be("QVCGA");
        listings[0].ExchangeName.Should().Be("NASDAQ");
        listings[1].Title.Should().Be("6.875% Senior Secured Notes due 2068");
        listings[1].TradingSymbol.Should().Be("QVCC");
        listings[2].TradingSymbol.Should().Be("QVCD");
        listings[2].ExchangeName.Should().BeNull("this row's context filed no exchange fact");
    }

    [Fact]
    public void ParseEnvelope_CombinedFilingCover_NamesEachRowsRegistrant()
    {
        // A REIT and its operating partnership file one 10-K: every context names the REIT's CIK,
        // the REIT's preferred sits on a class axis only, and the partnership's own row carries
        // its legal-entity member.
        const string Cik = "0001301236";
        string Context(string id, string members) =>
            $"<xbrli:context id=\"{id}\"><xbrli:entity><xbrli:identifier scheme=\"http://www.sec.gov/CIK\">{Cik}</xbrli:identifier>"
            + $"<xbrli:segment>{members}</xbrli:segment></xbrli:entity>"
            + "<xbrli:period><xbrli:startDate>2025-01-01</xbrli:startDate><xbrli:endDate>2025-12-31</xbrli:endDate></xbrli:period></xbrli:context>";
        const string ClassMember =
            "<xbrldi:explicitMember dimension=\"us-gaap:StatementClassOfStockAxis\">soho:SeriesBMember</xbrldi:explicitMember>";
        var html =
            DocOpen
            + "<ix:header><ix:resources>"
            + Context("Pref", ClassMember)
            + Context(
                "OpNotes",
                ClassMember
                    + "<xbrldi:explicitMember dimension=\"dei:LegalEntityAxis\">soho:SotherlyHotelsLpMember</xbrldi:explicitMember>"
            )
            + "</ix:resources></ix:header>"
            + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Pref\">8.0% Series B Preferred Stock</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Pref\">SOHOB</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"OpNotes\">7.0% Notes due 2030</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"OpNotes\">SOHOL</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Undeclared\">Common Stock</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Undeclared\">SOHO</ix:nonNumeric>"
            + DocClose;

        var listings = new InlineXbrlParser().ParseEnvelope(html).CoverListings;

        listings
            .Select(l => (l.TradingSymbol, l.FilerCik, l.IsCoRegistrantRow))
            .Should()
            .Equal(("SOHOB", Cik, false), ("SOHOL", Cik, true), ("SOHO", null, false));
    }

    [Fact]
    public void ParseEnvelope_SingleListingDimensionlessCover_YieldsOneListing()
    {
        var html =
            DocOpen
            + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"C0\">Common Stock, no par value</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"C0\">ACME</ix:nonNumeric>"
            + DocClose;

        var listing = new InlineXbrlParser()
            .ParseEnvelope(html)
            .CoverListings.Should()
            .ContainSingle()
            .Subject;

        listing.Title.Should().Be("Common Stock, no par value");
        listing.TradingSymbol.Should().Be("ACME");
    }

    [Fact]
    public void ParseEnvelope_SymbolWithoutTitleInContext_YieldsNoListing()
    {
        // dei:TradingSymbol also appears outside the 12(b) table (e.g. the
        // document-information block); a context with no title is not a
        // registration row.
        var html =
            DocOpen
            + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"DocInfo\">ACME</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:EntityRegistrantName\" contextRef=\"DocInfo\">Acme Corp</ix:nonNumeric>"
            + DocClose;

        new InlineXbrlParser().ParseEnvelope(html).CoverListings.Should().BeEmpty();
    }

    [Fact]
    public void ParseEnvelope_EscapedTitleMarkup_CollapsesToPlainText()
    {
        // escape="true" titles carry nested markup; TextContent folds it in
        // with newlines and runs of spaces that must collapse to single spaces.
        var html =
            DocOpen
            + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"C1\" escape=\"true\">Depositary Shares, each representing\n      a 1/1,000th interest in a share of <span>Series A Preferred Stock</span></ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"C1\">ACME-PA</ix:nonNumeric>"
            + DocClose;

        var listing = new InlineXbrlParser()
            .ParseEnvelope(html)
            .CoverListings.Should()
            .ContainSingle()
            .Subject;

        listing
            .Title.Should()
            .Be(
                "Depositary Shares, each representing a 1/1,000th interest in a share of Series A Preferred Stock"
            );
    }

    [Fact]
    public void ParseEnvelope_RepeatedFactInSameContext_KeepsFirstNonEmptyValue()
    {
        var html =
            DocOpen
            + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"C1\">Common Stock</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"C1\">Common Stock (restated rendering)</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"C1\">ACME</ix:nonNumeric>"
            + DocClose;

        var listing = new InlineXbrlParser()
            .ParseEnvelope(html)
            .CoverListings.Should()
            .ContainSingle()
            .Subject;

        listing.Title.Should().Be("Common Stock");
    }

    [Fact]
    public void Parse_UnchangedByCoverExtraction_StillReturnsNumericFacts()
    {
        // The numeric contract is untouched: Parse still returns the facts a
        // combined envelope carries, and the cover listings ride the same pass.
        var html =
            DocOpen
            + "<div style=\"display:none\"><ix:header><ix:resources>"
            + "<xbrli:context id=\"C1\">"
            + "  <xbrli:entity><xbrli:identifier scheme=\"x\">0</xbrli:identifier></xbrli:entity>"
            + "  <xbrli:period><xbrli:instant>2026-03-31</xbrli:instant></xbrli:period>"
            + "</xbrli:context>"
            + "<xbrli:unit id=\"usd\"><xbrli:measure>iso4217:USD</xbrli:measure></xbrli:unit>"
            + "</ix:resources></ix:header></div>"
            + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"C1\">Common Stock</ix:nonNumeric>"
            + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"C1\">ACME</ix:nonNumeric>"
            + "<ix:nonFraction name=\"us-gaap:Assets\" contextRef=\"C1\" unitRef=\"usd\" decimals=\"0\">1000</ix:nonFraction>"
            + DocClose;

        var result = new InlineXbrlParser().ParseEnvelope(html);

        result.Facts.Should().ContainSingle().Which.Value.Should().Be(1000m);
        result.CoverListings.Should().ContainSingle().Which.TradingSymbol.Should().Be("ACME");
    }

    [Fact]
    public void ParseEnvelope_MultiRowUntaggedContinuation_AppendsFollowingTitleRowsAndClassifies()
    {
        // Real shrunk SEC cover table shapes where the security noun sits on 1–2 untagged <tr>s below
        // the tagged row: Wintrust (WTFCN, 1 continuation row) and Bank of America (BML PrG & BAC/31B,
        // 2 continuation rows each).
        var html =
            DocOpen
            + "<table>"
            + "<tr>"
            + "  <td><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Wtfcn\">Depositary Shares, Each Representing a 1/125th Interest in a Share of</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Wtfcn\">WTFCN</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Wtfcn\">The Nasdaq Global Select Market</ix:nonNumeric></td>"
            + "</tr>"
            + "<tr>"
            + "  <td>6.875% Fixed-Rate Reset Non-Cumulative Perpetual Preferred Stock, Series F</td>"
            + "  <td>&#160;</td>"
            + "  <td>&#160;</td>"
            + "</tr>"
            + "<tr>"
            + "  <td><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"BmlPrG\">Depositary Shares, each representing a 1/1,200th interest in a share of</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"BmlPrG\">BML PrG</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"BmlPrG\">New York Stock Exchange</ix:nonNumeric></td>"
            + "</tr>"
            + "<tr>"
            + "  <td>Bank of America Corporation Floating Rate</td>"
            + "  <td></td>"
            + "  <td></td>"
            + "</tr>"
            + "<tr>"
            + "  <td>Non-Cumulative Preferred Stock, Series 1</td>"
            + "  <td></td>"
            + "  <td></td>"
            + "</tr>"
            + "<tr>"
            + "  <td><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Bac31B\">2.676% Fixed/Floating Rate</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Bac31B\">BAC/31B</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Bac31B\">New York Stock Exchange</ix:nonNumeric></td>"
            + "</tr>"
            + "<tr>"
            + "  <td>Senior Medium-Term</td>"
            + "  <td></td>"
            + "  <td></td>"
            + "</tr>"
            + "<tr>"
            + "  <td>Notes, Series N, due March 2031</td>"
            + "  <td></td>"
            + "  <td></td>"
            + "</tr>"
            + "</table>"
            + DocClose;

        var listings = new InlineXbrlParser().ParseEnvelope(html).CoverListings;

        listings.Should().HaveCount(3);
        listings[0]
            .Title.Should()
            .Be(
                "Depositary Shares, Each Representing a 1/125th Interest in a Share of 6.875% Fixed-Rate Reset Non-Cumulative Perpetual Preferred Stock, Series F"
            );
        ListedSecurityClassifier
            .Classify(listings[0].Title)
            .Should()
            .Be(ListedSecurityType.PreferredShares);

        listings[1]
            .Title.Should()
            .Be(
                "Depositary Shares, each representing a 1/1,200th interest in a share of Bank of America Corporation Floating Rate Non-Cumulative Preferred Stock, Series 1"
            );
        ListedSecurityClassifier
            .Classify(listings[1].Title)
            .Should()
            .Be(ListedSecurityType.PreferredShares);

        listings[2]
            .Title.Should()
            .Be("2.676% Fixed/Floating Rate Senior Medium-Term Notes, Series N, due March 2031");
        ListedSecurityClassifier
            .Classify(listings[2].Title)
            .Should()
            .Be(ListedSecurityType.DebtSecurities);
    }

    [Fact]
    public void ParseEnvelope_SameBlockTrailingUntaggedText_RecoversRemainderWithoutMergingSiblingSecurity()
    {
        // BWBBP shares one <td> across two <p> blocks (Common Stock and Depositary Shares with
        // trailing untagged preferred terms); RILYL leaves an unclosed parenthetical outside the tag;
        // JEF closes </ix:nonNumeric> mid-word ("per sha" + "re").
        var html =
            DocOpen
            + "<table>"
            + "<tr>"
            + "  <td>"
            + "    <p><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Common\">Common Stock, $0.01 par value</ix:nonNumeric></p>"
            + "    <p><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Bwbbp\">Depositary Shares</ix:nonNumeric>, each representing a 1/100th interest in a share of 5.875% Non-Cumulative Perpetual Preferred Stock</p>"
            + "  </td>"
            + "  <td>"
            + "    <p><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Common\">BWB</ix:nonNumeric></p>"
            + "    <p><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Bwbbp\">BWBBP</ix:nonNumeric></p>"
            + "  </td>"
            + "  <td>"
            + "    <p><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Common\">The Nasdaq Stock Market LLC</ix:nonNumeric></p>"
            + "    <p><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Bwbbp\">The Nasdaq Stock Market LLC</ix:nonNumeric></p>"
            + "  </td>"
            + "</tr>"
            + "<tr>"
            + "  <td><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Rilyl\">6.75% Senior Notes due 2024 (</ix:nonNumeric>$25.00 par value per note)</td>"
            + "  <td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Rilyl\">RILYL</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Rilyl\">The Nasdaq Stock Market LLC</ix:nonNumeric></td>"
            + "</tr>"
            + "<tr>"
            + "  <td><span><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Jef\">Common Stock, par value $1.00 per sha</ix:nonNumeric></span><span>re</span></td>"
            + "  <td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Jef\">JEF</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Jef\">New York Stock Exchange</ix:nonNumeric></td>"
            + "</tr>"
            + "</table>"
            + DocClose;

        var listings = new InlineXbrlParser().ParseEnvelope(html).CoverListings;

        listings.Should().HaveCount(4);
        listings[0].TradingSymbol.Should().Be("BWB");
        listings[0].Title.Should().Be("Common Stock, $0.01 par value");
        ListedSecurityClassifier
            .Classify(listings[0].Title)
            .Should()
            .Be(ListedSecurityType.CommonShares);

        listings[1].TradingSymbol.Should().Be("BWBBP");
        listings[1]
            .Title.Should()
            .Be(
                "Depositary Shares, each representing a 1/100th interest in a share of 5.875% Non-Cumulative Perpetual Preferred Stock"
            );
        ListedSecurityClassifier
            .Classify(listings[1].Title)
            .Should()
            .Be(ListedSecurityType.PreferredShares);

        listings[2].TradingSymbol.Should().Be("RILYL");
        listings[2].Title.Should().Be("6.75% Senior Notes due 2024 ($25.00 par value per note)");
        ListedSecurityClassifier
            .Classify(listings[2].Title)
            .Should()
            .Be(ListedSecurityType.DebtSecurities);

        listings[3].TradingSymbol.Should().Be("JEF");
        listings[3].Title.Should().Be("Common Stock, par value $1.00 per share");
    }

    [Fact]
    public void ParseEnvelope_ContinuedAtChainOnTitle_FollowsChainAndMarksBrokenIncomplete()
    {
        var html =
            DocOpen
            + "<table>"
            + "<tr>"
            + "  <td><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Pref\" continuedAt=\"c1\">Depositary Shares,</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Pref\">ORCLPRD</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Pref\">NYSE</ix:nonNumeric></td>"
            + "</tr>"
            + "<tr>"
            + "  <td><ix:continuation id=\"c1\" continuedAt=\"c2\">each representing a 1/1,000th interest in a share of</ix:continuation></td>"
            + "  <td></td>"
            + "  <td></td>"
            + "</tr>"
            + "<tr>"
            + "  <td><ix:continuation id=\"c2\">6.50% Series D Mandatory Convertible Preferred Stock</ix:continuation></td>"
            + "  <td></td>"
            + "  <td></td>"
            + "</tr>"
            + "<tr>"
            + "  <td><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Broken\" continuedAt=\"missing\">Common Stock</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Broken\">ACME</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Broken\">NYSE</ix:nonNumeric></td>"
            + "</tr>"
            + "</table>"
            + DocClose;

        var listings = new InlineXbrlParser().ParseEnvelope(html).CoverListings;

        listings.Should().HaveCount(2);
        listings[0]
            .Title.Should()
            .Be(
                "Depositary Shares, each representing a 1/1,000th interest in a share of 6.50% Series D Mandatory Convertible Preferred Stock"
            );
        ListedSecurityClassifier
            .Classify(listings[0].Title)
            .Should()
            .Be(ListedSecurityType.PreferredShares);
        listings[1].TradingSymbol.Should().Be("ACME");
        listings[1].Title.Should().BeNull();
        listings[1].IsTitleIncomplete.Should().BeTrue();
    }

    [Theory]
    [InlineData("<td colspan=\"3\">Shares trade on the NYSE.</td>")]
    [InlineData("<td>(1) Issued by a subsidiary trust.</td><td></td><td></td>")]
    [InlineData("<td><sup>1</sup> Issued by a subsidiary trust.</td><td></td><td></td>")]
    [InlineData("<td>1. Issued by a subsidiary trust.</td><td></td><td></td>")]
    [InlineData("<td>* Registered solely as a co-obligation.</td><td></td><td></td>")]
    [InlineData("<td>Note: Par value is stated in euros.</td><td></td><td></td>")]
    [InlineData(
        "<td>Securities registered pursuant to Section 12(g) of the Act:</td><td></td><td></td>"
    )]
    [InlineData("<td>None</td><td></td><td></td>")]
    [InlineData("<td>Common Stock Purchase Warrants</td><td></td><td></td>")]
    [InlineData("<td>Warrants to purchase Common Stock</td><td>ACMEW</td><td></td>")]
    [InlineData(
        "<td><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Notes\">5.00% Senior Notes due 2030</ix:nonNumeric></td><td></td><td></td>"
    )]
    public void ParseEnvelope_FollowingNonContinuationRow_IsNotAppendedToTitle(
        string followingRowCells
    )
    {
        var html =
            DocOpen
            + "<table>"
            + "<tr>"
            + "  <td><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Common\">Common Stock, $0.01 par value</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Common\">ACME</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Common\">NYSE</ix:nonNumeric></td>"
            + "</tr>"
            + $"<tr>{followingRowCells}</tr>"
            + "</table>"
            + DocClose;

        var listings = new InlineXbrlParser().ParseEnvelope(html).CoverListings;

        listings
            .First(l => l.TradingSymbol == "ACME")
            .Title.Should()
            .Be("Common Stock, $0.01 par value");
        ListedSecurityClassifier
            .Classify(listings.First(l => l.TradingSymbol == "ACME").Title)
            .Should()
            .Be(ListedSecurityType.CommonShares);
    }

    [Theory]
    [InlineData("<td><sup>1</sup> Issued by a subsidiary trust.</td><td></td><td></td>")]
    [InlineData("<td>1) Issued by a subsidiary trust.</td><td></td><td></td>")]
    public void ParseEnvelope_IncompleteTitleFollowedByFootnoteMarkupRow_RejectsFootnote(
        string footnoteRowCells
    )
    {
        var html =
            DocOpen
            + "<table>"
            + "<tr>"
            + "  <td><ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Dep\">Depositary Shares, each representing a 1/1,000th interest in a share of</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Dep\">ACMEP</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Dep\">NYSE</ix:nonNumeric></td>"
            + "</tr>"
            + $"<tr>{footnoteRowCells}</tr>"
            + "</table>"
            + DocClose;

        var listing = new InlineXbrlParser()
            .ParseEnvelope(html)
            .CoverListings.Should()
            .ContainSingle()
            .Subject;

        listing
            .Title.Should()
            .Be("Depositary Shares, each representing a 1/1,000th interest in a share of");
    }

    [Fact]
    public void ParseEnvelope_BrokenContinuationAndUnrelatedInlineXbrlInSameBlock_AreNotAbsorbed()
    {
        var html =
            DocOpen
            + "<table>"
            + "<tr>"
            + "  <td>"
            + "    <ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Broken\" continuedAt=\"c1\">Depositary Shares,</ix:nonNumeric>"
            + "    <ix:continuation id=\"c1\" continuedAt=\"missing\"> each representing a share of Series A Preferred Stock</ix:continuation>"
            + "  </td>"
            + "  <td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Broken\">BRKN</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Broken\">NYSE</ix:nonNumeric></td>"
            + "</tr>"
            + "<tr>"
            + "  <td>"
            + "    <ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Dei\">Common Stock</ix:nonNumeric>"
            + "    <span> — CIK <ix:nonNumeric name=\"dei:EntityCentralIndexKey\" contextRef=\"Dei\">0000000001</ix:nonNumeric></span>"
            + "  </td>"
            + "  <td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Dei\">ACME</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Dei\">NYSE</ix:nonNumeric></td>"
            + "</tr>"
            + "<tr>"
            + "  <td>"
            + "    <ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"Sup\">Common Stock</ix:nonNumeric><sup>1</sup>"
            + "  </td>"
            + "  <td><ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"Sup\">SUPX</ix:nonNumeric></td>"
            + "  <td><ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"Sup\">NYSE</ix:nonNumeric></td>"
            + "</tr>"
            + "</table>"
            + DocClose;

        var listings = new InlineXbrlParser().ParseEnvelope(html).CoverListings;

        listings.Should().HaveCount(3);
        listings.Single(l => l.TradingSymbol == "ACME").Title.Should().Be("Common Stock");
        listings.Single(l => l.TradingSymbol == "SUPX").Title.Should().Be("Common Stock");
        var broken = listings.Single(l => l.TradingSymbol == "BRKN");
        broken.Title.Should().BeNull();
        broken.IsTitleIncomplete.Should().BeTrue();
    }

    [Fact]
    public void ParseEnvelope_SameBlockContainingOtherCoverTags_KeepsTaggedTitleOnly()
    {
        // A narrative cover sentence placing title, symbol and exchange in one <p> must not fold
        // the symbol and exchange prose into the security title.
        var html =
            DocOpen
            + "<p>"
            + "<ix:nonNumeric name=\"dei:Security12bTitle\" contextRef=\"C1\">Common Stock, $0.01 par value</ix:nonNumeric>"
            + ", traded under the symbol "
            + "<ix:nonNumeric name=\"dei:TradingSymbol\" contextRef=\"C1\">ACME</ix:nonNumeric>"
            + " on the "
            + "<ix:nonNumeric name=\"dei:SecurityExchangeName\" contextRef=\"C1\">NYSE</ix:nonNumeric>."
            + "</p>"
            + DocClose;

        var listing = new InlineXbrlParser()
            .ParseEnvelope(html)
            .CoverListings.Should()
            .ContainSingle()
            .Subject;

        listing.Title.Should().Be("Common Stock, $0.01 par value");
        listing.TradingSymbol.Should().Be("ACME");
        listing.ExchangeName.Should().Be("NYSE");
    }
}
