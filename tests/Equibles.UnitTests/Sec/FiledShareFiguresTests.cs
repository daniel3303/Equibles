using Equibles.CorporateActions.Data.Models;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Newtonsoft.Json;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// SEC filings that tag an IFRS weighted share count without its scale (Royal Bank of Canada's 40-F for fiscal 2018)
/// or a loss per share without its sign (TMC the metals company), and the figures that only look like either.
/// </summary>
public class FiledShareFiguresTests
{
    private const string Basic = "WeightedAverageNumberOfSharesOutstandingBasic";
    private const string Diluted = "WeightedAverageNumberOfDilutedSharesOutstanding";
    private const string BasicAndDiluted = "WeightedAverageNumberOfShareOutstandingBasicAndDiluted";
    private const string BasicEps = "EarningsPerShareBasic";
    private const string DilutedEps = "EarningsPerShareDiluted";
    private const string BasicAndDilutedEps = "EarningsPerShareBasicAndDiluted";
    private const string Parent = "NetIncomeLoss";
    private const string Total = "ProfitLoss";
    private const string Minority = "NetIncomeLossAttributableToNoncontrollingInterest";
    private const string Discontinued = "IncomeLossFromDiscontinuedOperationsNetOfTax";
    private const string Preferred = "PreferredStockDividendsIncomeStatementImpact";

    private const string IfrsParent = "ProfitLossAttributableToOwnersOfParent";
    private const string IfrsEps = "DilutedEarningsLossPerShare";
    private const string IfrsDiluted = "AdjustedWeightedAverageShares";

    private const string First = "0000000001-24-000001";
    private const string Second = "0000000001-25-000001";

    // Its 40-F for 2018 tags both years in thousands. The first filing that states a count in full is for 2019: a year
    // from 2018, which it proves, and two from 2017, which nothing does.
    [Fact]
    public void Judge_RoyalBankOfCanada_RestoresTheScaleOfTheCountsAnAdjacentYearProves()
    {
        var verdicts = Judge(Recorded("companyfacts-royal-bank-of-canada-share-figures.json"));

        verdicts
            .Should()
            .OnlyContain(v =>
                v.Rule == FiledShareRule.CorrectedShareCount
                && v.Witness.Shares.AccessionNumber == "0001193125-20-307790"
            );
        verdicts
            .Select(v => (v.Fact.AccessionNumber, v.Fact.PeriodEnd.Year, v.Filed, v.Corrected))
            .Should()
            .BeEquivalentTo([
                ("0001193125-18-335763", 2018, 1_450_485m, (decimal?)1_450_485_000m),
                ("0001193125-19-305684", 2018, 1_450_485m, 1_450_485_000m),
                ("0001193125-19-305684", 2019, 1_440_682m, 1_440_682_000m),
            ]);
    }

    // Every year from 2020 to 2025 adds up, and a quarter's loss of 0.0545 a share is the 0.05 it prints.
    [Fact]
    public void Judge_Tmc_NegatesEveryLossPerShare()
    {
        var facts = Recorded("companyfacts-tmc-share-figures.json");

        var verdicts = Judge(facts);

        var earnings = facts.Where(f => f.Unit == "USD/shares").ToList();
        verdicts.Select(v => v.Fact).Should().BeEquivalentTo(earnings);
        verdicts
            .Should()
            .HaveCount(11)
            .And.OnlyContain(v =>
                v.Rule == FiledShareRule.CorrectedLossPerShare && v.Corrected == -v.Filed
            );
    }

    [Theory]
    [InlineData(50_000, 50_000_000)]
    [InlineData(50, 50_000_000)]
    [InlineData(50_000_000_000, 50_000_000)]
    [InlineData(50_000_000_000_000, 50_000_000)]
    public void Judge_CountAnotherFilingProvesAtItsSize_IsCorrected(long filed, long expected)
    {
        var verdict = Judge([
                .. IfrsYear(First, 2023, profit: 100_000_000m, eps: 2m, shares: filed),
                .. IfrsYear(Second, 2024, profit: 110_000_000m, eps: 2.2m, shares: 50_000_000m),
            ])
            .Should()
            .ContainSingle()
            .Subject;

        verdict.Fact.AccessionNumber.Should().Be(First);
        verdict.Corrected.Should().Be(expected);
        verdict.Witness.Shares.AccessionNumber.Should().Be(Second);
    }

    // The ratio is exact, but it does not say which of the three figures is wrong.
    [Fact]
    public void Judge_CountNoOtherFilingProves_IsLeft() =>
        Judge(IfrsYear(First, 2023, 100_000_000m, 2m, 50_000m)).Should().BeEmpty();

    // Kentucky First Federal tags its profit a thousand times too large beside the right shares.
    [Fact]
    public void Judge_CountAnotherFilingProvesAsFiled_IsLeft() =>
        Judge([
                .. IfrsYear(First, 2023, 100_000_000_000m, 2m, 50_000_000m),
                .. IfrsYear(Second, 2024, 110_000_000m, 2.2m, 50_000_000m),
            ])
            .Should()
            .BeEmpty();

    [Fact]
    public void Judge_CountProvenAtBothSizes_IsLeft() =>
        Judge([
                .. IfrsYear(First, 2023, 100_000_000m, 2m, 50_000m),
                .. IfrsYear(Second, 2024, 110_000_000m, 2.2m, 50_000_000m),
                .. IfrsYear("0000000001-26-000001", 2024, 110_000m, 2.2m, 50_000m),
            ])
            .Should()
            .BeEmpty();

    // A count that is a thousandth of the year before because a thousand shares became one.
    [Fact]
    public void Judge_ThousandfoldConsolidation_IsLeft()
    {
        FinancialFact[] facts =
        [
            .. IfrsYear(First, 2023, 100_000_000m, 0.10m, 1_000_000_000m),
            // The new count beside earnings per share still on the old basis.
            .. IfrsYear(Second, 2024, 100_000_000m, 0.10m, 1_000_000m),
        ];
        var consolidation = new StockSplit
        {
            EffectiveDate = new DateOnly(2024, 7, 1),
            Numerator = 1,
            Denominator = 1_000,
        };

        Judge(facts, consolidation).Should().BeEmpty();
        Judge(facts).Should().ContainSingle("only the consolidation explains the change");
    }

    [Fact]
    public void Judge_CountProvenAcrossASplit_IsCorrected() =>
        Judge(
                [
                    .. IfrsYear(First, 2023, 100_000_000m, 2m, 50_000m),
                    .. IfrsYear(Second, 2024, 110_000_000m, 0.22m, 500_000_000m),
                ],
                new StockSplit
                {
                    EffectiveDate = new DateOnly(2024, 7, 1),
                    Numerator = 10,
                    Denominator = 1,
                }
            )
            .Should()
            .ContainSingle()
            .Which.Corrected.Should()
            .Be(50_000_000m);

    // Rounded to a cent, nine cents say too little about a thousand.
    [Theory]
    [InlineData(0.09, false)]
    [InlineData(0.10, true)]
    public void Judge_SmallEarnings_ProveNoScale(double eps, bool corrected) =>
        Judge([
                .. IfrsYear(First, 2023, 50_000_000m * (decimal)eps, (decimal)eps, 50_000m),
                .. IfrsYear(Second, 2024, 110_000_000m, 2.2m, 50_000_000m),
            ])
            .Should()
            .HaveCount(corrected ? 1 : 0);

    [Fact]
    public void Judge_WitnessOfADistantPeriod_ProvesNothing() =>
        Judge([
                .. IfrsYear(First, 2021, 100_000_000m, 2m, 50_000m),
                .. IfrsYear(Second, 2024, 110_000_000m, 2.2m, 50_000_000m),
            ])
            .Should()
            .BeEmpty();

    // The first quarter of 2023 beside a period another filing proves: what confirms a count is the same period, the one
    // next to it or the same one a year apart, of the same length. A fourth quarter is none of these.
    [Theory]
    [InlineData("2023-10-01", "2023-12-31", false)]
    [InlineData("2023-01-01", "2023-06-30", false)]
    [InlineData("2023-01-01", "2023-12-31", false)]
    [InlineData("2023-07-01", "2023-09-30", false)]
    [InlineData("2023-01-01", "2023-03-31", true)]
    [InlineData("2023-04-01", "2023-06-30", true)]
    [InlineData("2022-10-01", "2022-12-31", true)]
    [InlineData("2024-01-01", "2024-03-31", true)]
    // A fiscal calendar of whole weeks.
    [InlineData("2023-04-03", "2023-07-02", true)]
    public void Judge_Quarter_IsProvenOnlyByTheSameOrAnAdjacentReportingPeriod(
        string start,
        string end,
        bool proven
    )
    {
        var quarter = IfrsYear(First, 2023, 100_000_000m, 2m, 50_000m);
        foreach (var fact in quarter)
            fact.PeriodEnd = new DateOnly(2023, 3, 31);
        var other = IfrsYear(Second, 2023, 110_000_000m, 2.2m, 50_000_000m);
        foreach (var fact in other)
            (fact.PeriodStart, fact.PeriodEnd) = (DateOnly.Parse(start), DateOnly.Parse(end));

        Judge([.. quarter, .. other]).Should().HaveCount(proven ? 1 : 0);
    }

    // European, Chinese and Hong Kong reports are stored under the same sources.
    [Fact]
    public void Judge_AccessionOfAnotherRegulator_IsNotRead() =>
        Judge(Year("549300JUGBT2EH17X827-2023", 2023, -100_000_000m, 2m, 50_000_000m))
            .Should()
            .BeEmpty();

    [Fact]
    public void Judge_LossPerShareBesideACountOffByItsScale_IsSizedAtTheCorrectedCount()
    {
        var verdicts = Judge([
            .. IfrsYear(First, 2023, -100_000_000m, 2m, 50_000m),
            .. IfrsYear(Second, 2024, -110_000_000m, -2.2m, 50_000_000m),
        ]);

        verdicts
            .Select(v => (v.Rule, v.Corrected))
            .Should()
            .BeEquivalentTo([
                (FiledShareRule.CorrectedShareCount, (decimal?)50_000_000m),
                (FiledShareRule.CorrectedLossPerShare, -2m),
            ]);
    }

    // The same filings in US GAAP, whose weighted counts this rule reads and never changes.
    [Theory]
    [InlineData(Diluted, DilutedEps)]
    [InlineData(Basic, BasicEps)]
    [InlineData(BasicAndDiluted, BasicAndDilutedEps)]
    public void Judge_UsWeightedCountAnotherFilingProvesAtAnotherSize_IsLeft(
        string count,
        string perShare
    )
    {
        foreach (var filed in new[] { 50m, 50_000m, 50_000_000_000m, 50_000_000_000_000m })
            Judge([
                    .. UsYear(First, 2023, count, perShare, 100_000_000m, 2m, filed),
                    .. UsYear(Second, 2024, count, perShare, 110_000_000m, 2.2m, 50_000_000m),
                ])
                .Should()
                .BeEmpty();
    }

    // The corrected count would prove the sign. At the one the filing tags nothing does, so nothing is negated on it.
    [Theory]
    [InlineData(Diluted, DilutedEps)]
    [InlineData(Basic, BasicEps)]
    [InlineData(BasicAndDiluted, BasicAndDilutedEps)]
    public void Judge_LossPerShareBesideAUsCountOffByItsScale_IsWithheldAtTheFiledCount(
        string count,
        string perShare
    )
    {
        var verdict = Judge([
                .. UsYear(First, 2023, count, perShare, -100_000_000m, 2m, 50_000m),
                .. UsYear(Second, 2024, count, perShare, -110_000_000m, -2.2m, 50_000_000m),
            ])
            .Should()
            .ContainSingle()
            .Subject;

        verdict.Rule.Should().Be(FiledShareRule.UnprovenLossPerShare);
        verdict.Corrected.Should().BeNull();
        verdict.SharesRead.Should().Be(50_000m);
    }

    // Only a total is tagged, which the earnings per share need not divide: left as filed, as without any count.
    [Fact]
    public void Judge_LossPerShareOfATotalBesideAUsCountOffByItsScale_IsLeft()
    {
        var loss = UsYear(First, 2023, Diluted, DilutedEps, -100_000_000m, 2m, 50_000m);
        loss[0].FinancialConceptId = Ids[(FactTaxonomy.UsGaap, Total)];

        Judge([.. loss, .. Year(Second, 2024, -110_000_000m, -2.2m, 50_000_000m)])
            .Should()
            .BeEmpty();
    }

    // A count another filing contradicts says nothing against the one beside this loss.
    [Fact]
    public void Judge_LossPerShareProvenByItsOwnUsCount_IsNegatedWhateverOtherFilingsTag()
    {
        var verdict = Judge([
                .. Year(First, 2023, -100_000_000m, 2m, 50_000_000m),
                .. Year(Second, 2024, -110_000_000m, -2.2m, 50_000m),
            ])
            .Should()
            .ContainSingle()
            .Subject;

        verdict.Fact.AccessionNumber.Should().Be(First);
        verdict.Corrected.Should().Be(-2m);
    }

    // The sign is wrong or the figure is: the positive one is not shown, and nothing is made up for it.
    [Theory]
    [InlineData(Discontinued, -130_000_000)]
    [InlineData(Preferred, 5_000_000)]
    public void Judge_PositiveEarningsBesideALossOfSeveralParts_AreWithheld(string tag, long value)
    {
        var verdict = Judge([
                .. Year(First, 2023, -100_000_000m, 2m, 50_000_000m),
                Fact(First, 2023, tag, value),
            ])
            .Should()
            .ContainSingle()
            .Subject;

        verdict.Rule.Should().Be(FiledShareRule.UnprovenLossPerShare);
        verdict.Corrected.Should().BeNull();
    }

    // Continuing operations earned 0.60 a share in a year a disposal turned into a net loss.
    [Fact]
    public void Judge_EarningsFromContinuingOperationsBesideANetLoss_AreWithheldNeverNegated() =>
        Judge([
                .. Year(First, 2023, -100_000_000m, 0.60m, 50_000_000m),
                Fact(First, 2023, Discontinued, -130_000_000m),
            ])
            .Should()
            .ContainSingle()
            .Which.Rule.Should()
            .Be(FiledShareRule.UnprovenLossPerShare);

    // At the decimals the figure is printed with, which Company Facts shortens: its 0.1 is 0.10.
    [Theory]
    [InlineData(0.05, 0.0545, true)]
    [InlineData(0.05, 0.0551, false)]
    [InlineData(0.01, 0.005, true)]
    [InlineData(0.01, 0.004, false)]
    [InlineData(0.012, 0.0124, true)]
    [InlineData(0.012, 0.0127, false)]
    [InlineData(0.1, 0.14, false)]
    [InlineData(0.1, 0.1049, true)]
    [InlineData(2, 2.05, true)]
    [InlineData(2, 2.15, false)]
    public void Judge_LossPerShareAsPrinted_ProvesTheSign(
        double eps,
        double computed,
        bool proven
    ) =>
        Judge(Year(First, 2023, -100_000_000m * (decimal)computed, (decimal)eps, 100_000_000m))
            .Should()
            .ContainSingle()
            .Which.Rule.Should()
            .Be(
                proven ? FiledShareRule.CorrectedLossPerShare : FiledShareRule.UnprovenLossPerShare
            );

    // Loss per share and share count under each other's tags multiply to the loss as well.
    [Theory]
    [InlineData(777_893, 0.21, -164_826)]
    [InlineData(416_928, -0.51, -219_262)]
    public void Judge_SharesAndEarningsUnderEachOthersTags_AreWithheldNeverNegated(
        double eps,
        double shares,
        double profit
    ) =>
        Judge(Year(First, 2023, (decimal)profit, (decimal)eps, (decimal)shares))
            .Should()
            .ContainSingle()
            .Which.Rule.Should()
            .Be(FiledShareRule.UnprovenLossPerShare);

    [Fact]
    public void Judge_PositiveEarningsWithoutAShareCount_AreWithheld() =>
        Judge([
                Fact(First, 2023, Parent, -100_000_000m),
                Fact(First, 2023, BasicEps, 2m, "USD/shares"),
            ])
            .Should()
            .ContainSingle()
            .Which.Rule.Should()
            .Be(FiledShareRule.UnprovenLossPerShare);

    // A total shared with a minority can be a loss while the owners, whose shares these are, made a profit.
    [Theory]
    [InlineData(2, true, null)]
    [InlineData(0.6, true, null)]
    [InlineData(0.6, false, null)]
    [InlineData(2, false, -2)]
    public void Judge_OnlyATotalLoss_DecidesNothingBesideAMinority(
        double eps,
        bool hasMinority,
        int? expected
    )
    {
        List<FinancialFact> facts =
        [
            Fact(First, 2023, Total, -100_000_000m),
            Fact(First, 2023, BasicEps, (decimal)eps, "USD/shares"),
            Fact(First, 2023, Basic, 50_000_000m, "shares"),
        ];
        if (hasMinority)
            facts.Add(Fact(First, 2023, Minority, -130_000_000m));

        Judge(facts).Select(v => v.Corrected).Should().Equal(expected is { } e ? [e] : []);
    }

    // A line tagged at zero is a line the filing has.
    [Theory]
    [InlineData(Total, Minority, null)]
    [InlineData(Parent, Preferred, FiledShareRule.UnprovenLossPerShare)]
    [InlineData(Parent, Discontinued, FiledShareRule.UnprovenLossPerShare)]
    public void Judge_LossPerShareBesideALineTaggedAtZero_IsNeverNegated(
        string profit,
        string line,
        FiledShareRule? expected
    ) =>
        Judge([
                Fact(First, 2023, profit, -100_000_000m),
                Fact(First, 2023, BasicEps, 2m, "USD/shares"),
                Fact(First, 2023, Basic, 50_000_000m, "shares"),
                Fact(First, 2023, line, 0m),
            ])
            .Select(v => (FiledShareRule?)v.Rule)
            .Should()
            .Equal(expected is { } rule ? [rule] : []);

    [Theory]
    [InlineData(
        FactTaxonomy.UsGaap,
        "IncomeLossFromDiscontinuedOperationsNetOfTaxIncludingPortionAttributableToNoncontrollingInterest"
    )]
    [InlineData(
        FactTaxonomy.UsGaap,
        "IncomeLossFromDiscontinuedOperationsNetOfTaxAttributableToNoncontrollingInterest"
    )]
    [InlineData(
        FactTaxonomy.UsGaap,
        "DiscontinuedOperationIncomeLossFromDiscontinuedOperationBeforeIncomeTax"
    )]
    [InlineData(
        FactTaxonomy.UsGaap,
        "DiscontinuedOperationGainLossOnDisposalOfDiscontinuedOperationNetOfTax"
    )]
    [InlineData(
        FactTaxonomy.IfrsFull,
        "ProfitLossFromDiscontinuedOperationsAttributableToOrdinaryEquityHoldersOfParentEntity"
    )]
    [InlineData(FactTaxonomy.IfrsFull, "ProfitLossBeforeTaxDiscontinuedOperations")]
    public void Judge_LossPerShareBesideAnyLineOfADiscontinuedOperation_IsNeverNegated(
        FactTaxonomy taxonomy,
        string tag
    )
    {
        var line = Fact(First, 2023, Parent, -10_000_000m);
        line.FinancialConceptId = Ids.GetValueOrDefault((taxonomy, tag));

        Judge([.. Year(First, 2023, -100_000_000m, 2m, 50_000_000m), line])
            .Should()
            .ContainSingle()
            .Which.Rule.Should()
            .Be(FiledShareRule.UnprovenLossPerShare);
    }

    // The filing's own precision decides where it reports one. An exact value and fewer decimals than the figure shows
    // say nothing about how it was rounded.
    [Theory]
    [InlineData(0.05, 3, 0.054, false)]
    [InlineData(0.05, 3, 0.0504, true)]
    [InlineData(0.05, 2, 0.054, true)]
    [InlineData(0.1, 1, 0.14, true)]
    [InlineData(0.1, 2, 0.14, false)]
    [InlineData(0.05, 0, 0.054, true)]
    [InlineData(0.05, -3, 0.054, true)]
    [InlineData(0.05, int.MaxValue, 0.054, true)]
    public void Judge_LossPerShareOfAReportedPrecision_IsProvenAtThatPrecision(
        double eps,
        int decimals,
        double computed,
        bool proven
    )
    {
        var facts = Year(
            First,
            2023,
            -100_000_000m * (decimal)computed,
            (decimal)eps,
            100_000_000m
        );
        facts.Single(fact => fact.Unit == "USD/shares").Decimals = decimals;

        Judge(facts)
            .Should()
            .ContainSingle()
            .Which.Rule.Should()
            .Be(
                proven ? FiledShareRule.CorrectedLossPerShare : FiledShareRule.UnprovenLossPerShare
            );
    }

    // Avalon's 20-F tags a loss per share beside a profit: there the profit lacks its sign.
    [Fact]
    public void Judge_NegativeEarningsBesideAProfit_AreLeft() =>
        Judge(Year(First, 2023, 100_000_000m, -2m, 50_000_000m)).Should().BeEmpty();

    [Fact]
    public void Judge_PositiveEarningsWhereTheProfitLinesDisagree_AreLeft() =>
        Judge([
                .. Year(First, 2023, -100_000_000m, 2m, 50_000_000m),
                Fact(First, 2023, Total, 90_000_000m),
            ])
            .Should()
            .BeEmpty();

    // PicPay tags each owners' profit as a loss. One filing proves it against the total, so the earnings per share are
    // the right figure in every other one, where nothing else is tagged.
    [Fact]
    public void Judge_PositiveEarningsOfAFilerWhoseOwnersProfitIsProvenMisSigned_AreLeft()
    {
        List<FinancialFact> facts =
        [
            .. Year(First, 2023, -100_000_000m, 2m, 50_000_000m),
            .. Year(Second, 2024, -110_000_000m, 2.2m, 50_000_000m),
            Fact(Second, 2024, Total, 115_000_000m),
            Fact(Second, 2024, Minority, 5_000_000m),
        ];
        foreach (var fact in facts)
            fact.Form = DocumentType.TwentyF;

        Judge(facts).Should().BeEmpty();
    }

    [Fact]
    public void Judge_InAnyOrder_ReachesTheSameVerdicts()
    {
        var facts = Recorded("companyfacts-royal-bank-of-canada-share-figures.json");

        var backwards = Judge([.. facts.AsEnumerable().Reverse()]);

        backwards.Should().BeEquivalentTo(Judge(facts));
    }

    private static IReadOnlyList<FiledShareVerdict> Judge(
        IReadOnlyCollection<FinancialFact> facts,
        params StockSplit[] splits
    ) => FiledShareFigures.Judge(facts, Concepts, splits);

    private static readonly Dictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> Concepts =
        FiledShareFigures.ConceptsRead.ToDictionary(_ => Guid.NewGuid());

    private static readonly Dictionary<(FactTaxonomy Taxonomy, string Tag), Guid> Ids =
        Concepts.ToDictionary(concept => concept.Value, concept => concept.Key);

    private static List<FinancialFact> Year(
        string accession,
        int year,
        decimal profit,
        decimal eps,
        decimal shares
    ) => UsYear(accession, year, Diluted, DilutedEps, profit, eps, shares);

    private static List<FinancialFact> UsYear(
        string accession,
        int year,
        string count,
        string perShare,
        decimal profit,
        decimal eps,
        decimal shares
    ) =>
        [
            Fact(accession, year, Parent, profit),
            Fact(accession, year, perShare, eps, "USD/shares"),
            Fact(accession, year, count, shares, "shares"),
        ];

    private static List<FinancialFact> IfrsYear(
        string accession,
        int year,
        decimal profit,
        decimal eps,
        decimal shares
    ) =>
        [
            Fact(accession, year, IfrsParent, profit, "USD", FactTaxonomy.IfrsFull),
            Fact(accession, year, IfrsEps, eps, "USD/shares", FactTaxonomy.IfrsFull),
            Fact(accession, year, IfrsDiluted, shares, "shares", FactTaxonomy.IfrsFull),
        ];

    private static FinancialFact Fact(
        string accession,
        int year,
        string tag,
        decimal value,
        string unit = "USD",
        FactTaxonomy taxonomy = FactTaxonomy.UsGaap
    ) =>
        new()
        {
            FinancialConceptId = Ids[(taxonomy, tag)],
            Unit = unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(year, 1, 1),
            PeriodEnd = new DateOnly(year, 12, 31),
            Value = value,
            Form = DocumentType.TenK,
            FiledDate = new DateOnly(2000 + int.Parse(accession.Split('-')[1][^2..]), 3, 1),
            AccessionNumber = accession,
        };

    private static List<FinancialFact> Recorded(string fixture)
    {
        var response = JsonConvert.DeserializeObject<CompanyFactsResponse>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", fixture))
        );
        return
        [
            .. from taxonomy in response.Facts
            from concept in taxonomy.Value
            from unit in concept.Value.Units
            from value in unit.Value
            select new FinancialFact
            {
                FinancialConceptId = Ids[
                    (
                        taxonomy.Key == "ifrs-full" ? FactTaxonomy.IfrsFull : FactTaxonomy.UsGaap,
                        concept.Key
                    )
                ],
                Unit = unit.Key,
                PeriodType = FactPeriodType.Duration,
                PeriodStart = value.Start.Value,
                PeriodEnd = value.End,
                Value = value.Val,
                Form = DocumentType.FromDisplayName(value.Form),
                FiledDate = value.Filed,
                AccessionNumber = value.Accn,
            },
        ];
    }
}
