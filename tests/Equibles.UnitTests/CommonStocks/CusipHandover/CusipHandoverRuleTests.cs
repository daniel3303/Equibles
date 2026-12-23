using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.UnitTests.CommonStocks.CusipHandover;

/// <summary>
/// Real numbers, settlement days, registration titles and 13F titles, cut to what each verdict rests
/// on. The numbers starting with 1 to 5 zeros are invented, for refusals no stored case shows alone.
/// </summary>
public class CusipHandoverRuleTests
{
    private const string OldCusip = "000001100";
    private const string NewCusip = "000002100";

    [Fact]
    public void Judge_MainIsNowAPreferred_RefusesTheCommonShare()
    {
        var decision = new CusipHandoverScenario("DBRHP", "25401T504")
            .Own("19626G108", "25401T108")
            .Span("19626G108", "CLNY", "2018-06-25", "2021-06-23")
            .Span("25401T108", "DBRG", "2021-06-22", "2022-08-18")
            .Span("25401T504", "DBRGPRH", "2021-06-22", "2026-10-05")
            .Span("25401T504", "DBRHP", "2026-10-06", "2026-10-23")
            .Registered("CLNY", "Class A Common Stock, $0.01 par value")
            .Registered(
                "DBRGPRH",
                "Preferred Stock, 7.125% Series H Cumulative Redeemable, $0.01 par value"
            )
            .Judge("CLNY", "19626G108");

        Expect(decision, CusipHandoverOutcome.Refused, CusipHandoverReason.MainNotCommon);
        decision.MainClass.Describe().Should().Be("preferred H (12b)");
    }

    [Fact]
    public void Judge_Warrant_IsNotTheMainShare()
    {
        var decision = new CusipHandoverScenario("SCLX", "80880W205")
            .Own("80880W114")
            .Span("80880W114", "SCLXW", "2022-11-14", "2026-11-30")
            .Span("80880W205", "SCLX", "2025-04-16", "2026-11-30")
            .Registered(
                "SCLXW",
                "Warrants to purchase one share of common stock, each at an exercise price of $397.89"
            )
            .Registered("SCLX", "Common Stock, par value $0.0001 per share")
            .Judge("SCLXW", "80880W114");

        Expect(decision, CusipHandoverOutcome.Refused, CusipHandoverReason.OldNotCommon);
    }

    [Theory]
    // The main line descends from Series A, which traded beside the Series B judged here.
    [InlineData("QRTEB", "74915M209")]
    public void Judge_MainDescendsFromTheSiblingClass_Refuses(string symbol, string cusip)
    {
        var decision = new CusipHandoverScenario("QVCAQ", "74915M605")
            .Own("74915M100", cusip)
            .Span("74915M100", "QRTEA", "2018-04-11", "2025-02-24")
            .Span("74915M100", "QVCGA", "2025-02-25", "2025-05-23")
            .Span(cusip, symbol, "2018-05-02", "2020-09-23")
            .Span("74915M605", "QVCGA", "2025-05-27", "2026-04-24")
            .Span("74915M605", "QVCAQ", "2026-04-27", "2026-08-03")
            .Registered("QRTEA", "Series A common stock", "0001355096-25-000007")
            .Registered(symbol, "Series B common stock", "0001355096-25-000007")
            .Registered("QVCAQ", "Series A common stock", "0001104659-26-092423")
            .Judge(symbol, cusip);

        Expect(decision, CusipHandoverOutcome.Refused, CusipHandoverReason.SiblingIsMain);
    }

    [Fact]
    public void Judge_SiblingKnownOnlyFromTheCoverPage_Refuses()
    {
        var decision = new CusipHandoverScenario("WBD", "934423104")
            .Span("25470F302", "DISCK", "2017-06-15", "2022-04-12")
            .Span("934423104", "WBD", "2022-04-11", "2026-10-06")
            .Registered("DISCK", "Series C Common Stock", "0001437107-22-000074")
            .Registered("DISCA", "Series A Common Stock", "0001437107-22-000074")
            .Registered("WBD", "Series A Common Stock", "0001193125-26-415055")
            .Stated("DISCK", "2020-01-07", "2022-04-07")
            .Judge("DISCK", "25470F302");

        Expect(decision, CusipHandoverOutcome.Refused, CusipHandoverReason.SiblingIsMain);
    }

    [Fact]
    public void Judge_BothSymbolsOnOneCoverPage_Refuses()
    {
        var decision = Renamed()
            .Registered("OLD", "Common Stock", "0000000000-20-000001")
            .Registered("NEW", "Common Stock", "0000000000-20-000001")
            .Judge("OLD", OldCusip);

        Expect(decision, CusipHandoverOutcome.Refused, CusipHandoverReason.SameCoverPage);
    }

    [Fact]
    public void Judge_AnotherIssuerTookTheSymbol_Refuses()
    {
        var decision = new CusipHandoverScenario("MTCH", "57667L107")
            .Span("44919P508", "IAC", "2017-06-16", "2020-07-01")
            .Span("44891N109", "IAC", "2020-07-02", "2021-05-25")
            .Span("57667L107", "MTCH", "2020-07-02", "2026-11-24")
            .Registered("IAC", "Common Stock, par value $0.001")
            .Registered("MTCH", "Common Stock, par value $0.001")
            .Stated("IAC", "2020-02-05", "2020-07-01")
            .StatedByAnother("IAC", "2020-07-02", "2020-07-15")
            .Judge("IAC", "44919P508");

        Expect(decision, CusipHandoverOutcome.Refused, CusipHandoverReason.SymbolPassedOn);
        decision.FollowerCusip.Should().Be("44891N109");
    }

    [Theory]
    [InlineData(false, CusipHandoverOutcome.Undecided, CusipHandoverReason.FollowerUnclaimed)]
    [InlineData(true, CusipHandoverOutcome.Refused, CusipHandoverReason.SymbolPassedOn)]
    public void Judge_SymbolGoesOnUnderAStrangeNumber_WaitsUntilSomeoneHoldsIt(
        bool held,
        CusipHandoverOutcome outcome,
        CusipHandoverReason reason
    )
    {
        var scenario = new CusipHandoverScenario("PRG", "74319R101")
            .Span("002535300", "AAN", "2017-06-19", "2020-10-19")
            .Span("002535300", "AANXXXX", "2020-10-20", "2020-10-20")
            .Span("00258R109", "AAN", "2020-10-20", "2020-12-01")
            .Span("74319R101", "PRG", "2020-12-02", "2026-11-19")
            .Registered("AAN", "Common Stock, Par Value $0.50 Per Share")
            .Registered("PRG", "Common Stock, $0.50 Par Value");
        if (held)
            scenario.HeldByAnother("00258R109");

        Expect(scenario.Judge("AAN", "002535300"), outcome, reason);
    }

    [Fact]
    public void Judge_NewNumberAfterBankruptcy_Refuses()
    {
        var decision = new CusipHandoverScenario("DEN", "24790A101")
            .Own("247916208")
            .Span("247916208", "DNR", "2017-06-15", "2020-08-04")
            .Span("247916208", "DNRCQ", "2020-08-05", "2020-09-22")
            .Span("24790A101", "DEN", "2020-09-23", "2023-11-03")
            .Titled("247916208", ("COM NEW", 155))
            .Titled("24790A101", ("COM", 415))
            .Bankrupt("2020-07-31")
            .Judge("DNR", "247916208");

        Expect(decision, CusipHandoverOutcome.Refused, CusipHandoverReason.Bankruptcy);
        decision.BankruptcyOn.Should().Be(new DateOnly(2020, 7, 31));
        decision.LastSettledOn.Should().Be(new DateOnly(2020, 9, 22));
    }

    [Fact]
    public void Judge_BankruptButNoNewNumberYet_StaysOpen()
    {
        var decision = new CusipHandoverScenario("CRMTQ", null)
            .Own("03062T105")
            .Span("03062T105", "CRMT", "2017-06-15", "2026-11-30")
            .Registered("CRMT", "Common Stock, par value $0.01 per share", "0001171843-26-007728")
            .Registered("CRMTQ", "Common Stock, par value $0.01 per share", "0001171843-26-007890")
            .Stated("CRMT", "2020-09-04", "2026-11-25")
            .Stated("CRMTQ", "2026-12-03")
            .Bankrupt("2026-11-24")
            .Judge("CRMT", "03062T105");

        Expect(decision, CusipHandoverOutcome.Undecided, CusipHandoverReason.NoHandover);
    }

    [Fact]
    public void Judge_EightKListUnread_StaysOpenAndSaysFromWhen()
    {
        var decision = UnitedTechnologies().EightKsUnread().Judge("UTX", "913017109");

        Expect(decision, CusipHandoverOutcome.Undecided, CusipHandoverReason.BankruptcyUnread);
        decision.BankruptcyListNeededFrom.Should().Be(new DateOnly(2017, 6, 20));
    }

    [Fact]
    public void Judge_LettersDiffer_DoesNotJoinTheClasses()
    {
        var decision = new CusipHandoverScenario("BTRS", "11778X104")
            .Own("838884104")
            .Span("838884104", "SMMC", "2019-08-09", "2021-01-14")
            .Span("11778X104", "BTRS", "2021-01-13", "2022-12-13")
            .Titled("838884104", ("COM CL A", 70), ("COM", 6))
            .Titled("11778X104", ("COM CL 1", 185), ("COM", 33))
            .Judge("SMMC", "838884104");

        Expect(decision, CusipHandoverOutcome.Undecided, CusipHandoverReason.ClassDiffers);
    }

    [Fact]
    public void Judge_TwoFilersNameAnotherLetter_DoesNotJoinTheClasses()
    {
        var decision = new CusipHandoverScenario("DELL", "24703L202")
            .Own("24703L103")
            .Span("24703L103", "DVMT", "2017-06-20", "2019-01-03")
            .Span("24703L202", "DELL", "2019-01-02", "2026-11-30")
            .Registered("DELL", "Class C Common Stock, par value of $0.01 per share")
            .Titled("24703L103", ("COM", 3), ("COM CL V", 2))
            .Judge("DVMT", "24703L103");

        Expect(decision, CusipHandoverOutcome.Undecided, CusipHandoverReason.ClassDiffers);
    }

    [Fact]
    public void Judge_MainHasNoNumberAndNoDateJoins_StaysOpen()
    {
        var decision = new CusipHandoverScenario("GWHTQ", null)
            .Own("26916J205")
            .Span("26916J205", "GWH", "2024-08-27", "2026-09-30")
            .Span("26916J205", "GWHT", "2026-10-07", "2026-11-12")
            .Registered("GWH", "Common Stock, $0.0001 par value per share", "0001819438-26-000088")
            .Listed("GWH", delistedOn: "2026-10-05")
            .Judge("GWH", "26916J205");

        Expect(decision, CusipHandoverOutcome.Undecided, CusipHandoverReason.NoHandover);
        decision.LastSettledOn.Should().Be(new DateOnly(2026, 11, 12));
    }

    [Fact]
    public void Judge_NeverTradedUnderTheSymbol_SaysSo()
    {
        var decision = Renamed().Judge("OTHER", OldCusip);

        Expect(decision, CusipHandoverOutcome.Undecided, CusipHandoverReason.NoArchiveSpan);
    }

    [Theory]
    [InlineData(1, CusipHandoverOutcome.Proven, CusipHandoverReason.OwnRecord)]
    [InlineData(2, CusipHandoverOutcome.Refused, CusipHandoverReason.OtherRegistrant)]
    public void Judge_AnotherRegistrantStatesTheSymbol_RefusesFromTwoFilings(
        int filings,
        CusipHandoverOutcome outcome,
        CusipHandoverReason reason
    )
    {
        string[] dates = ["2019-03-01", "2019-06-01"];

        var decision = Renamed().StatedByAnother("OLD", dates[..filings]).Judge("OLD", OldCusip);

        Expect(decision, outcome, reason);
    }

    [Theory]
    [InlineData(null, CusipHandoverOutcome.Refused, CusipHandoverReason.OwnershipFilersNameOther)]
    [InlineData("2020-01-10", CusipHandoverOutcome.Proven, CusipHandoverReason.OwnRecord)]
    public void Judge_OwnershipFilersNameAnotherCompany_RefusesUnlessARegistrantSucceeded(
        string succeededOn,
        CusipHandoverOutcome outcome,
        CusipHandoverReason reason
    )
    {
        var scenario = Renamed()
            .OwnershipNamesUs(OldCusip, filers: 1)
            .OwnershipNamesAnother(OldCusip, filers: 2);
        if (succeededOn != null)
            scenario.Succeeded(succeededOn);

        Expect(scenario.Judge("OLD", OldCusip), outcome, reason);
    }

    [Fact]
    public void Judge_AnotherShareEndedAtTheSameTime_Refuses()
    {
        // The twin states no class letter, so nothing tells it apart from the Class A judged here.
        var decision = new CusipHandoverScenario("NEW", NewCusip)
            .Own(OldCusip, "000003100")
            .Span(OldCusip, "OLD", "2018-01-02", "2019-12-31")
            .Span("000003100", "TWIN", "2018-01-02", "2019-12-20")
            .Span(NewCusip, "NEW", "2020-01-02", "2024-12-31")
            .Titled(OldCusip, ("COM CL A", 40))
            .Titled("000003100", ("COM", 40))
            .Titled(NewCusip, ("COM CL A", 60))
            .Judge("OLD", OldCusip);

        Expect(decision, CusipHandoverOutcome.Refused, CusipHandoverReason.TwoPredecessors);
    }

    [Fact]
    public void Judge_AnotherCommonClassTradedBeside_StaysOpen()
    {
        var decision = Renamed()
            .Own("000003100")
            .Span("000003100", "TWIN", "2018-01-02", "2023-12-20")
            .Titled("000003100", ("COM", 40))
            .Judge("OLD", OldCusip);

        Expect(decision, CusipHandoverOutcome.Undecided, CusipHandoverReason.SeveralCommonClasses);
    }

    [Fact]
    public void Judge_UnitsOnTheSameCoverPage_AreNoSecondCommonClass()
    {
        const string coverPage = "0001213900-22-054213";

        var decision = new CusipHandoverScenario("KITT", "63911H504")
            .Own("18453L107", "63911H108")
            .Span("18453L107", "CLAQ", "2021-08-06", "2022-09-12")
            .Span("18453L206", "CLAQU", "2021-07-20", "2022-02-11")
            .Span("63911H108", "KITT", "2022-09-13", "2024-07-22")
            .Span("63911H504", "KITT", "2026-09-28", "2026-11-27")
            .Registered("CLAQ", "Common Stock", coverPage)
            .Registered("CLAQU", "Units", coverPage)
            .Registered("CLAQW", "Warrants", coverPage)
            .Registered("CLAQR", "Rights", coverPage)
            .Registered("KITT", "Common Stock", "0001849820-26-000185")
            .Judge("CLAQ", "18453L107");

        Expect(decision, CusipHandoverOutcome.Proven, CusipHandoverReason.OwnRecord);
        decision.Path.Should().Be("direct");
    }

    [Fact]
    public void Judge_DepositarySharesBecomeShares_StaysOpen()
    {
        var decision = Renamed()
            .Registered("OLD", "American Depositary Shares")
            .Registered("NEW", "Ordinary Shares")
            .Judge("OLD", OldCusip);

        Expect(decision, CusipHandoverOutcome.Undecided, CusipHandoverReason.AdsAgainstShare);
    }

    [Fact]
    public void Judge_BothNumbersTradedForMonths_Refuses()
    {
        var decision = new CusipHandoverScenario("NEW", NewCusip)
            .Own(OldCusip)
            .Span(OldCusip, "OLD", "2018-01-02", "2019-12-31")
            .Span(NewCusip, "NEW", "2019-06-03", "2024-12-31")
            .Judge("OLD", OldCusip);

        Expect(decision, CusipHandoverOutcome.Refused, CusipHandoverReason.TradedTogether);
    }

    [Fact]
    public void Judge_SecondRename_LeavesTheLine()
    {
        var decision = new CusipHandoverScenario("NEW", NewCusip)
            .Own(OldCusip, "000003100")
            .Span(OldCusip, "OLD", "2018-01-02", "2019-01-31")
            .Span("000003100", "MID", "2019-02-01", "2020-01-31")
            .Span(NewCusip, "NEW", "2020-02-03", "2024-12-31")
            .Titled(OldCusip, ("COM", 40))
            .Titled("000003100", ("COM", 40))
            .Titled(NewCusip, ("COM", 40))
            .Judge("OLD", OldCusip);

        Expect(decision, CusipHandoverOutcome.Undecided, CusipHandoverReason.ChainLeavesLine);
    }

    [Fact]
    public void Judge_NewNumberAppearsMonthsLate_JoinsByTheCoverPages()
    {
        var decision = UnitedTechnologies().Judge("UTX", "913017109");

        Expect(decision, CusipHandoverOutcome.Proven, CusipHandoverReason.OwnRecord);
        decision.Path.Should().Be("cover dates");
        decision.NextCusip.Should().BeNull();
        decision.NextStartsOn.Should().Be(new DateOnly(2020, 4, 3));
    }

    [Theory]
    [InlineData(false, CusipHandoverOutcome.Proven, CusipHandoverReason.OwnRecord)]
    [InlineData(true, CusipHandoverOutcome.Undecided, CusipHandoverReason.SeveralCommonClasses)]
    public void Judge_OnlyTheDelistingDateJoins_ProvesALoneShareOnly(
        bool besideAnotherClass,
        CusipHandoverOutcome outcome,
        CusipHandoverReason reason
    )
    {
        var scenario = new CusipHandoverScenario("BFI", "12122L101")
            .Own("68373P100")
            .Span("68373P100", "OPES", "2018-03-28", "2019-12-31")
            .Span("12122L101", "BFI", "2020-12-17", "2024-09-23")
            .Titled("68373P100", ("COM", 27))
            .Titled("12122L101", ("COM", 81))
            .Listed("OPES", delistedOn: "2020-12-17");
        if (besideAnotherClass)
            scenario
                .Own("000003100")
                .Span("000003100", "TWIN", "2018-03-28", "2023-12-31")
                .Titled("000003100", ("COM", 40));

        var decision = scenario.Judge("OPES", "68373P100");

        Expect(decision, outcome, reason);
        decision.Path.Should().Be("delisting date");
    }

    public static TheoryData<
        string,
        string,
        string,
        string,
        string,
        string,
        string
    > DirectHandovers =>
        new()
        {
            { "SKIL", "83066P309", "83066P200", "2021-06-14", "CCX", "17143G106", "2021-06-14" },
            { "UP", "96328L304", "96328L106", "2021-07-14", "ASPL", "G05436103", "2021-07-13" },
            { "OWLT", "69120X206", "69120X107", "2021-07-16", "SBG", "799793104", "2021-07-15" },
        };

    [Theory]
    [MemberData(nameof(DirectHandovers))]
    public void Judge_NewNumberStartsAsTheOldEnds_Proves(
        string mainTicker,
        string mainCusip,
        string nextCusip,
        string nextStart,
        string symbol,
        string cusip,
        string last
    )
    {
        var decision = new CusipHandoverScenario(mainTicker, mainCusip)
            .Own(nextCusip, cusip)
            .Span(cusip, symbol, "2020-11-17", last)
            .Span(nextCusip, mainTicker, nextStart, "2023-06-08")
            .Span(mainCusip, mainTicker, "2023-10-03", "2026-11-16")
            .Registered(mainTicker, "Class A Common Stock, par value $0.0001 per share")
            .Titled(cusip, ("CL A", 70), ("COM", 12))
            .Judge(symbol, cusip);

        Expect(decision, CusipHandoverOutcome.Proven, CusipHandoverReason.OwnRecord);
        decision.Path.Should().Be("direct");
        decision.NextCusip.Should().Be(nextCusip);
    }

    [Fact]
    public void Judge_OneRenameOnTheWay_Proves()
    {
        var decision = new CusipHandoverScenario("LUCK", "10258P102")
            .Own("G4962C112")
            .Span("G4962C112", "ISOS", "2021-04-27", "2021-12-15")
            .Span("10258P102", "BOWL", "2021-12-16", "2024-12-12")
            .Span("10258P102", "LUCK", "2024-12-13", "2026-11-27")
            .Registered("ISOS", "Class A ordinary shares, par value $0.0001 per share")
            .Registered("BOWL", "Class A common stock, par value $0.0001")
            .Registered("LUCK", "Class A common stock, par value $0.0001")
            .Judge("ISOS", "G4962C112");

        Expect(decision, CusipHandoverOutcome.Proven, CusipHandoverReason.OwnRecord);
        decision.Path.Should().Be("rename > same number");
    }

    [Fact]
    public void Judge_NumberWentOnUnderTheMainSymbol_Proves()
    {
        var decision = new CusipHandoverScenario("TTE", "F92124100")
            .Own("89151E109")
            .Span("89151E109", "TOT", "2017-06-15", "2021-06-10")
            .Span("89151E109", "TTE", "2021-06-17", "2025-12-08")
            .Span("F92124100", "TTE", "2025-12-08", "2026-11-23")
            .Registered("TOT", "American Depositary Shares")
            .Titled("F92124100", ("COM", 93), ("COMMON STOCK", 46))
            .Judge("TOT", "89151E109");

        Expect(decision, CusipHandoverOutcome.Proven, CusipHandoverReason.SameNumber);
        decision.NextStartsOn.Should().Be(new DateOnly(2021, 6, 17));
    }

    [Fact]
    public void Judge_SymbolIsStillALiveListing_ProvesItsEarlierNumber()
    {
        var decision = new CusipHandoverScenario("SUIG", "59982U200")
            .Own("59982U101")
            .Span("59982U101", "MCVT", "2017-08-22", "2022-08-09")
            .Span("59982U200", "MCVT", "2022-08-11", "2025-08-26")
            .Span("59982U200", "SUIG", "2025-08-27", "2026-11-30")
            .Registered("MCVT", "Common Stock, par value $0.001 per share")
            .Registered("SUIG", "Common Stock, par value $0.001")
            .Listed("MCVT")
            .Judge("MCVT", "59982U101");

        Expect(decision, CusipHandoverOutcome.Proven, CusipHandoverReason.OwnRecord);
        decision.Path.Should().Be("same symbol > same number");
        decision.NextCusip.Should().Be("59982U200");
    }

    [Theory]
    [InlineData("CLAY", "G2058L103", CusipHandoverOutcome.Proven)]
    [InlineData("CLAYW", "G2058L111", CusipHandoverOutcome.Refused)]
    [InlineData("MOBXW", "60743G118", CusipHandoverOutcome.Refused)]
    public void Judge_ShareAndWarrantsOfOneMerger_ProvesTheShareOnly(
        string symbol,
        string cusip,
        CusipHandoverOutcome outcome
    )
    {
        Mobix().Judge(symbol, cusip).Outcome.Should().Be(outcome);
        // Without the titles nothing says which of the three is the share.
        Mobix()
            .Untitled()
            .Judge(symbol, cusip)
            .Outcome.Should()
            .NotBe(CusipHandoverOutcome.Proven);
    }

    [Fact]
    public void Judge_AnotherRegistrantFiledOnceUnderTheSymbol_StillProves()
    {
        var decision = new CusipHandoverScenario("SEVN", "81784E101")
            .Own("76970B101")
            .Span("76970B101", "RIF", "2017-06-15", "2020-07-31")
            .Span("76970B101", "RMRM", "2020-08-05", "2021-10-04")
            .Span("81784E101", "SEVN", "2021-10-01", "2026-11-27")
            .Registered("RMRM", "Common Shares of Beneficial Interest", "0001104659-21-117413")
            .Registered("SEVN", "Common Shares of Beneficial Interest", "0001452477-26-000050")
            .Stated("RMRM", "2021-01-06", "2021-09-20")
            .StatedByAnother("RMRM", "2021-03-12")
            .Judge("RMRM", "76970B101");

        Expect(decision, CusipHandoverOutcome.Proven, CusipHandoverReason.OwnRecord);
    }

    // One share that changed its symbol and its number at the end of 2019.
    private static CusipHandoverScenario Renamed() =>
        new CusipHandoverScenario("NEW", NewCusip)
            .Own(OldCusip)
            .Span(OldCusip, "OLD", "2018-01-02", "2019-12-31")
            .Span(NewCusip, "NEW", "2020-01-02", "2024-12-31")
            .Titled(OldCusip, ("COM", 40))
            .Titled(NewCusip, ("COM", 60));

    private static CusipHandoverScenario UnitedTechnologies() =>
        new CusipHandoverScenario("RTX", "75513E101")
            .Own("913017109")
            .Span("913017109", "UTX", "2017-06-20", "2020-01-31")
            .Span("75513E101", "RTX", "2020-05-08", "2026-11-30")
            .Registered("UTX", "Common Stock ($1 par value)", "0001140361-20-005675")
            .Registered("RTX", "Common Stock ($1 par value)", "0000101829-26-000031")
            .Stated("UTX", "2020-01-17", "2020-03-13")
            .Stated("RTX", "2020-04-03", "2020-05-07");

    private static CusipHandoverScenario Mobix() =>
        new CusipHandoverScenario("MOBX", "60743G308")
            .Own("60743G100", "60743G118", "G2058L103", "G2058L111")
            .Span("G2058L103", "CLAY", "2021-08-18", "2023-12-21")
            .Span("G2058L111", "CLAYW", "2021-08-17", "2023-12-13")
            .Span("60743G100", "MOBX", "2023-12-22", "2026-04-07")
            .Span("60743G118", "MOBXW", "2023-12-22", "2026-10-28")
            .Span("60743G308", "MOBX", "2026-11-18", "2026-11-30")
            .Registered(
                "CLAY",
                "Ordinary shares, par value $0.0001 per share",
                "0001104659-23-127135"
            )
            .Registered(
                "CLAYW",
                "Redeemable warrants, each whole warrant exercisable for one ordinary share",
                "0001104659-23-127135"
            )
            .Registered(
                "MOBX",
                "Class A Common Stock, par value $0.00001 per share",
                "0001493152-26-057147"
            )
            .Registered(
                "MOBXW",
                "Redeemable warrants, each warrant exercisable for one share of Class A Common Stock",
                "0001493152-26-057147"
            );

    private static void Expect(
        CusipHandoverDecision decision,
        CusipHandoverOutcome outcome,
        CusipHandoverReason reason
    ) => (decision.Outcome, decision.Reason).Should().Be((outcome, reason));
}
