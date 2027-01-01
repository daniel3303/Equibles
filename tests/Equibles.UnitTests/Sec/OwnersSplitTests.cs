using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>Which figures leave where filings state a payment in total and split it between its owners.</summary>
public class OwnersSplitTests
{
    private static readonly Guid Issuer = Guid.NewGuid();

    // Vinci, 2025: 2,665 and 805 beside 3,469, each to the million.
    [Fact]
    public void Superseded_PartsWithinTheFiledRounding_TheTotalLeaves()
    {
        Proven([Fact(3_469)], [Fact(2_665)], [Fact(805)]).Should().Equal(3_469);
    }

    // Two millions apart is more than the half million each of the three figures can hide.
    [Fact]
    public void Superseded_PartsBeyondTheFiledRounding_TheTotalStays()
    {
        Proven([Fact(3_468)], [Fact(2_665)], [Fact(805)]).Should().BeEmpty();
    }

    // A zero explains no difference, however coarsely the figures are rounded; an equal total proves itself.
    [Theory]
    [InlineData(3_469, 3_468, -6, false)]
    [InlineData(3_469, 3_469, -6, true)]
    [InlineData(3_469, 3_469, null, true)]
    public void Superseded_AZeroForTheMinorities_ProvesOnlyAnEqualTotal(
        int total,
        int parent,
        int? decimals,
        bool leaves
    )
    {
        Proven(
                [Fact(total, decimals: decimals)],
                [Fact(parent, decimals: decimals)],
                [Fact(0, decimals: decimals)]
            )
            .Should()
            .HaveCount(leaves ? 1 : 0);
    }

    // Trailing zeros are no rounding: 2,665 and 805 miss 3,469 by one unless the filing says it rounds.
    [Theory]
    [InlineData(3_469, false)]
    [InlineData(3_470, true)]
    public void Superseded_NoStatedPrecision_NeedsAnExactSum(int total, bool leaves)
    {
        Proven(
                [Fact(total, decimals: null)],
                [Fact(2_665, decimals: null)],
                [Fact(805, decimals: null)]
            )
            .Should()
            .HaveCount(leaves ? 1 : 0);
    }

    [Fact]
    public void Superseded_OutflowsTaggedNegative_AddUpBySize()
    {
        Proven([Fact(-3_469)], [Fact(2_665)], [Fact(-805)]).Should().Equal(-3_469);
    }

    [Theory]
    [InlineData("other filing", "EUR", 2025)]
    [InlineData("report", "USD", 2025)]
    [InlineData("report", "EUR", 2024)]
    public void Superseded_PartsOfAnotherFilingCurrencyOrPeriod_ProveNothing(
        string filing,
        string unit,
        int year
    )
    {
        Proven([Fact(3_469)], [Fact(2_665, filing, unit, year)], [Fact(805, filing, unit, year)])
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void Superseded_AParentsLineAnotherFilingStatesAlone_LeavesWithTheTotal()
    {
        Leaving([Fact(100)], [Fact(80), Fact(10, "later report")], [Fact(20)])
            .Should()
            .BeEquivalentTo([100m, 10m]);
    }

    [Fact]
    public void Superseded_ALaterFilingRestatesTheSplit_BothParentsLinesStay()
    {
        Leaving(
                [Fact(100), Fact(102, "later report")],
                [Fact(80), Fact(81, "later report")],
                [Fact(20), Fact(21, "later report")]
            )
            .Should()
            .BeEquivalentTo([100m, 102m]);
    }

    // The next year's report can stamp the comparative with its own year.
    [Fact]
    public void Superseded_OnePeriodStampedUnderTwoFiscalYears_KeepsBothProvenParentsLines()
    {
        var comparative = new[]
        {
            Fact(102, "next report"),
            Fact(81, "next report"),
            Fact(21, "next report"),
        };
        foreach (var figure in comparative)
            figure.FiscalYear = 2026;

        Leaving([Fact(100), comparative[0]], [Fact(80), comparative[1]], [Fact(20), comparative[2]])
            .Should()
            .BeEquivalentTo([100m, 102m]);
    }

    // Beside a total that stays, no parent's line does, whatever form states it: a series ranks the form first.
    [Fact]
    public void Superseded_AnUnprovenTotal_TakesThePeriodFromEveryParentsLine()
    {
        Leaving([Fact(4_791)], [Fact(269), Fact(300, "other form")], [])
            .Should()
            .BeEquivalentTo([269m, 300m]);
    }

    [Fact]
    public void Superseded_AParentsLineWithNoTotal_Stays()
    {
        Leaving([Fact(100, year: 2024)], [Fact(8_114)], [Fact(40)]).Should().BeEmpty();
    }

    // Ecopetrol, 2021: a later filing repeats the year's total without its parts, as its interim reports state theirs.
    [Fact]
    public void Superseded_AYearWithAnUnprovenTotal_KeepsThemAll_AndSaysNothingOfAnother()
    {
        Proven(
                [Fact(3_469), Fact(3_469, "later report"), Fact(3_472, year: 2024)],
                [Fact(2_665), Fact(2_570, year: 2024)],
                [Fact(805), Fact(902, year: 2024)]
            )
            .Should()
            .Equal(3_472);
    }

    // The totals among the figures that leave.
    private static IEnumerable<decimal> Proven(
        FinancialFact[] totals,
        FinancialFact[] parents,
        FinancialFact[] minorities
    ) =>
        OwnersSplit
            .Superseded(totals, parents, minorities)
            .Where(totals.Contains)
            .Select(total => total.Value / 1_000_000m);

    private static IEnumerable<decimal> Leaving(
        FinancialFact[] totals,
        FinancialFact[] parents,
        FinancialFact[] minorities
    ) =>
        OwnersSplit
            .Superseded(totals, parents, minorities)
            .Select(figure => figure.Value / 1_000_000m);

    private static FinancialFact Fact(
        decimal millions,
        string filing = "report",
        string unit = "EUR",
        int year = 2025,
        int? decimals = -6
    ) =>
        new()
        {
            EquityIssuerId = Issuer,
            Value = millions * 1_000_000m,
            Decimals = decimals,
            Unit = unit,
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(year, 1, 1),
            PeriodEnd = new DateOnly(year, 12, 31),
            FiscalYear = year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            AccessionNumber = filing,
            DimensionsKey = "",
        };
}
