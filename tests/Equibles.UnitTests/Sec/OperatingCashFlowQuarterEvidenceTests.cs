using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class OperatingCashFlowQuarterEvidenceTests
{
    private static readonly DateOnly YearStart = new(2022, 1, 1);
    private static readonly DateOnly March = new(2022, 3, 31);
    private static readonly DateOnly April = new(2022, 4, 1);
    private static readonly DateOnly June = new(2022, 6, 30);
    private static readonly DateOnly MayFiling = new(2022, 5, 2);
    private static readonly DateOnly AugustFiling = new(2022, 8, 2);
    private static readonly DateOnly ComparativeFiling = new(2023, 8, 2);
    private readonly Guid _issuer = Guid.NewGuid();
    private readonly Guid _concept = Guid.NewGuid();

    [Fact]
    public void AppendDerived_ContradictoryContexts_KeepsH1AndWithholdsQ2UntilCorroborated()
    {
        var q1 = Row(YearStart, March, -15_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var q2 = Row(April, June, 44_000m, AugustFiling);
        var comparative = Row(YearStart, June, 44_000m, ComparativeFiling);
        comparative.FiscalYear++;

        Normalize(q1, h1, q2).Should().Equal(q1, h1);
        var current = Normalize(q1, h1, q2, comparative);
        current.Take(3).Should().Equal(q1, h1, comparative);
        var derived = current.Single(f => f.PeriodStart == April);
        (derived.Value, derived.FiscalYear, derived.FiledDate)
            .Should()
            .Be((59_000m, 2022, ComparativeFiling));
        derived.WorkedOutFrom.Should().Equal(comparative, q1);
        q2.Value.Should().Be(44_000m);
    }

    /// <summary>
    /// Filed operating cash flows: the first quarter, the half-year and the quarter tagged with it.
    /// The half-year's other filing date is one that states no second quarter beside it.
    /// </summary>
    public static TheoryData<
        string,
        long,
        long,
        long,
        string,
        string,
        string,
        long?
    > FiledCashFlows =>
        new()
        {
            // The quarter repeats the half-year, and an earlier or later filing states that half-year alone.
            {
                "2012-01-01 2012-03-31 2012-06-30",
                20_648_000,
                48_683_000,
                48_683_000,
                "2012-04-26",
                "2012-07-26",
                "2013-07-24",
                28_035_000
            },
            {
                "2012-01-01 2012-03-31 2012-06-30",
                -2_356_000,
                -3_250_000,
                -3_250_000,
                "2012-05-11",
                "2013-08-14",
                "2012-08-10",
                -894_000
            },
            {
                "2014-01-01 2014-03-31 2014-06-30",
                17_991_000,
                43_055_000,
                43_055_000,
                "2014-04-24",
                "2015-07-29",
                "2014-07-24",
                25_064_000
            },
            {
                "2015-01-01 2015-03-31 2015-06-30",
                -6_967_000,
                7_842_000,
                7_842_000,
                "2015-04-30",
                "2015-07-29",
                "2016-08-04",
                14_809_000
            },
            {
                "2015-01-01 2015-04-02 2015-07-02",
                423_700_000,
                729_000_000,
                729_000_000,
                "2015-05-01",
                "2016-08-05",
                "2015-07-31",
                305_300_000
            },
            {
                "2017-01-01 2017-03-30 2017-06-29",
                111_700_000,
                334_000_000,
                334_000_000,
                "2017-05-05",
                "2017-08-04",
                "2018-08-01",
                222_300_000
            },
            // No other filing of the same line states the half-year, or it repeats the quarter too.
            {
                "2016-01-01 2016-03-31 2016-06-30",
                93_800_000,
                308_800_000,
                308_800_000,
                "2016-04-29",
                "2016-08-05",
                null,
                null
            },
            {
                "2018-01-01 2018-03-31 2018-06-30",
                -35_506_000,
                29_036_000,
                29_036_000,
                "2018-04-30",
                "2018-08-01",
                null,
                null
            },
            {
                "2020-01-01 2020-03-31 2020-06-30",
                -10_411_000,
                -3_600_000,
                -3_600_000,
                "2020-05-07",
                "2020-08-10",
                null,
                null
            },
            // The quarter is the half-year rounded, or the other way round.
            {
                "2019-01-01 2019-03-31 2019-06-30",
                -45_829_000,
                -91_995_000,
                -92_000_000,
                "2019-05-08",
                "2019-08-08",
                "2020-07-30",
                -46_166_000
            },
            {
                "2022-01-01 2022-03-31 2022-06-30",
                -16_862_000,
                -35_529_000,
                -35_500_000,
                "2022-05-05",
                "2022-08-12",
                "2023-08-03",
                -18_667_000
            },
            {
                "2019-01-01 2019-03-31 2019-06-30",
                -25_187_000,
                -39_961_000,
                -40_000_000,
                "2020-05-07",
                "2020-08-10",
                "2019-09-05",
                -14_774_000
            },
            {
                "2020-01-01 2020-03-31 2020-06-30",
                -71_812_000,
                -126_920_000,
                -126_900_000,
                "2020-05-11",
                "2020-07-30",
                null,
                null
            },
            {
                "2023-01-01 2023-03-31 2023-06-30",
                -5_105_000,
                -8_761_000,
                -8_800_000,
                "2023-05-04",
                "2023-08-03",
                null,
                null
            },
            // The quarter is a figure of its own, also where the half-year beside it does not add up.
            {
                "2016-01-01 2016-03-31 2016-06-30",
                -8_912_000,
                -13_786_000,
                -4_874_000,
                "2016-05-05",
                "2016-08-09",
                null,
                -4_874_000
            },
            {
                "2017-01-01 2017-03-31 2017-06-30",
                -6_194_204,
                -489_499,
                -125_600,
                "2017-05-10",
                "2017-08-14",
                null,
                -125_600
            },
        };

    [Theory]
    [MemberData(nameof(FiledCashFlows))]
    public void AppendDerived_FiledCashFlow_ShowsOnlyASecondQuarterTheFilingsSupport(
        string dates,
        long firstQuarter,
        long halfYear,
        long secondQuarter,
        string firstFiled,
        string secondFiled,
        string halfYearAloneFiled,
        long? expected
    )
    {
        var days = dates.Split(' ').Select(day => DateOnly.Parse(day)).ToArray();
        var (start, firstEnd, secondEnd) = (days[0], days[1], days[2]);
        FinancialFact Filed(DateOnly from, DateOnly to, decimal value, string filed)
        {
            var fact = Row(from, to, value, DateOnly.Parse(filed));
            fact.FiscalYear = start.Year;
            fact.FiscalPeriod = to == firstEnd ? SecFiscalPeriod.Q1 : SecFiscalPeriod.Q2;
            fact.Decimals = null;
            return fact;
        }
        var facts = new List<FinancialFact>
        {
            Filed(start, firstEnd, firstQuarter, firstFiled),
            Filed(start, secondEnd, halfYear, secondFiled),
            Filed(firstEnd.AddDays(1), secondEnd, secondQuarter, secondFiled),
        };
        if (halfYearAloneFiled != null)
            facts.Add(Filed(start, secondEnd, halfYear, halfYearAloneFiled));

        var quarters = Normalize([.. facts]).Where(f => f.PeriodStart > start);

        decimal[] shown = expected is { } value ? [value] : [];
        quarters.Select(f => f.Value).Should().Equal(shown);
    }

    [Theory]
    [InlineData("zero")]
    [InlineData("rounded")]
    [InlineData("unit")]
    [InlineData("dimensions")]
    [InlineData("basis")]
    [InlineData("filing")]
    [InlineData("concept")]
    [InlineData("issuer")]
    [InlineData("seam")]
    [InlineData("per share")]
    [InlineData("point")]
    [InlineData("document")]
    [InlineData("no precision")]
    [InlineData("zero of unstated precision")]
    [InlineData("zero quarter")]
    [InlineData("short stub")]
    public void AppendDerived_LacksContradictoryEvidence_KeepsReportedContext(string difference)
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var q2 = Row(April, June, 44_000m, AugustFiling);
        switch (difference)
        {
            case "zero":
                q1.Value = 0m;
                break;
            case "rounded":
                q1.Value = 2m;
                h1.Decimals = q2.Decimals = -3;
                break;
            case "unit":
                h1.Unit = "EUR";
                break;
            case "dimensions":
                h1.DimensionsKey = "segment";
                break;
            case "basis":
                h1.Source = FinancialFactSource.ReportedStatement;
                break;
            case "filing":
                h1.AccessionNumber = "another-report";
                break;
            case "concept":
                h1.FinancialConceptId = Guid.NewGuid();
                break;
            case "issuer":
                h1.EquityIssuerId = Guid.NewGuid();
                break;
            case "seam":
                q1.PeriodEnd = March.AddDays(-1);
                break;
            case "per share":
                q1.Unit = h1.Unit = q2.Unit = "USD/shares";
                break;
            case "point":
                h1.PeriodType = q2.PeriodType = FactPeriodType.Instant;
                break;
            case "document":
                h1.DocumentId = Guid.NewGuid();
                q2.DocumentId = Guid.NewGuid();
                break;
            case "no precision":
                q1.Decimals = -30;
                break;
            case "zero of unstated precision":
                q1.Value = 0m;
                q1.Decimals = null;
                break;
            case "zero quarter":
                q2.Value = 0m;
                q2.Decimals = null;
                break;
            case "short stub":
                q2.PeriodStart = June.AddDays(-20);
                break;
        }

        Normalize(q1, h1, q2).Should().Contain(q2);
    }

    [Fact]
    public void AppendDerived_ChangedCumulativeAndLaterStandalone_KeepsBothSupportedFigures()
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var echo = Row(April, June, 44_000m, AugustFiling);
        var older = Row(April, June, 17_000m, AugustFiling.AddDays(-1));
        var recast = Row(YearStart, June, 31_000m, ComparativeFiling);
        var supported = Row(April, June, 25_000m, ComparativeFiling);
        var proxy = Row(April, June, 27_000m, ComparativeFiling.AddDays(1));
        proxy.Form = DocumentType.Def14A;

        Normalize(q1, h1, echo, older, recast, proxy).Should().Equal(q1, h1, recast);
        Normalize(q1, h1, echo, older, recast, supported, proxy)
            .Should()
            .Equal(q1, h1, recast, supported);
    }

    [Fact]
    public void AppendDerived_FirstQuarterRecastAfterH1Witness_DoesNotMixTheirVintages()
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var witness = Row(YearStart, June, 44_000m, AugustFiling);
        var recastQ1 = Row(YearStart, March, 4_000m, MayFiling.AddYears(1));
        var h1 = Row(YearStart, June, 44_000m, ComparativeFiling);
        var q2 = Row(April, June, 44_000m, ComparativeFiling);

        Normalize(q1, witness, recastQ1, h1, q2).Should().Equal(q1, witness, recastQ1, h1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AppendDerived_OtherCashFlowScope_CanFillHeldPeriodOnlyWithItsOwnEvidence(
        bool standalone
    )
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var echo = Row(April, June, 44_000m, AugustFiling);
        var otherConcept = Guid.NewGuid();
        var otherQ1 = Row(YearStart, March, 6_000m, ComparativeFiling);
        var otherH1 = Row(YearStart, June, 44_000m, ComparativeFiling);
        otherQ1.FinancialConceptId = otherH1.FinancialConceptId = otherConcept;
        var facts = new List<FinancialFact> { q1, h1, echo, otherQ1, otherH1 };
        if (standalone)
        {
            var otherQ2 = Row(April, June, 38_000m, ComparativeFiling);
            otherQ2.FinancialConceptId = otherConcept;
            facts.Add(otherQ2);
        }

        var normalized = StatementQuarterDerivation.AppendDerived(
            facts,
            null,
            new HashSet<Guid> { _concept, otherConcept }
        );
        decimal[] expected = standalone ? [38_000m] : [];
        normalized.Where(f => f.PeriodStart == April).Select(f => f.Value).Should().Equal(expected);
    }

    [Fact]
    public void AppendDerived_OlderComparative_KeepsItsOwnLabelAndCannotFillTheHeldLabel()
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var echo = Row(April, June, 44_000m, AugustFiling);
        var earlier = Row(
            April.AddYears(-1),
            June.AddYears(-1),
            18_000m,
            AugustFiling.AddYears(-1)
        );
        earlier.FiscalYear--;
        var comparative = Row(earlier.PeriodStart, earlier.PeriodEnd, earlier.Value, AugustFiling);

        Normalize(q1, h1, echo, earlier, comparative).Should().Equal(q1, h1, earlier);
    }

    // The trailing zeros of 40,000,000 alone would allow a rounding of five million.
    [Fact]
    public void AppendDerived_RoundQuarterApartFromTheHalfYear_IsKept()
    {
        var q1 = Row(YearStart, March, -12_000_000m, MayFiling);
        var h1 = Row(YearStart, June, 36_000_000m, AugustFiling);
        var q2 = Row(April, June, 40_000_000m, AugustFiling);
        q1.Decimals = h1.Decimals = q2.Decimals = null;

        Normalize(q1, h1, q2).Should().Contain(q2);
    }

    [Theory]
    [InlineData(2022)]
    [InlineData(2023)]
    public void AppendDerived_LaterFilingRepeatsTheHalfYear_KeepsTheQuarterItsOwnFilingProves(
        int comparativeLabel
    )
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var original = Row(April, June, 38_000m, AugustFiling);
        var laterH1 = Row(YearStart, June, 44_000m, ComparativeFiling);
        var echo = Row(April, June, 44_000m, ComparativeFiling);
        laterH1.FiscalYear = echo.FiscalYear = comparativeLabel;

        Normalize(q1, h1, original, laterH1, echo).Should().Equal(q1, h1, original, laterH1);
    }

    [Theory]
    [InlineData("first quarter")]
    [InlineData("half-year")]
    public void AppendDerived_LaterFilingRepeatsAChangedBasis_WithholdsTheOlderQuarterToo(
        string changed
    )
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var original = Row(April, June, 38_000m, AugustFiling);
        var amount = changed == "half-year" ? 50_000m : 44_000m;
        var laterH1 = Row(YearStart, June, amount, ComparativeFiling);
        var echo = Row(April, June, amount, ComparativeFiling);
        var facts = new List<FinancialFact> { q1, h1, original, laterH1, echo };
        if (changed == "first quarter")
            facts.Add(Row(YearStart, March, 4_000m, MayFiling.AddYears(1)));

        Normalize([.. facts]).Should().NotContain(f => f.PeriodStart == April);
    }

    [Fact]
    public void AppendDerived_LaterFilingRepeatsOnlyTheQuarter_StaysWithheld()
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var echo = Row(April, June, 44_000m, AugustFiling);
        var again = Row(April, June, 44_000m, ComparativeFiling);
        var distinct = Row(April, June, 38_000m, ComparativeFiling);

        Normalize(q1, h1, echo, again).Should().Equal(q1, h1);
        Normalize(q1, h1, echo, distinct).Should().Equal(q1, h1, distinct);
    }

    // The repeated amount was the quarter's all along: the correction changes the half-year beside it.
    [Theory]
    [InlineData(6_000, 50_000, true)]
    [InlineData(4_000, 48_000, true)]
    [InlineData(6_000, 60_000, false)]
    public void AppendDerived_LaterFilingCorrectsTheHalfYear_ShowsTheQuarterThatAddsUpToIt(
        long laterFirstQuarter,
        long laterHalfYear,
        bool shown
    )
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var echo = Row(April, June, 44_000m, AugustFiling);
        var laterQ1 = Row(YearStart, March, laterFirstQuarter, ComparativeFiling);
        var correctedH1 = Row(YearStart, June, laterHalfYear, ComparativeFiling);
        var corrected = Row(April, June, 44_000m, ComparativeFiling);
        FinancialFact[] filed = [q1, h1, echo, laterQ1, correctedH1, corrected];

        FinancialFact[] quarters = shown ? [corrected] : [];
        Normalize(filed).Where(f => f.PeriodStart == April).Should().Equal(quarters);
        OperatingCashFlowQuarterEvidence
            .Read(filed, new HashSet<Guid> { _concept })
            .IsRepeatedHalfYear(corrected)
            .Should()
            .Be(!shown);
    }

    [Fact]
    public void AppendDerived_ProvedCorrectionStatedAgainAlone_KeepsBoth()
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var echo = Row(April, June, 44_000m, AugustFiling);
        var correctedH1 = Row(YearStart, June, 50_000m, ComparativeFiling);
        var corrected = Row(April, June, 44_000m, ComparativeFiling);
        var again = Row(April, June, 44_000m, ComparativeFiling.AddYears(1));

        Normalize(q1, h1, echo, correctedH1, corrected, again)
            .Should()
            .Equal(q1, h1, correctedH1, corrected, again);
    }

    /// <summary>
    /// A half-year of 44,400 after a first quarter of 600 leaves 43,800, which prints as 44,000 to the
    /// thousand: near the half-year, yet the quarter's own amount. 44,400 to the unit is not.
    /// </summary>
    [Theory]
    [InlineData(600, 44_400, 0, 44_000, -3, true)]
    [InlineData(-600, 43_600, 0, 44_000, -3, true)]
    [InlineData(600, 44_000, -3, 43_500, 0, true)]
    [InlineData(600, 44_400, 0, 44_400, 0, false)]
    [InlineData(2_000, 44_400, 0, 44_000, -3, false)]
    [InlineData(400, 44_000, -3, 44_400, 0, false)]
    public void AppendDerived_RoundedQuarterNearTheHalfYear_IsKeptWhereTheFiguresAddUp(
        long firstQuarter,
        long halfYear,
        int halfYearDecimals,
        long secondQuarter,
        int secondQuarterDecimals,
        bool shown
    )
    {
        var q1 = Row(YearStart, March, firstQuarter, MayFiling);
        var h1 = Row(YearStart, June, halfYear, AugustFiling);
        h1.Decimals = halfYearDecimals;
        var q2 = Row(April, June, secondQuarter, AugustFiling);
        q2.Decimals = secondQuarterDecimals;

        Normalize(q1, h1, q2).Contains(q2).Should().Be(shown);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(28)]
    public void AppendDerived_RepeatedHalfYearInFinerPrecision_IsWithheld(int decimals)
    {
        var q1 = Row(YearStart, March, 6.25m, MayFiling);
        var h1 = Row(YearStart, June, 44.75m, AugustFiling);
        var echo = Row(April, June, 44.75m, AugustFiling);
        q1.Decimals = h1.Decimals = echo.Decimals = decimals;

        Normalize(q1, h1, echo).Should().Equal(q1, h1);
    }

    // A zero whose rounding the filing does not state could be any small amount, so it proves nothing.
    [Theory]
    [InlineData(0, true)]
    [InlineData(null, false)]
    public void AppendDerived_OlderZeroQuarter_StaysOnlyWhenItsPrecisionIsStated(
        int? decimals,
        bool shown
    )
    {
        var q1 = Row(YearStart, March, 44_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var original = Row(April, June, 0m, AugustFiling);
        original.Decimals = decimals;
        var laterH1 = Row(YearStart, June, 44_000m, ComparativeFiling);
        var echo = Row(April, June, 44_000m, ComparativeFiling);

        Normalize(q1, h1, original, laterH1, echo).Contains(original).Should().Be(shown);
    }

    // The first quarter comes from the filing that repeats the half-year, or the half-year is recast later: neither
    // leaves two independent figures to subtract.
    [Theory]
    [InlineData("first quarter from the same filing")]
    [InlineData("half-year recast")]
    [InlineData("remainder out of range")]
    public void AppendDerived_LaterHalfYearWithoutIndependentFigures_StaysWithheld(string reason)
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var echo = Row(April, June, 44_000m, AugustFiling);
        var witness = Row(YearStart, June, 44_000m, ComparativeFiling);
        switch (reason)
        {
            case "first quarter from the same filing":
                q1.FiledDate = AugustFiling;
                q1.AccessionNumber = h1.AccessionNumber;
                break;
            case "half-year recast":
                witness.Value = 45_000m;
                break;
            case "remainder out of range":
                q1.Value = -6_000m;
                h1.Value = echo.Value = witness.Value = decimal.MaxValue;
                break;
        }

        Normalize(q1, h1, echo, witness).Should().Equal(q1, h1, witness);
    }

    [Fact]
    public void Read_HeldQuarter_NamesItInItsOwnUnitAndLeavesPointsAlone()
    {
        var q1 = Row(YearStart, March, 6_000m, MayFiling);
        var h1 = Row(YearStart, June, 44_000m, AugustFiling);
        var echo = Row(April, June, 44_000m, AugustFiling);
        var point = Row(April, June, 44_000m, AugustFiling);
        point.PeriodType = FactPeriodType.Instant;
        FinancialFact[] facts = [q1, h1, echo, point];

        var evidence = OperatingCashFlowQuarterEvidence.Read(facts, new HashSet<Guid> { _concept });

        evidence.RefusedEnds("USD").Should().Equal(June);
        evidence.RefusedEnds("EUR").Should().BeEmpty();
        evidence.WithoutRefused(facts).Should().Equal(q1, h1, point);
        OperatingCashFlowQuarterEvidence
            .Read(facts, new HashSet<Guid>())
            .WithoutRefused(facts)
            .Should()
            .Equal(facts);
    }

    private IReadOnlyList<FinancialFact> Normalize(params FinancialFact[] facts) =>
        StatementQuarterDerivation.AppendDerived(facts, null, new HashSet<Guid> { _concept });

    private FinancialFact Row(DateOnly start, DateOnly end, decimal value, DateOnly filed) =>
        new()
        {
            EquityIssuerId = _issuer,
            FinancialConceptId = _concept,
            FiscalYear = 2022,
            FiscalPeriod = end == March ? SecFiscalPeriod.Q1 : SecFiscalPeriod.Q2,
            PeriodStart = start,
            PeriodEnd = end,
            PeriodType = FactPeriodType.Duration,
            Unit = "USD",
            Value = value,
            Decimals = 0,
            FiledDate = filed,
            Form = DocumentType.TenQ,
            AccessionNumber = filed.ToString(
                "yyyyMMdd",
                System.Globalization.CultureInfo.InvariantCulture
            ),
        };
}
