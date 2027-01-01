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

        Sheets(Microsoft()).Read([.. Microsoft(), cut], []).Should().Contain(cut);
    }

    [Fact]
    public void ReadRows_ProjectedFigures_LeavesEachConceptTheChosenFiling()
    {
        var facts = Microsoft();

        var read = Sheets(facts)
            .ReadRows(
                facts,
                fact => new StatedBalance(
                    fact.EquityIssuerId,
                    fact.FinancialConceptId,
                    fact.PeriodStart,
                    fact.PeriodEnd,
                    fact.Unit,
                    fact.AccessionNumber
                )
            );

        read.Select(fact => (TagOf(fact), fact.AccessionNumber))
            .Should()
            .BeEquivalentTo([
                ("Assets", "2017-08-02"),
                ("Liabilities", "2017-08-02"),
                ("StockholdersEquity", "2017-08-02"),
                ("Goodwill", "2018-08-03"),
            ]);
    }

    private static void Unchanged(List<FinancialFact> facts) => Read(facts).Should().Equal(facts);

    private static List<FinancialFact> Read(List<FinancialFact> facts) =>
        Sheets(facts).Read(facts, []);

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
            ))
        );

    // The figure each concept shows, picked as every statement picks it.
    private static Dictionary<string, (decimal Value, string Accession)> Shown(
        IEnumerable<FinancialFact> facts
    ) =>
        StatementLineFacts
            .PickCurrentlyReportedByConcept(facts, SecFiscalPeriod.FullYear)
            .Values.ToDictionary(TagOf, fact => (fact.Value, fact.AccessionNumber));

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
