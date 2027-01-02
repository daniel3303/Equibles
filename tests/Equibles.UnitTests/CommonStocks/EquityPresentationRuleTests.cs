using Equibles.CommonStocks.BusinessLogic.Directory;
using Equibles.CommonStocks.Data.Helpers;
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

    [Theory]
    [InlineData("CA", "NEOE", "SONY", EquitySecurityKind.DepositaryReceipt, false)]
    [InlineData("CA", "NEOE", "SHARE", EquitySecurityKind.OrdinaryShare, true)]
    [InlineData("US", "XNYS", "SONY", EquitySecurityKind.DepositaryReceipt, true)]
    [InlineData("NL", "XAMS", "ABN", EquitySecurityKind.DepositaryReceipt, true)]
    [InlineData("QY", "OTCM", "RHHBY", EquitySecurityKind.DepositaryReceipt, false)]
    public void IsEligible_DependsOnBothTheVenueAndSecurityKind(
        string country,
        string mic,
        string ticker,
        EquitySecurityKind kind,
        bool expected
    )
    {
        var line = Line(Issuer(), null, country, mic, ticker);
        line.Security.SecurityType = kind;

        EquityPresentationRule
            .IsEligible(line.Security, line, MilanAfterHours)
            .Should()
            .Be(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Replacement_HomeLineWithdrawn_CanadianReceiptCannotTakeOver(bool anotherShareLine)
    {
        var issuer = Issuer();
        var home = Line(issuer, "JP3435000009", "JP", "XTKS", "6758", active: false);
        home.Security.SecurityType = EquitySecurityKind.OrdinaryShare;
        var receipt = Line(issuer, "CA83572B1094", "CA", "NEOE", "SONY");
        receipt.Security.SecurityType = EquitySecurityKind.DepositaryReceipt;
        receipt.ListedOn = new DateOnly(2021, 1, 1);
        var share = anotherShareLine ? Line(home.Security, "JP", "XNGO", "6758") : null;
        Present(issuer, home);

        EquityPresentationRule.Replacement(issuer, MilanAfterHours).Should().BeSameAs(share);
    }

    [Fact]
    public void Busier_CanadianReceiptCannotTakeOverFromAnOrdinaryShare()
    {
        var issuer = Issuer();
        var share = Line(issuer, null, "CA", "XTSE", "SHARE", currency: "CAD");
        share.Security.SecurityType = EquitySecurityKind.OrdinaryShare;
        var receipt = Line(issuer, "CA83572B1094", "CA", "NEOE", "SONY", currency: "CAD");
        receipt.Security.SecurityType = EquitySecurityKind.DepositaryReceipt;
        Present(issuer, share);
        var activity = Activity((share, Today, 1), (receipt, Today, 1_000));

        EquityPresentationRule
            .Busier(issuer, activity, MilanAfterHours, Today, Currencies)
            .Should()
            .BeNull();
    }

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

    // Roche's US receipt is an eighth of a share quoted in dollars: with the Zurich line withdrawn the company stays without a
    // live line rather than being priced and sized by it.
    [Fact]
    public void Replacement_UsOverTheCounterLine_IsNeverChosen()
    {
        var issuer = Issuer();
        var home = Line(issuer, "CH0012032048", "CH", "XSWX", "ROP", active: false);
        var receipt = Line(issuer, "US7711951043", "QY", "OTCM", "RHHBY");
        Present(issuer, home);

        EquityPresentationRule
            .IsEligible(receipt.Security, receipt, MilanAfterHours)
            .Should()
            .BeFalse();
        EquityPresentationRule.Replacement(issuer, MilanAfterHours, Currencies).Should().BeNull();
    }

    // Carlsberg's Copenhagen line is withdrawn: the company waits without a live line rather than being presented by a
    // Xetra quotation it never requested, and moves to a full line as soon as one trades.
    [Fact]
    public void Replacement_SecondLine_IsNeverChosen()
    {
        var issuer = Issuer();
        var home = Line(issuer, "DK0010181759", "DK", "XCSE", "CARL-B", active: false);
        var xetra = Line(home.Security, "DE", "XETR", "CBGB");
        xetra.IsSecondLine = true;
        Present(issuer, home);

        EquityPresentationRule.IsEligible(home.Security, xetra, MilanAfterHours).Should().BeFalse();
        EquityPresentationRule.Replacement(issuer, MilanAfterHours, Currencies).Should().BeNull();

        var paris = Line(home.Security, "FR", "XPAR", "CARLB");
        EquityPresentationRule
            .Replacement(issuer, MilanAfterHours, Currencies)
            .Should()
            .BeSameAs(paris);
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

    // Busier-line shapes and volumes are production rows read 2026-12-09 (30-day volume, newest session with volume).
    private static readonly DateOnly Today = new(2026, 12, 9);

    [Fact]
    public void Busier_ThinLineOfTheSameShare_GivesWayToTheBusiestLineOfItsMarket()
    {
        // Eiffage: presented by XPMC:FGRMC, a dollar line of the share that traded 1,035 shares, while XPAR:FGR traded
        // 4.68 million.
        var issuer = Issuer();
        var dollars = Line(issuer, "FR0000130452", "FR", "XPMC", "FGRMC");
        var paris = Line(dollars.Security, "FR", "XPAR", "FGR");
        Present(issuer, dollars);
        var activity = Activity(
            (dollars, Today.AddDays(-1), 1_035),
            (paris, Today.AddDays(-1), 4_680_161)
        );

        EquityPresentationRule
            .Busier(issuer, activity, MilanAfterHours, Today)
            .Should()
            .BeSameAs(paris);
        EquityPresentationRule
            .ApplyBusier([issuer], activity, MilanAfterHours, Today)
            .Should()
            .Be(1);
        issuer.Presentation.Listing.Should().BeSameAs(paris);
        issuer.Presentation.PreviousListing.Should().BeSameAs(dollars);
    }

    [Fact]
    public void Busier_LineWithNoVolume_GivesWayToALineOfItsMarketThatTrades()
    {
        // Antofagasta: presented by XLON:70GD, a preference share with no session with volume, beside XLON:ANTO.
        var issuer = Issuer();
        var preference = Line(issuer, "GB0000455849", "GB", "XLON", "70GD");
        var ordinary = Line(issuer, "GB0000456144", "GB", "XLON", "ANTO");
        Present(issuer, preference);
        var activity = Activity((ordinary, Today.AddDays(-1), 31_041_426));

        EquityPresentationRule
            .Busier(issuer, activity, MilanAfterHours, Today)
            .Should()
            .BeSameAs(ordinary);
    }

    [Fact]
    public void Busier_LineAtAFifthOfTheOther_Stays()
    {
        var issuer = Issuer();
        var presented = Line(issuer, "DK0010181676", "DK", "XCSE", "CARL-A");
        var other = Line(issuer, "DK0010181759", "DK", "XCSE", "CARL-B");
        Present(issuer, presented);
        var activity = Activity(
            (presented, Today.AddDays(-1), 1_000_000),
            (other, Today.AddDays(-1), 5_148_820)
        );

        EquityPresentationRule.Busier(issuer, activity, MilanAfterHours, Today).Should().BeNull();
    }

    [Fact]
    public void Busier_ClassAShareUnderATenthOfClassB_GivesWayToClassB()
    {
        // Carlsberg: CARL-A traded 11,428 shares, CARL-B 5.15 million.
        var issuer = Issuer();
        var classA = Line(issuer, "DK0010181676", "DK", "XCSE", "CARL-A");
        var classB = Line(issuer, "DK0010181759", "DK", "XCSE", "CARL-B");
        Present(issuer, classA);
        var activity = Activity(
            (classA, Today.AddDays(-1), 11_428),
            (classB, Today.AddDays(-1), 5_148_820)
        );

        EquityPresentationRule
            .Busier(issuer, activity, MilanAfterHours, Today)
            .Should()
            .BeSameAs(classB);
    }

    [Fact]
    public void Busier_TwoThinLinesTradingInTurn_MoveTheCompanyOnce()
    {
        // Josapar's shape: two thin lines of one company that trade in turn. The company leaves the line with no volume
        // once, and never moves back, since every move needs the other line ten times busier over 30 days.
        var issuer = Issuer();
        var preferred = Line(issuer, "BRJOPAACNPR2", "BR", "BVMF", "JOPA4");
        var ordinary = Line(issuer, "BRJOPAACNOR5", "BR", "BVMF", "JOPA3");
        Present(issuer, preferred);
        (EquityListing Line, int Day, long Volume)[] trades =
        [
            (ordinary, -1, 100),
            (preferred, 14, 10),
            (ordinary, 29, 100),
            (preferred, 44, 10),
            (ordinary, 59, 100),
            (preferred, 74, 10),
            (ordinary, 89, 100),
        ];

        var moves = 0;
        for (var day = 0; day <= 90; day++)
        {
            var activity = trades
                .Where(trade =>
                    trade.Day <= day && trade.Day > day - EquityPresentationRule.VolumeDays
                )
                .GroupBy(trade => trade.Line.Id)
                .ToDictionary(
                    group => group.Key,
                    group => new EquityLineActivity(
                        Today.AddDays(group.Max(trade => trade.Day)),
                        group.Sum(trade => trade.Volume)
                    )
                );
            moves += EquityPresentationRule.ApplyBusier(
                [issuer],
                activity,
                MilanAfterHours,
                Today.AddDays(day)
            );
        }

        moves.Should().Be(1);
        issuer.Presentation.Listing.Should().BeSameAs(ordinary);
    }

    [Fact]
    public void Busier_OtherLineWithNoSessionInTheQuietWindow_NeverTakesOver()
    {
        // Josapar: JOPA4 has no volume and JOPA3 last traded 100 shares on 2026-11-13; neither trades.
        var issuer = Issuer();
        var preferred = Line(issuer, "BRJOPAACNPR2", "BR", "BVMF", "JOPA4");
        var ordinary = Line(issuer, "BRJOPAACNOR5", "BR", "BVMF", "JOPA3");
        Present(issuer, preferred);
        var activity = Activity((ordinary, new DateOnly(2026, 11, 13), 100));

        EquityPresentationRule.Busier(issuer, activity, MilanAfterHours, Today).Should().BeNull();
    }

    [Fact]
    public void Busier_BusierLineOnAnotherMarket_NeverTakesOver()
    {
        var issuer = Issuer();
        var helsinki = Line(issuer, "FI0009000202", "FI", "XHEL", "KESKOB");
        var stockholm = Line(helsinki.Security, "SE", "XSTO", "KESKOB");
        Present(issuer, helsinki);
        var activity = Activity(
            (helsinki, Today.AddDays(-1), 1_000),
            (stockholm, Today.AddDays(-1), 19_355_158)
        );

        EquityPresentationRule.Busier(issuer, activity, MilanAfterHours, Today).Should().BeNull();
    }

    [Fact]
    public void Busier_CompanyWithACik_NeverMoves()
    {
        var issuer = Issuer();
        issuer.Cik = "0001234567";
        var dollars = Line(issuer, "FR0000130452", "FR", "XPMC", "FGRMC");
        var paris = Line(dollars.Security, "FR", "XPAR", "FGR");
        Present(issuer, dollars);
        var activity = Activity(
            (dollars, Today.AddDays(-1), 1_035),
            (paris, Today.AddDays(-1), 4_680_161)
        );

        EquityPresentationRule.Busier(issuer, activity, MilanAfterHours, Today).Should().BeNull();
    }

    [Fact]
    public void Busier_ExchangeTradedProductLine_IsNeverChosen()
    {
        var issuer = Issuer();
        var share = Line(issuer, "DE0005194005", "DE", "XETR", "BYW");
        var fund = Line(issuer, "IE00BLB2CQ65", "DE", "XETR", "FLXD");
        fund.Security.SecurityType = EquitySecurityKind.ExchangeTradedFund;
        Present(issuer, share);
        var activity = Activity(
            (share, Today.AddDays(-1), 2_399),
            (fund, Today.AddDays(-1), 450_383)
        );

        EquityPresentationRule.Busier(issuer, activity, MilanAfterHours, Today).Should().BeNull();
    }

    [Fact]
    public void Busier_SeveralBusierLines_TheBusiestWins()
    {
        // IGL Spirits trades on both Indian exchanges; a third line is added to show the busiest of several wins.
        var issuer = Issuer();
        var bombay = Line(issuer, "INE2W6901017", "IN", "XBOM", "IGLSPIRITS");
        var national = Line(bombay.Security, "IN", "XNSE", "IGLSPIRITS");
        var smaller = Line(issuer, "INE0RLR01028", "IN", "XNSE", "IGLSPIRITS-PP");
        Present(issuer, bombay);
        var activity = Activity(
            (bombay, Today, 133_682),
            (smaller, Today, 1_500_000),
            (national, Today, 1_984_742)
        );

        EquityPresentationRule
            .Busier(issuer, activity, MilanAfterHours, Today)
            .Should()
            .BeSameAs(national);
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

    [Fact]
    public void Apply_HealthyForeignCurrencyLine_SetsPreviousListing()
    {
        var issuer = Issuer();
        var dollars = Line(issuer, "FR0000130452", "FR", "XPMC", "FGRMC", currency: "USD");
        var euros = Line(dollars.Security, "FR", "XPAR", "FGR", currency: "EUR");
        Present(issuer, dollars);

        EquityPresentationRule.Apply([issuer], MilanAfterHours, Currencies).Should().Be(1);

        issuer.Presentation.Listing.Should().BeSameAs(euros);
        issuer.Presentation.PreviousListing.Should().BeSameAs(dollars);
    }

    [Fact]
    public void Busier_MarketCurrencyLine_NeverMovesOntoBusierForeignCurrencyLine()
    {
        var issuer = Issuer();
        var euros = Line(issuer, "FR0000130452", "FR", "XPAR", "FGR", currency: "EUR");
        var dollars = Line(euros.Security, "FR", "XPMC", "FGRMC", currency: "USD");
        Present(issuer, euros);
        var activity = Activity(
            (euros, Today.AddDays(-1), 1_000),
            (dollars, Today.AddDays(-1), 500_000)
        );

        EquityPresentationRule
            .Busier(issuer, activity, MilanAfterHours, Today, Currencies)
            .Should()
            .BeNull();
    }

    [Fact]
    public void Apply_WithdrawnReplacementReturningToPreviousListing_ClearsPreviousListing()
    {
        var issuer = Issuer();
        var dollars = Line(issuer, "FR0000130452", "FR", "XPMC", "FGRMC", currency: "USD");
        var euros = Line(dollars.Security, "FR", "XPAR", "FGR", currency: "EUR");
        Present(issuer, dollars);
        EquityPresentationRule.Apply([issuer], MilanAfterHours, Currencies).Should().Be(1);
        issuer.Presentation.PreviousEquityListingId = dollars.Id;

        euros.Active = false;
        euros.IsDirectoryListed = false;

        EquityPresentationRule.Apply([issuer], MilanAfterHours, Currencies).Should().Be(1);
        issuer.Presentation.Listing.Should().BeSameAs(dollars);
        issuer.Presentation.PreviousListing.Should().BeNull();
        issuer.Presentation.PreviousEquityListingId.Should().BeNull();

        var fkOnly = Issuer();
        var oldDollars = Line(fkOnly, "FR0000130452", "FR", "XPMC", "FGRMC", currency: "USD");
        var withdrawnEuros = Line(
            oldDollars.Security,
            "FR",
            "XPAR",
            "FGR",
            active: false,
            currency: "EUR"
        );
        Present(fkOnly, withdrawnEuros);
        fkOnly.Presentation.PreviousEquityListingId = oldDollars.Id;

        EquityPresentationRule.Apply([fkOnly], MilanAfterHours, Currencies).Should().Be(1);
        fkOnly.Presentation.Listing.Should().BeSameAs(oldDollars);
        fkOnly.Presentation.PreviousListing.Should().BeNull();
        fkOnly.Presentation.PreviousEquityListingId.Should().BeNull();
    }

    [Fact]
    public void Busier_MarketCurrencyLine_NeverMovesOntoUncataloguedVenue()
    {
        var issuer = Issuer();
        var paris = Line(issuer, "FR0000130452", "FR", "XPAR", "FGR", currency: "EUR");
        var uncatalogued = Line(paris.Security, "FR", "XUNC", "FGRD", currency: "USD");
        var dollars = Line(paris.Security, "FR", "XPMC", "FGRMC", currency: "USD");
        Present(issuer, paris);
        var activity = Activity(
            (paris, Today.AddDays(-1), 1_000),
            (uncatalogued, Today.AddDays(-1), 20_000),
            (dollars, Today.AddDays(-1), 500_000)
        );

        EquityPresentationRule
            .Busier(issuer, activity, MilanAfterHours, Today, Currencies)
            .Should()
            .BeNull();

        var ukIssuer = Issuer();
        var london = Line(ukIssuer, "GB0000456144", "GB", "XLON", "ANTO", currency: "GBP");
        var aqs = Line(london.Security, "GB", "AQSE", "ANTQ", currency: "USD");
        Present(ukIssuer, london);
        var ukActivity = Activity(
            (london, Today.AddDays(-1), 1_000),
            (aqs, Today.AddDays(-1), 20_000)
        );

        EquityPresentationRule
            .Busier(ukIssuer, ukActivity, MilanAfterHours, Today, Currencies)
            .Should()
            .BeNull();
    }

    [Fact]
    public void PresentHomeLine_TakesThePresentationFromTheSameSharesLineOnAnotherMarket()
    {
        // An Austrian company held first by the line it requested on Xetra; its home market's line arrives later.
        var issuer = Issuer();
        var xetra = Line(issuer, "AT0000937503", "DE", "XETR", "VOE", currency: "EUR");
        Present(issuer, xetra);
        var home = Line(xetra.Security, "AT", "XWBO", "VOE", currency: "EUR");

        EquityPresentationRule.PresentHomeLine(issuer, home, MilanAfterHours).Should().BeTrue();

        issuer.Presentation.Listing.Should().BeSameAs(home);
        issuer.Presentation.PreviousListing.Should().BeSameAs(xetra);
        EquityPresentationRule.Replacement(issuer, MilanAfterHours, Currencies).Should().BeNull();
    }

    [Fact]
    public void PresentHomeLine_LeavesAnotherShareAnotherCountryACompanyWithACikAndTheSameMarket()
    {
        var issuer = Issuer();
        var presented = Line(issuer, "AT0000937503", "DE", "XETR", "VOE");
        Present(issuer, presented);
        var otherShare = Line(issuer, "AT0000A18XM4", "AT", "XWBO", "VOEP");
        var sameMarket = Line(presented.Security, "DE", "XETR", "VOE2");
        var unverified = Line(presented.Security, "AT", "XWBO", "VOE", verified: false);
        // A line outside the share's issuing country is never its home, whatever the directory that admitted it.
        var anotherCountry = Line(presented.Security, "CH", "XSWX", "VOE");

        EquityPresentationRule
            .PresentHomeLine(issuer, otherShare, MilanAfterHours)
            .Should()
            .BeFalse();
        EquityPresentationRule
            .PresentHomeLine(issuer, sameMarket, MilanAfterHours)
            .Should()
            .BeFalse();
        EquityPresentationRule
            .PresentHomeLine(issuer, unverified, MilanAfterHours)
            .Should()
            .BeFalse();
        EquityPresentationRule
            .PresentHomeLine(issuer, anotherCountry, MilanAfterHours)
            .Should()
            .BeFalse();
        var home = Line(presented.Security, "AT", "XWBO", "VOE");
        issuer.Cik = "0001234567";
        EquityPresentationRule.PresentHomeLine(issuer, home, MilanAfterHours).Should().BeFalse();
        issuer.Presentation.Listing.Should().BeSameAs(presented);
    }

    // The company's Vienna line ended with its ISIN, and the new share's register line takes the page from Xetra. An ended
    // second line on that market was never the share's home, so it hands nothing over.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void PresentHomeLine_FollowsOnlyAnEndedHomeLineToTheRegistersNewShare(
        bool secondLine,
        bool moves
    )
    {
        var issuer = Issuer();
        var xetra = Line(issuer, "AT0000937503", "DE", "XETR", "VOE");
        Present(issuer, xetra);
        var ended = Line(xetra.Security, "AT", "WBAH", "VOE", active: false);
        ended.DelistedOn = new DateOnly(2026, 12, 19);
        ended.IsSecondLine = secondLine;
        ended.SourceIdentifiers.Add(
            new EquityListingSourceIdentifier
            {
                Source = EquityMarketCatalog.RegisterDirectorySource,
            }
        );
        var home = Line(issuer, "AT0000A18XM4", "AT", "WBAH", "VOE");

        EquityPresentationRule
            .PresentHomeLine(issuer, home, MilanAfterHours, registerLed: true)
            .Should()
            .Be(moves);

        issuer.Presentation.Listing.Should().BeSameAs(moves ? home : xetra);
    }

    [Fact]
    public void Apply_PreferredLineBesideItsOrdinaryLine_MovesOnceAndStays()
    {
        var issuer = SharedIssuer(out var preferred, out var ordinary);
        preferred.Security.SharesOutstanding = ordinary.Security.SharesOutstanding = 204_757_766;
        preferred.Security.MarketCapitalization = 30_000_000_000_000;
        ordinary.Security.MarketCapitalization = 50_000_000_000_000;

        PreferOrdinary(issuer).Should().Be(1);

        issuer.Presentation.Listing.Should().BeSameAs(ordinary);
        issuer.Presentation.PreviousListing.Should().BeSameAs(preferred);
        foreach (var security in issuer.Securities)
        {
            security.SharesOutstanding.Should().Be(0, "a count may be the whole company's");
            security.MarketCapitalization.Should().Be(0);
        }
        PreferOrdinary(issuer).Should().Be(0);
        issuer.Presentation.Listing.Should().BeSameAs(ordinary);
        issuer.Presentation.PreviousListing.Should().BeSameAs(preferred);
    }

    [Fact]
    public void Busier_OrdinaryLineBesideAFarBusierPreferredLine_KeepsTheCompany()
    {
        var issuer = SharedIssuer(out var preferred, out var ordinary);
        PreferOrdinary(issuer);
        var activity = Activity(
            (preferred, Today.AddDays(-1), 1_000_000),
            (ordinary, Today.AddDays(-1), 10)
        );

        EquityPresentationRule
            .ApplyBusier(
                [issuer],
                activity,
                MilanAfterHours,
                Today,
                Currencies,
                EquityMarketCatalog.OrdinaryPresentedCodes
            )
            .Should()
            .Be(0);
        issuer.Presentation.Listing.Should().BeSameAs(ordinary);
    }

    [Theory]
    [InlineData("filer")]
    [InlineData("US presentation")]
    [InlineData("no ordinary line")]
    [InlineData("ordinary line withdrawn")]
    [InlineData("ordinary line unverified")]
    [InlineData("ordinary line abroad")]
    [InlineData("two ordinary classes")]
    [InlineData("kind not stated")]
    public void Apply_PreferredLineWithNoProvenOrdinaryLine_Stays(string shape)
    {
        var issuer = SharedIssuer(out var preferred, out var ordinary);
        preferred.Security.MarketCapitalization = 1_000;
        switch (shape)
        {
            case "filer":
                issuer.Cik = "0001234567";
                break;
            case "US presentation":
                preferred.MarketCountryCode = "US";
                break;
            case "no ordinary line":
                issuer.Securities.Remove(ordinary.Security);
                break;
            case "ordinary line withdrawn":
                ordinary.Active = false;
                break;
            case "ordinary line unverified":
                ordinary.IdentityState = EquityIdentityState.Legacy;
                break;
            case "ordinary line abroad":
                ordinary.MarketCountryCode = "DE";
                ordinary.MarketIdentifierCode = "XFRA";
                break;
            case "two ordinary classes":
                Line(issuer, "KR7000002000", "KR", "XKOS", "000002").Security.SecurityType =
                    EquitySecurityKind.OrdinaryShare;
                break;
            case "kind not stated":
                preferred.Security.SecurityType = EquitySecurityKind.Unknown;
                break;
        }

        PreferOrdinary(issuer).Should().Be(0);

        issuer.Presentation.Listing.Should().BeSameAs(preferred);
        preferred.Security.MarketCapitalization.Should().Be(1_000);
    }

    [Fact]
    public void Apply_MarketWhereThePreferredShareIsTheMainLine_KeepsIt()
    {
        // On B3 the preferred share is often the company's most traded line.
        var issuer = Issuer();
        var preferred = Line(issuer, "BRITUBACNPR1", "BR", "BVMF", "ITUB4", currency: "BRL");
        var ordinary = Line(issuer, "BRITUBACNOR4", "BR", "BVMF", "ITUB3", currency: "BRL");
        preferred.Security.SecurityType = EquitySecurityKind.PreferredShare;
        ordinary.Security.SecurityType = EquitySecurityKind.OrdinaryShare;
        Present(issuer, preferred);

        PreferOrdinary(issuer).Should().Be(0);
        issuer.Presentation.Listing.Should().BeSameAs(preferred);
    }

    // The shape of production row 2073972 on 2026-12-22: the presenting US line sits on an unclassified security with no share
    // count and never held a bar, and the ordinary share trades in Toronto and on a second US line.
    [Theory]
    [InlineData(null, null)]
    [InlineData("0002073972", null)]
    [InlineData(null, 90)]
    [InlineData("0002073972", 90)]
    public void SilentUs_LineThatNeverTradedOrStoppedAQuarterAgo_GivesTheCompanyToItsHomeListing(
        string cik,
        int? lastTradedDaysAgo
    )
    {
        var issuer = SilentUsIssuer(out var us, out var toronto, cik);
        us.Security.SharesOutstanding = 7;
        toronto.Security.SharesOutstanding = 7;

        ApplySilentUs(issuer, (us, lastTradedDaysAgo is { } days ? [days] : []), (toronto, [1]))
            .Should()
            .Be(1);

        issuer.Presentation.Listing.Should().BeSameAs(toronto);
        issuer.Presentation.EquityListingId.Should().Be(toronto.Id);
        issuer.Presentation.PreviousListing.Should().BeSameAs(us);
        UsEquityDirectory.MainLine(issuer).Should().BeSameAs(us);
        // Either count could be the whole company's, so neither survives a move between two securities.
        us.Security.SharesOutstanding.Should().Be(0);
        toronto.Security.SharesOutstanding.Should().Be(0);
    }

    [Theory]
    [InlineData(89, 1)]
    [InlineData(null, 15)]
    [InlineData(null, null)]
    public void SilentUs_UsLineThatTradedOrHomeListingThatDidNot_KeepsTheUsPresentation(
        int? usTradedDaysAgo,
        int? homeTradedDaysAgo
    )
    {
        var issuer = SilentUsIssuer(out var us, out var toronto);

        ApplySilentUs(
                issuer,
                (us, usTradedDaysAgo is { } own ? [own] : []),
                (toronto, homeTradedDaysAgo is { } home ? [home] : [])
            )
            .Should()
            .Be(0);
        issuer.Presentation.Listing.Should().BeSameAs(us);
    }

    [Theory]
    [InlineData(EquitySecurityKind.DepositaryReceipt)]
    [InlineData(EquitySecurityKind.PreferredShare)]
    [InlineData(EquitySecurityKind.TrustUnit)]
    [InlineData(EquitySecurityKind.ClosedEndFund)]
    [InlineData(EquitySecurityKind.ExchangeTradedFund)]
    public void SilentUs_HomeLineOfAnotherKindOfSecurity_NeverTakesTheCompany(
        EquitySecurityKind kind
    )
    {
        var issuer = SilentUsIssuer(out var us, out var toronto);
        toronto.Security.SecurityType = kind;

        ApplySilentUs(issuer, (us, []), (toronto, [1])).Should().Be(0);
    }

    [Fact]
    public void SilentUs_LineOutsideTheSharesHomeMarket_NeverTakesTheCompany()
    {
        var issuer = Issuer();
        var us = Line(issuer, null, "US", null, "ABCDF", verified: false);
        var frankfurt = Line(issuer, "CA0000000001", "DE", "XETR", "1AB");
        Present(issuer, us);

        ApplySilentUs(issuer, (us, []), (frankfurt, [1])).Should().Be(0);
    }

    // A quotation the company never requested sits in the share's own country and trades: it still presents nobody.
    [Fact]
    public void SilentUs_SecondLine_NeverTakesTheCompany()
    {
        var issuer = SilentUsIssuer(out var us, out var toronto);
        toronto.IsSecondLine = true;

        ApplySilentUs(issuer, (us, []), (toronto, [1])).Should().Be(0);
        issuer.Presentation.Listing.Should().BeSameAs(us);

        toronto.IsSecondLine = false;
        ApplySilentUs(issuer, (us, []), (toronto, [1])).Should().Be(1);
        issuer.Presentation.Listing.Should().BeSameAs(toronto);
    }

    [Fact]
    public void SilentUs_SecondLineTradesBesideASilentHomeListing_ProvesNoTradingAtHome()
    {
        var issuer = SilentUsIssuer(out var us, out var toronto);
        var second = Line(toronto.Security, "CA", "XTSX", "ABB");
        second.IsSecondLine = true;

        ApplySilentUs(issuer, (us, []), (toronto, []), (second, [1])).Should().Be(0);
        issuer.Presentation.Listing.Should().BeSameAs(us);
    }

    [Fact]
    public void SilentUs_HomeListingWithdrawnBesideASecondLine_ReturnsToTheUsLine()
    {
        var issuer = SilentUsIssuer(out var us, out var toronto);
        ApplySilentUs(issuer, (us, []), (toronto, [1]));
        toronto.Active = false;
        toronto.IsDirectoryListed = false;
        var second = Line(toronto.Security, "CA", "XTSX", "ABB");
        second.IsSecondLine = true;

        ApplySilentUs(issuer, (us, []), (toronto, []), (second, [1])).Should().Be(1);
        issuer.Presentation.Listing.Should().BeSameAs(us);
    }

    [Fact]
    public void SilentUs_SeveralTradingHomeLines_FollowTheOrderOfReplacement()
    {
        var issuer = Issuer();
        var us = Line(issuer, "NL0010832176", "US", null, "ARGNF", verified: false);
        var brussels = Line(us.Security, "BE", "XBRU", "ARGX");
        var amsterdam = Line(us.Security, "NL", "XAMS", "ARGX");
        var otherShare = Line(issuer, "NL0000000002", "NL", "XAMS", "ARGB");
        Present(issuer, us);

        ApplySilentUs(issuer, (us, []), (brussels, [1]), (amsterdam, [9]), (otherShare, [1]))
            .Should()
            .Be(1);
        issuer.Presentation.Listing.Should().BeSameAs(amsterdam);
    }

    // A line added after its trading was read has no entry: its silence is unknown, not proven.
    [Fact]
    public void SilentUs_UsLineThatWasNeverWeighed_KeepsTheCompany()
    {
        var issuer = SilentUsIssuer(out _, out var toronto);

        ApplySilentUs(issuer, (toronto, [1])).Should().Be(0);
    }

    [Fact]
    public void SilentUs_LineThatTradesAgain_TakesTheCompanyBackOnlyAfterNinetyDays()
    {
        var issuer = SilentUsIssuer(out var us, out var toronto);
        ApplySilentUs(issuer, (us, []), (toronto, [1]));

        // The US line trades every day from the day after the move, the fastest return there can be.
        var returned = Enumerable
            .Range(1, 200)
            .First(days => TradingDaily(issuer, us, toronto, days, days) == us);

        returned.Should().BeInRange(EquityPresentationRule.SilentDays + 1, 120);
        ApplySilentUs(
                issuer,
                Today.AddDays(returned),
                (us, Enumerable.Range(0, returned).ToArray()),
                (toronto, [0])
            )
            .Should()
            .Be(1);
        issuer.Presentation.Listing.Should().BeSameAs(us);
        UsEquityDirectory.StoodInFor(issuer).Should().BeNull();
        TradingDaily(issuer, us, toronto, returned, returned).Should().BeNull();
    }

    // The SEC list names another main US line the day after the move, one that has traded daily for years; or the prices of
    // the silent line's past arrive late. Neither is trading since the move, so neither ends the stay at home early.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SilentUs_TradingFromBeforeTheMove_NeverReturnsTheCompanyEarly(bool anotherUsLine)
    {
        var issuer = SilentUsIssuer(out var us, out var toronto);
        ApplySilentUs(issuer, (us, []), (toronto, [1]));
        var main = anotherUsLine ? UsEquityDirectory.SelectPrimary(issuer, "ABCEF") : us;
        UsEquityDirectory.MainLine(issuer).Should().BeSameAs(main);

        foreach (var days in new[] { 1, 30, EquityPresentationRule.SilentDays })
            TradingDaily(issuer, main, toronto, days, 200).Should().BeNull();
        TradingDaily(issuer, main, toronto, 120, 200).Should().BeSameAs(main);
    }

    // A source can state a session dated ahead of the day it is read on: it is no trading yet, for either line.
    [Fact]
    public void SilentUs_SessionDatedAfterToday_CountsForNeitherLine()
    {
        var issuer = SilentUsIssuer(out var us, out var toronto);

        ApplySilentUs(issuer, (us, []), (toronto, [-1])).Should().Be(0);
        ApplySilentUs(issuer, (us, [-1]), (toronto, [1])).Should().Be(1);
    }

    // One share, one stored pair: the share count holds in both markets, the cap is money in the presented line's currency.
    [Fact]
    public void SilentUs_LinesOfOneShareInTwoCurrencies_KeepTheCountAndDropTheCapBothWays()
    {
        var issuer = Issuer();
        issuer.StateOfIncorporation = "A1";
        var us = Line(issuer, null, "US", null, "ABCDF", verified: false);
        var toronto = Line(us.Security, "CA", "XTSE", "ABCD", currency: "CAD");
        Present(issuer, us);
        us.Security.SharesOutstanding = 1_000;
        us.Security.MarketCapitalization = 5_000;

        ApplySilentUs(issuer, (us, []), (toronto, [1])).Should().Be(1);

        us.Security.SharesOutstanding.Should().Be(1_000);
        us.Security.MarketCapitalization.Should().Be(0);

        us.Security.MarketCapitalization = 7_000;
        ApplySilentUs(
                issuer,
                Today.AddDays(120),
                (us, Enumerable.Range(0, 120).ToArray()),
                (toronto, [0])
            )
            .Should()
            .Be(1);
        issuer.Presentation.Listing.Should().BeSameAs(us);
        us.Security.SharesOutstanding.Should().Be(1_000);
        us.Security.MarketCapitalization.Should().Be(0);
    }

    // The other moves cross a currency too: a share's dollar line giving way to its home line, and the SEC list taking a
    // company back from a home listing that can no longer present it.
    [Fact]
    public void Moves_AcrossCurrencies_DropTheCap()
    {
        var issuer = Issuer();
        var dollars = Line(issuer, "FR0000130452", "FR", "XPAR", "FGRD", currency: "USD");
        var euros = Line(dollars.Security, "FR", "XPAR", "FGR", currency: "EUR");
        Present(issuer, dollars);
        dollars.Security.MarketCapitalization = 5_000;

        EquityPresentationRule.Apply([issuer], MilanAfterHours, Currencies).Should().Be(1);

        issuer.Presentation.Listing.Should().BeSameAs(euros);
        dollars.Security.MarketCapitalization.Should().Be(0);

        var company = Issuer();
        company.StateOfIncorporation = "A1";
        var us = Line(company, null, "US", null, "ABCDF", verified: false);
        var toronto = Line(us.Security, "CA", "XTSE", "ABCD", currency: "CAD");
        Present(company, us);
        ApplySilentUs(company, (us, []), (toronto, [1]));
        us.Security.MarketCapitalization = 7_000;
        toronto.Active = false;

        UsEquityDirectory.SelectPrimary(company, "ABCDF").Should().BeSameAs(us);

        company.Presentation.Listing.Should().BeSameAs(us);
        us.Security.MarketCapitalization.Should().Be(0);
    }

    // One session a week never adds up to a line that trades, however long it goes on.
    [Fact]
    public void SilentUs_LineThatTradesNowAndThen_NeverTakesTheCompanyBack()
    {
        var issuer = SilentUsIssuer(out var us, out var toronto);
        ApplySilentUs(issuer, (us, []), (toronto, [1]));

        ApplySilentUs(
                issuer,
                (us, Enumerable.Range(0, 17).Select(week => week * 7).ToArray()),
                (toronto, [0])
            )
            .Should()
            .Be(0);
        issuer.Presentation.Listing.Should().BeSameAs(toronto);
    }

    [Fact]
    public void SilentUs_StandInThatTradesLittle_IsMovedByNoOtherRule()
    {
        var issuer = SilentUsIssuer(out var us, out var toronto);
        var busier = Line(toronto.Security, "CA", "XTSX", "ABB", currency: "CAD");
        ApplySilentUs(issuer, (us, []), (toronto, [1]));

        EquityPresentationRule
            .ApplyBusier(
                [issuer],
                Activity((busier, Today, 1_000_000)),
                MilanAfterHours,
                Today,
                Currencies
            )
            .Should()
            .Be(0);
        EquityPresentationRule.Apply([issuer], MilanAfterHours, Currencies).Should().Be(0);
        ApplySilentUs(issuer, (us, []), (toronto, []), (busier, [1])).Should().Be(0);
        issuer.Presentation.PreviousListing.Should().BeSameAs(us);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SilentUs_HomeListingWithdrawn_PassesToAnotherHomeLineOrBackToTheUsLine(
        bool otherHomeLine
    )
    {
        var issuer = SilentUsIssuer(out var us, out var toronto);
        ApplySilentUs(issuer, (us, []), (toronto, [1]));
        toronto.Active = false;
        toronto.IsDirectoryListed = false;
        var expected = otherHomeLine ? Line(toronto.Security, "CA", "XTSX", "ABB") : us;

        ApplySilentUs(issuer, (us, []), (toronto, [1]), (expected, otherHomeLine ? [1] : []))
            .Should()
            .Be(1);

        issuer.Presentation.Listing.Should().BeSameAs(expected);
        UsEquityDirectory.MainLine(issuer).Should().BeSameAs(us);
    }

    private static EquityIssuer SilentUsIssuer(
        out EquityListing us,
        out EquityListing toronto,
        string cik = "0002073972"
    )
    {
        var issuer = Issuer();
        issuer.Cik = cik;
        issuer.StateOfIncorporation = "A1";
        us = Line(issuer, null, "US", null, "ABCDF", verified: false);
        toronto = Line(issuer, null, "CA", "XTSE", "ABCD", currency: "CAD");
        toronto.Security.SecurityType = EquitySecurityKind.OrdinaryShare;
        Line(toronto.Security, "US", null, "ABCEF", verified: false);
        Present(issuer, us);
        return issuer;
    }

    // Where the company goes some days after today, its home line trading and its US line trading daily until then.
    private static EquityListing TradingDaily(
        EquityIssuer issuer,
        EquityListing us,
        EquityListing home,
        int daysAfterTheMove,
        int daysTraded
    ) =>
        EquityPresentationRule.SilentUsMove(
            issuer,
            Sessions(
                Today.AddDays(daysAfterTheMove),
                (us, Enumerable.Range(0, daysTraded).ToArray()),
                (home, [0])
            ),
            MilanAfterHours,
            Today.AddDays(daysAfterTheMove)
        );

    private static int ApplySilentUs(
        EquityIssuer issuer,
        params (EquityListing Line, int[] DaysAgo)[] traded
    ) => ApplySilentUs(issuer, Today, traded);

    private static int ApplySilentUs(
        EquityIssuer issuer,
        DateOnly today,
        params (EquityListing Line, int[] DaysAgo)[] traded
    ) =>
        EquityPresentationRule.ApplySilentUs(
            [issuer],
            Sessions(today, traded),
            MilanAfterHours,
            today,
            Currencies
        );

    private static Dictionary<Guid, IReadOnlyCollection<DateOnly>> Sessions(
        DateOnly today,
        params (EquityListing Line, int[] DaysAgo)[] traded
    ) =>
        traded
            .DistinctBy(line => line.Line.Id)
            .ToDictionary(
                line => line.Line.Id,
                line =>
                    (IReadOnlyCollection<DateOnly>)
                        line.DaysAgo.Select(days => today.AddDays(-days)).ToList()
            );

    private static int PreferOrdinary(EquityIssuer issuer) =>
        EquityPresentationRule.Apply(
            [issuer],
            MilanAfterHours,
            Currencies,
            EquityMarketCatalog.OrdinaryPresentedCodes
        );

    private static EquityIssuer SharedIssuer(
        out EquityListing preferred,
        out EquityListing ordinary
    )
    {
        var issuer = Issuer();
        preferred = Line(issuer, "KR7005382007", "KR", "XKRX", "005387", currency: "KRW");
        ordinary = Line(issuer, "KR7005380001", "KR", "XKRX", "005380", currency: "KRW");
        preferred.Security.SecurityType = EquitySecurityKind.PreferredShare;
        ordinary.Security.SecurityType = EquitySecurityKind.OrdinaryShare;
        Present(issuer, preferred);
        return issuer;
    }

    private static Dictionary<Guid, EquityLineActivity> Activity(
        params (EquityListing Line, DateOnly LastTradedOn, long Volume)[] lines
    ) =>
        lines.ToDictionary(
            line => line.Line.Id,
            line => new EquityLineActivity(line.LastTradedOn, line.Volume)
        );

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
