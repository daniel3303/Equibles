using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>Which balance sheet dates read one filing, and what a reader's facts are left with. Amounts in millions.</summary>
public class SingleFilingSheetsTests
{
    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly DateOnly Date = new(2016, 6, 30);
    private static readonly Dictionary<(FactTaxonomy, string), Guid> Ids = [];

    private const string TotalEquity =
        "StockholdersEquityIncludingPortionAttributableToNoncontrollingInterest";
    private const string OwnersTemporary = "TemporaryEquityCarryingAmountAttributableToParent";
    private const string Redeemable = "RedeemableNoncontrollingInterestEquityCarryingAmount";
    private static readonly Guid Peer = Guid.NewGuid();

    // Microsoft as filed: the 2018 annual report restates only the equity of a date two years back.
    private static List<FinancialFact> Microsoft() =>
        [
            .. Filing(
                "2016-07-28",
                ("Assets", 193_694),
                ("Liabilities", 121_697),
                ("StockholdersEquity", 71_997)
            ),
            .. Filing(
                "2017-08-02",
                ("Assets", 193_468),
                ("Liabilities", 121_471),
                ("StockholdersEquity", 71_997)
            ),
            .. Filing("2018-08-03", ("StockholdersEquity", 83_090), ("Goodwill", 17_872)),
        ];

    [Fact]
    public void Read_ALaterFilingRestatesOneLine_ReadsTheNewestFilingThatBalances()
    {
        var facts = Microsoft();

        var read = Read(facts);

        Shown(read)
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, (decimal, string)>
                {
                    ["Assets"] = (193_468, "2017-08-02"),
                    ["Liabilities"] = (121_471, "2017-08-02"),
                    ["StockholdersEquity"] = (71_997, "2017-08-02"),
                    // The chosen filing does not state this line here, so it keeps its own newest figure.
                    ["Goodwill"] = (17_872, "2018-08-03"),
                }
            );
    }

    [Fact]
    public void Read_NoFilingBalances_ChangesNothing() =>
        Unchanged([
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 30)
            ),
            .. Filing("2018-08-03", ("StockholdersEquity", 20)),
        ]);

    [Fact]
    public void Read_OneFilingStatesTheNewestLines_ChangesNothingThoughTheyDoNotBalance() =>
        Unchanged([
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 50)
            ),
            .. Filing(
                "2018-08-03",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 30)
            ),
        ]);

    [Fact]
    public void Read_LiabilitiesAndEquityRestatedTogether_KeepsTheRestatement() =>
        Unchanged([
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 50)
            ),
            .. Filing("2018-08-03", ("Liabilities", 60), ("StockholdersEquity", 40)),
        ]);

    // Kept within the tolerance, so a rounding or a small reclassification never moves a date.
    [Theory]
    [InlineData(51, false)]
    [InlineData(52, true)]
    public void Read_TheNewestLinesDiffer_MovesOnlyPastOnePercentOfAssets(int equity, bool moves)
    {
        List<FinancialFact> facts =
        [
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 50)
            ),
            .. Filing("2018-08-03", ("StockholdersEquity", equity)),
        ];

        Shown(Read(facts))["StockholdersEquity"].Value.Should().Be(moves ? 50 : equity);
    }

    [Fact]
    public void Read_InternationalStandards_ReadsTheFilingThatBalances()
    {
        List<FinancialFact> facts =
        [
            .. Filing(
                "2017-08-02",
                FactTaxonomy.IfrsFull,
                ("Assets", 100),
                ("Liabilities", 50),
                ("EquityAttributableToOwnersOfParent", 45),
                ("NoncontrollingInterests", 5)
            ),
            .. Filing(
                "2018-08-03",
                FactTaxonomy.IfrsFull,
                ("EquityAttributableToOwnersOfParent", 60)
            ),
        ];

        Shown(Read(facts))["EquityAttributableToOwnersOfParent"].Should().Be((45, "2017-08-02"));
    }

    // A filing that closes only with its temporary equity states a whole sheet, and newest lines that close with it
    // are left alone.
    [Theory]
    [InlineData(40, 40)]
    [InlineData(70, 30)]
    public void Read_TemporaryEquity_CountsTowardsTheBalance(int newest, int shown)
    {
        List<FinancialFact> facts =
        [
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 30),
                ("TemporaryEquityCarryingAmountAttributableToParent", 20)
            ),
            .. newest == 40
                ? Filing(
                    "2018-08-03",
                    ("StockholdersEquity", 40),
                    ("TemporaryEquityCarryingAmountAttributableToParent", 10)
                )
                : Filing("2018-08-03", ("StockholdersEquity", 70)),
        ];

        Shown(Read(facts))["StockholdersEquity"].Value.Should().Be(shown);
    }

    // Dell, 3 February 2017: later reports restate only the total that includes noncontrolling interests, while the
    // owners' equity beside them still closes the sheet.
    [Fact]
    public void Read_TheOwnersEquityStillCloses_ChangesNothing() =>
        Unchanged([
            .. Filing(
                "2018-03-29",
                ("Assets", 118_206),
                ("Liabilities", 98_966),
                ("StockholdersEquity", 13_243),
                ("MinorityInterest", 5_766),
                (TotalEquity, 19_009)
            ),
            .. Filing("2020-03-27", (TotalEquity, 20_578)),
        ]);

    // A later report restates the owners' equity alone: the older total still closes, but no reader shows it.
    [Fact]
    public void Read_OnlyAnOlderTotalCloses_ReadsTheFilingThatBalances()
    {
        List<FinancialFact> facts =
        [
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 45),
                (TotalEquity, 50)
            ),
            .. Filing("2018-08-03", ("StockholdersEquity", 80)),
        ];

        Shown(Read(facts))["StockholdersEquity"].Should().Be((45, "2017-08-02"));
    }

    // No report states the two together, so their difference can be a noncontrolling interest none of them tags.
    [Fact]
    public void Read_TheOwnersEquityNeverStatedBesideTheTotal_ChangesNothing() =>
        Unchanged([
            .. Filing("2017-08-02", ("Assets", 100), ("Liabilities", 50), (TotalEquity, 50)),
            .. Filing("2018-08-03", ("StockholdersEquity", 45)),
        ]);

    // Each of the two repeated alone by a later report: the first report still states them together.
    [Fact]
    public void Read_TheOwnersEquityAndTheTotalRepeatedApart_ChangesNothing() =>
        Unchanged([
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 45),
                (TotalEquity, 50)
            ),
            .. Filing("2018-08-03", (TotalEquity, 50)),
            .. Filing("2019-08-01", ("StockholdersEquity", 45)),
        ]);

    // A reader shows the owners' equity before a newer total, so one filing already supplies all three lines shown.
    [Fact]
    public void Read_TheThreeLinesShownComeFromOneFiling_ChangesNothing() =>
        Unchanged([
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 50)
            ),
            .. Filing(
                "2018-08-03",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 30)
            ),
            .. Filing("2019-08-01", (TotalEquity, 70)),
        ]);

    // A property company's 31 December 2018, as its filings state it: the annual report of February 2020
    // supplies every line shown, later reports repeat the total alone, and the sheet needs both its amounts of
    // temporary equity, of which that report tags one.
    [Fact]
    public void Read_RecordedSheetOfOneFiling_ChangesNothing() =>
        Unchanged([
            .. Filing(
                "0001482512-19-000132",
                "2019-11-01",
                ("Assets", 7_070.879m),
                ("Liabilities", 3_117.793m),
                ("StockholdersEquity", 3_543.546m),
                (TotalEquity, 3_830.130m),
                (OwnersTemporary, 113.141m),
                (Redeemable, 9.815m)
            ),
            .. Filing(
                "0001482512-20-000040",
                "2020-02-24",
                ("Assets", 7_070.879m),
                ("Liabilities", 3_117.793m),
                ("StockholdersEquity", 3_543.546m),
                (TotalEquity, 3_830.130m),
                (Redeemable, 9.815m)
            ),
            .. Filing("0001482512-20-000060", "2020-05-08", (TotalEquity, 3_830.130m)),
        ]);

    // A company merged into a listed shell, 31 December 2022, as filed: its own sheet states all three figures shown,
    // later reports repeat its equity alone, and the shell's older sheet, which adds up, is another company's.
    [Fact]
    public void Read_TheFiguresShownAreOneFilingsOwn_NeverGoBackToThePredecessor() =>
        Unchanged([
            .. Filing(
                "0001564590-23-001729",
                "2023-02-10",
                ("Assets", 91.959m),
                ("Liabilities", 1.830m),
                ("StockholdersEquity", 90.129m)
            ),
            .. Filing(
                "0000950170-24-031495",
                "2024-03-14",
                ("Assets", 83.298m),
                ("Liabilities", 10.374m),
                ("StockholdersEquity", -76.825m)
            ),
            .. Filing("0000950170-24-059573", "2024-05-14", ("StockholdersEquity", -76.825m)),
        ]);

    // As filed for 31 December 2014: a shell's amended report states 5,289 dollars of assets and a deficit, and every
    // report since states the merged company's 3,319M, 2,813M and a total equity of 212M. The shell's owners' equity is
    // shown, as the line prefers that concept, yet nothing restates the newer sheet.
    [Fact]
    public void Read_RecordedWholeSheetBesideAnOlderOwnersEquity_NeverGoesBackToTheShell() =>
        Unchanged([
            .. Filing(
                "0001104659-15-048517",
                "2015-06-29",
                ("Assets", 0.005289m),
                ("Liabilities", 0.014m),
                ("StockholdersEquity", -0.008711m)
            ),
            .. Filing(
                "0001104659-15-060023",
                "2015-08-14",
                ("Assets", 3_319.458m),
                ("Liabilities", 2_812.760m),
                (TotalEquity, 212.265m)
            ),
            .. Filing(
                "0001558370-16-004397",
                "2016-03-25",
                ("Assets", 3_319.458m),
                ("Liabilities", 2_812.760m),
                (TotalEquity, 212.265m)
            ),
        ]);

    // As filed for 30 June 2018: the newest whole sheet states 16.9M of assets beside 742.8M of liabilities and adds up to
    // nothing, and still no older sheet takes its place.
    [Fact]
    public void Read_RecordedWholeSheetThatDoesNotAddUp_KeepsItsPlace() =>
        Unchanged([
            .. Filing(
                "0001628280-18-010354",
                "2018-08-02",
                ("Assets", 724.707m),
                ("Liabilities", 729.728m),
                ("StockholdersEquity", -7.945m),
                (TotalEquity, -5.021m),
                ("MinorityInterest", 2.924m)
            ),
            .. Filing(
                "0001628280-19-010459",
                "2019-08-08",
                ("Assets", 735.022m),
                ("Liabilities", 740.583m),
                (TotalEquity, -5.605m)
            ),
            .. Filing(
                "0001628280-20-007086",
                "2020-05-08",
                ("Assets", 16.893m),
                ("Liabilities", 742.846m),
                (TotalEquity, -3.008m)
            ),
        ]);

    [Theory]
    [InlineData(50, "newest-complete")]
    [InlineData(54, null)]
    public void Read_NewerWholeSheets_OnlyTheNewestMatchingCompleteFilingCanReplaceStaleEquity(
        int newestEquity,
        string accession
    )
    {
        List<FinancialFact> facts =
        [
            .. Filing(
                "predecessor",
                "2017-02-01",
                ("Assets", 90),
                ("Liabilities", 70),
                ("StockholdersEquity", 20),
                (TotalEquity, 20)
            ),
            .. Filing(
                "earlier-complete",
                "2017-05-01",
                ("Assets", 100),
                ("Liabilities", 50),
                (TotalEquity, 50)
            ),
            .. Filing(
                "newest-complete",
                "2017-08-01",
                ("Assets", 100),
                ("Liabilities", 50),
                (TotalEquity, newestEquity),
                ("MinorityInterest", 10)
            ),
            .. Filing("later-repeat", "2017-11-01", (TotalEquity, newestEquity)),
        ];

        Sheets(facts).AccessionFor(facts[0]).Should().Be(accession);
    }

    [Fact]
    public void Read_NewerWholeSheetBesideEquityWithinAdjustedTolerance_KeepsTheShownLines()
    {
        List<FinancialFact> facts =
        [
            .. Filing("2017-02-01", ("StockholdersEquity", 46), ("MinorityInterest", 3)),
            .. Filing("2017-08-01", ("Assets", 100), ("Liabilities", 50), (TotalEquity, 50)),
        ];

        Sheets(facts).AccessionFor(facts[0]).Should().BeNull();
    }

    // The same whole sheet with its owners' equity, or its total, restated by a later filing: that line is what no longer
    // fits, however large the sheets before it were.
    [Theory]
    [InlineData("StockholdersEquity")]
    [InlineData(TotalEquity)]
    public void Read_AnEquityRestatedAfterTheWholeSheet_ReadsTheWholeSheet(string equity)
    {
        List<FinancialFact> facts =
        [
            .. Filing("2016-07-28", ("Assets", 1), ("Liabilities", 2), (equity, -1)),
            .. Filing("2017-08-02", ("Assets", 100), ("Liabilities", 50), (equity, 50)),
            .. Filing("2018-08-03", (equity, 80)),
        ];

        Sheets(facts).AccessionFor(facts[0]).Should().Be("2017-08-02");
    }

    // A filing whose own temporary equity or noncontrolling interest does not fit proves no sheet.
    [Theory]
    [InlineData(OwnersTemporary)]
    [InlineData("MinorityInterest")]
    public void Read_TheOlderFilingAddsUpOnlyWithoutItsOwnAdjustment_ChangesNothing(
        string adjustment
    ) =>
        Unchanged([
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 50),
                (adjustment, 10)
            ),
            .. Filing("2018-08-03", ("StockholdersEquity", 30)),
        ]);

    // The same as filed for 30 September 2018: 20.599M of liabilities and 9.168M of equity already make the 29.766M of
    // assets, so the 0.666M of temporary equity is held in one of them and the sheet is ambiguous.
    [Fact]
    public void Read_RecordedSheetThatHoldsItsTemporaryEquityElsewhere_IsNotChosen() =>
        Unchanged([
            .. Filing(
                "0001493152-18-016019",
                "2018-11-14",
                ("Assets", 29.766400m),
                ("Liabilities", 20.598843m),
                ("StockholdersEquity", 8.245727m),
                (TotalEquity, 9.167557m),
                ("MinorityInterest", 0.921830m),
                (OwnersTemporary, 0.666216m)
            ),
            .. Filing("0001493152-20-015944", "2020-08-14", (TotalEquity, -2.391276m)),
            .. Filing("0001493152-20-023801", "2020-12-17", ("StockholdersEquity", -2.391276m)),
        ]);

    // As filed for 31 December 2016: the annual report tags its one 11.938M of equity as temporary equity too, and its
    // other reports state the same amount without it, so it counts once.
    [Fact]
    public void Read_OneAmountUnderBothEquityTags_CountsOnce()
    {
        List<FinancialFact> facts =
        [
            .. Filing(
                "0001213900-18-004551",
                "2018-04-17",
                ("Assets", 14.508785m),
                ("Liabilities", 2.570335m),
                ("StockholdersEquity", 11.938450m),
                (OwnersTemporary, 11.938450m)
            ),
            .. Filing("0001213900-18-006360", "2018-05-15", ("StockholdersEquity", 1.877985m)),
        ];

        Shown(Read(facts))["StockholdersEquity"].Should().Be((11.938450m, "0001213900-18-004551"));
    }

    // Two kinds of temporary equity are two amounts.
    [Fact]
    public void Read_TemporaryEquityInTwoParts_AddsThemUp()
    {
        List<FinancialFact> facts =
        [
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 30),
                (OwnersTemporary, 12),
                (Redeemable, 8)
            ),
            .. Filing("2018-08-03", ("StockholdersEquity", 70)),
        ];

        Shown(Read(facts))["StockholdersEquity"].Should().Be((30, "2017-08-02"));
    }

    // The restating filing's own temporary equity applies to its equity, so 50 + 50 + 10 beside assets of 100 is mixed.
    // Without one of its own, the older amount can be part of the equity since: 50 + 50 stands.
    [Theory]
    [InlineData(true, 40)]
    [InlineData(false, 50)]
    public void Read_TheRestatedEquityBesideTemporaryEquity_CountsWhatItsOwnFilingStates(
        bool statesIt,
        int shown
    )
    {
        List<FinancialFact> facts =
        [
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 40),
                (OwnersTemporary, 10)
            ),
            .. Filing("2018-08-03", ("StockholdersEquity", 50)),
            .. statesIt ? Filing("2018-08-03", (OwnersTemporary, 10)) : [],
        ];

        Shown(Read(facts))["StockholdersEquity"].Value.Should().Be(shown);
    }

    // A note's figure and a share count as of the same date are no lines of the sheet: a later report's stays.
    [Theory]
    [InlineData("RevenueRemainingPerformanceObligation")]
    [InlineData("CommonStockSharesOutstanding")]
    public void Read_ADisclosureOfTheSameDate_KeepsItsNewestFiling(string tag)
    {
        List<FinancialFact> facts =
        [
            .. Microsoft(),
            .. Filing("2017-08-02", (tag, 10)),
            .. Filing("2018-08-03", (tag, 12)),
        ];
        var disclosure = facts.FindAll(fact => TagOf(fact) == tag);
        var sheets = Sheets(facts);

        sheets
            .ReadLine(disclosure, new Dictionary<Guid, int> { [Id(tag)] = 0 })
            .Should()
            .Equal(disclosure);
        sheets
            .ReadRows(facts, Balance)
            .Where(fact => TagOf(fact) == tag)
            .Should()
            .Equal(disclosure);
        sheets.Read(disclosure, []).Should().Equal(disclosure);
    }

    // The correction states the restated equity in dollars and in euros. The company's own rows settle it in dollars,
    // alone or read beside a company whose figures are all in euros.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_TwoCurrenciesInOneFiling_KeepsTheCurrencyShownWhoeverIsReadBeside(
        bool withPeer
    )
    {
        List<FinancialFact> company =
        [
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 50)
            ),
            .. Filing("2018-08-03", ("StockholdersEquity", 80)),
            .. In("EUR", Filing("2018-08-03", ("StockholdersEquity", 72))),
        ];
        var peer = Enumerable
            .Range(1, 9)
            .SelectMany(year =>
                In("EUR", Filing($"{2000 + year}-08-01", ("StockholdersEquity", year)))
            )
            .ToList();
        peer.ForEach(fact => fact.EquityIssuerId = Peer);
        List<FinancialFact> read = withPeer ? [.. peer, .. company] : company;

        var line = Sheets(read).ReadLine(Equity(read), EquityPriority);

        var shown = Pick(line.FindAll(fact => fact.EquityIssuerId == Issuer));
        (shown.Unit, shown.Value, shown.AccessionNumber).Should().Be(("USD", 50m, "2017-08-02"));
        if (withPeer)
            line.FindAll(fact => fact.EquityIssuerId == Peer).Should().Equal(peer);
    }

    // Every report states the equity in euros too, and that figure is the one shown, so the dollar sheet changes nothing.
    [Fact]
    public void Read_TheOtherCurrencyIsShown_KeepsIt()
    {
        List<FinancialFact> facts =
        [
            .. Microsoft(),
            .. In("EUR", Filing("2016-07-28", ("StockholdersEquity", 64_800))),
            .. In("EUR", Filing("2017-08-02", ("StockholdersEquity", 64_900))),
            .. In("EUR", Filing("2018-08-03", ("StockholdersEquity", 71_200))),
        ];
        var before = Pick(Equity(facts));

        var after = Pick(Sheets(facts).ReadLine(Equity(facts), EquityPriority));

        before.Unit.Should().Be("EUR");
        after.Should().BeSameAs(before);
    }

    // An older figure in another currency can never be picked over the sheet's, so it stays for a reader of that currency.
    [Fact]
    public void Read_AnOlderFigureInAnotherCurrency_Stays()
    {
        var euros = In("EUR", Filing("2016-07-28", ("StockholdersEquity", 64_000))).Single();
        List<FinancialFact> facts = [.. Microsoft(), euros];

        var line = Sheets(facts).ReadLine(Equity(facts), EquityPriority);

        line.Should().Contain(euros);
        Pick(line).Value.Should().Be(71_997);
    }

    // A later proxy never restates a periodic report, here as in every reader's own ranking.
    [Fact]
    public void Read_ANewerFilingOfALesserForm_IsNotTheNewest()
    {
        var proxy = Filing("2018-04-30", ("StockholdersEquity", 90));
        proxy.ForEach(fact => fact.Form = DocumentType.Def14A);

        Unchanged([
            .. Filing(
                "2017-08-02",
                ("Assets", 100),
                ("Liabilities", 50),
                ("StockholdersEquity", 50)
            ),
            .. proxy,
        ]);
    }

    // A line two concepts can fill reads the one the chosen filing states, not the other filing's preferred concept.
    [Fact]
    public void Read_TheChosenFilingStatesTheLineUnderAnotherConcept_ReadsThatConcept()
    {
        List<FinancialFact> facts =
        [
            .. Filing("2017-08-02", ("Assets", 100), ("Liabilities", 50), (TotalEquity, 50)),
            .. Filing("2018-02-01", (TotalEquity, 70)),
            .. Filing("2018-08-03", ("StockholdersEquity", 80)),
        ];

        var line = Sheets(facts)
            .Read(
                facts.FindAll(fact => TagOf(fact).Contains("Equity")),
                [
                    [Id("StockholdersEquity"), Id(TotalEquity)],
                ]
            );

        line.Should().ContainSingle().Which.Value.Should().Be(50);
    }

    // A filer that moved to another standard has a sheet under each: one that mixes filings never pulls in the other.
    [Fact]
    public void Read_TwoAccountingStandards_JudgesEachAlone()
    {
        List<FinancialFact> facts =
        [
            .. Filing(
                "2016-07-28",
                ("Assets", 90),
                ("Liabilities", 40),
                ("StockholdersEquity", 50)
            ),
            .. Filing(
                "2017-08-02",
                FactTaxonomy.IfrsFull,
                ("Assets", 100),
                ("Liabilities", 50),
                ("Equity", 50)
            ),
            .. Filing("2018-08-03", FactTaxonomy.IfrsFull, ("Equity", 80)),
        ];

        var assets = Sheets(facts)
            .Read(
                facts.FindAll(fact => TagOf(fact) == "Assets"),
                [
                    [Id("Assets"), Id("Assets", FactTaxonomy.IfrsFull)],
                ]
            );

        Sheets(facts).AccessionFor(facts[0]).Should().BeNull();
        assets.Select(fact => fact.Value).Should().Equal(90, 100);
    }

    // The same date in another currency is another sheet, and the line stays in the currency it reads.
    [Fact]
    public void Read_ANewerCurrency_StaysInIt()
    {
        var euros = Filing(
            "2019-08-01",
            ("Assets", 80),
            ("Liabilities", 40),
            ("StockholdersEquity", 40)
        );
        euros.ForEach(fact => fact.Unit = "EUR");
        List<FinancialFact> facts = [.. Microsoft(), .. euros];

        var read = Sheets(facts)
            .ReadLine(
                facts.FindAll(fact => TagOf(fact) == "StockholdersEquity"),
                new Dictionary<Guid, int> { [Id("StockholdersEquity")] = 0 }
            );

        FinancialFactSeriesShaper
            .PickPerDate(read, new Dictionary<Guid, int> { [Id("StockholdersEquity")] = 0 })
            .Should()
            .ContainSingle()
            .Which.Unit.Should()
            .Be("EUR");
    }

    // A later report stamps the date with its own year: a reader of that period still finds the line, from the filing
    // the sheet reads, and a series keeps the date's own label.
    [Fact]
    public void Read_TheDateHasTwoFiscalStamps_KeepsBothOnTheChosenFigure()
    {
        var facts = Microsoft();
        facts.Single(fact => fact.Value == 83_090).FiscalYear = 2018;

        var equity = Read(facts).FindAll(fact => TagOf(fact) == "StockholdersEquity");

        equity
            .Should()
            .OnlyContain(fact => fact.Value == 71_997 && fact.AccessionNumber == "2017-08-02");
        equity.Select(fact => fact.FiscalYear).Should().BeEquivalentTo([2016, 2018]);
    }

    // A reader that holds dimensional cuts beside the totals keeps them: they are no line of the sheet.
    [Fact]
    public void Read_ADimensionalCut_StaysAsItIs()
    {
        var cut = Filing("2018-08-03", ("StockholdersEquity", 2_282)).Single();
        cut.DimensionsKey = "retained-earnings";

        Read([.. Microsoft(), cut]).Should().Contain(cut);
    }

    [Fact]
    public void ReadRows_ProjectedFigures_LeavesEachConceptTheChosenFiling()
    {
        var facts = Microsoft();

        var read = Sheets(facts).ReadRows(facts, Balance);

        read.Select(fact => (TagOf(fact), fact.AccessionNumber))
            .Should()
            .BeEquivalentTo([
                ("Assets", "2017-08-02"),
                ("Liabilities", "2017-08-02"),
                ("StockholdersEquity", "2017-08-02"),
                ("Goodwill", "2018-08-03"),
            ]);
    }

    private static StatedBalance Balance(FinancialFact fact) =>
        new(
            fact.EquityIssuerId,
            fact.FinancialConceptId,
            fact.PeriodStart,
            fact.PeriodEnd,
            fact.Unit,
            fact.AccessionNumber
        );

    private static void Unchanged(List<FinancialFact> facts) => Read(facts).Should().Equal(facts);

    // Every balance sheet concept as a line of its own.
    private static List<FinancialFact> Read(List<FinancialFact> facts) =>
        Sheets(facts)
            .Read(
                facts,
                facts
                    .Select(fact => fact.FinancialConceptId)
                    .Where(LineIds.Contains)
                    .Distinct()
                    .Select(id => (IReadOnlyList<Guid>)[id])
            );

    private static FinancialFact Pick(List<FinancialFact> line) =>
        FinancialFactSeriesShaper
            .PickPerDate(line, EquityPriority)
            .Should()
            .ContainSingle()
            .Subject;

    private static List<FinancialFact> Equity(List<FinancialFact> facts) =>
        facts.FindAll(fact => EquityPriority.ContainsKey(fact.FinancialConceptId));

    private static Dictionary<Guid, int> EquityPriority =>
        new() { [Id("StockholdersEquity")] = 0, [Id(TotalEquity)] = 1 };

    private static IReadOnlySet<Guid> LineIds =>
        Ids.Where(id => FinancialStatementConcepts.BalanceSheetConcepts.Contains(id.Key))
            .Select(id => id.Value)
            .ToHashSet();

    private static SingleFilingSheets Sheets(IEnumerable<FinancialFact> facts) =>
        SingleFilingSheets.From(
            facts.Select(fact => new StatedSheetTotal(
                fact.EquityIssuerId,
                Ids.Single(id => id.Value == fact.FinancialConceptId).Key.Item1,
                TagOf(fact),
                fact.PeriodEnd,
                fact.Unit,
                fact.Value,
                fact.Form,
                fact.FiledDate,
                fact.AccessionNumber
            )),
            LineIds
        );

    // The figure each concept shows, picked as every statement picks it.
    private static Dictionary<string, (decimal Value, string Accession)> Shown(
        IEnumerable<FinancialFact> facts
    ) =>
        StatementLineFacts
            .PickCurrentlyReportedByConcept(facts, SecFiscalPeriod.FullYear)
            .Values.ToDictionary(TagOf, fact => (fact.Value, fact.AccessionNumber));

    private static List<FinancialFact> In(string unit, List<FinancialFact> facts)
    {
        facts.ForEach(fact => fact.Unit = unit);
        return facts;
    }

    private static List<FinancialFact> Filing(
        string accession,
        string filed,
        params (string Tag, decimal Value)[] lines
    )
    {
        var facts = Filing(filed, lines);
        facts.ForEach(fact => fact.AccessionNumber = accession);
        return facts;
    }

    private static List<FinancialFact> Filing(
        string filed,
        params (string Tag, decimal Value)[] lines
    ) => Filing(filed, FactTaxonomy.UsGaap, lines);

    private static List<FinancialFact> Filing(
        string filed,
        FactTaxonomy taxonomy,
        params (string Tag, decimal Value)[] lines
    ) =>
        [
            .. lines.Select(line => new FinancialFact
            {
                EquityIssuerId = Issuer,
                FinancialConceptId = Id(line.Tag, taxonomy),
                Unit = "USD",
                PeriodType = FactPeriodType.Instant,
                PeriodStart = Date,
                PeriodEnd = Date,
                FiscalYear = 2016,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Value = line.Value,
                Form = DocumentType.TenK,
                FiledDate = DateOnly.Parse(filed),
                AccessionNumber = filed,
            }),
        ];

    private static Guid Id(string tag, FactTaxonomy taxonomy = FactTaxonomy.UsGaap)
    {
        lock (Ids)
            return Ids.TryGetValue((taxonomy, tag), out var id)
                ? id
                : Ids[(taxonomy, tag)] = Guid.NewGuid();
    }

    private static string TagOf(FinancialFact fact) =>
        Ids.Single(id => id.Value == fact.FinancialConceptId).Key.Item2;
}
