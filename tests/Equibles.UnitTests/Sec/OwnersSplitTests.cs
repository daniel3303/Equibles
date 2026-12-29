using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>Which totals a filing's own parent and minorities lines prove to hold both.</summary>
public class OwnersSplitTests
{
    private static readonly Guid Issuer = Guid.NewGuid();

    // Vinci, 2025: 2,665 and 805 beside 3,469, each to the million.
    [Fact]
    public void ProvenTotals_PartsWithinTheFiledRounding_TheTotalLeaves()
    {
        Proven([Fact(3_469)], [Fact(2_665)], [Fact(805)]).Should().Equal(3_469);
    }

    // Two millions apart is more than the half million each of the three figures can hide.
    [Fact]
    public void ProvenTotals_PartsBeyondTheFiledRounding_TheTotalStays()
    {
        Proven([Fact(3_468)], [Fact(2_665)], [Fact(805)]).Should().BeEmpty();
    }

    [Fact]
    public void ProvenTotals_OutflowsTaggedNegative_AddUpBySize()
    {
        Proven([Fact(-3_469)], [Fact(2_665)], [Fact(-805)]).Should().Equal(-3_469);
    }

    [Theory]
    [InlineData("other filing", "EUR", 2025)]
    [InlineData("report", "USD", 2025)]
    [InlineData("report", "EUR", 2024)]
    public void ProvenTotals_PartsOfAnotherFilingCurrencyOrPeriod_ProveNothing(
        string filing,
        string unit,
        int year
    )
    {
        Proven([Fact(3_469)], [Fact(2_665, filing, unit, year)], [Fact(805, filing, unit, year)])
            .Should()
            .BeEmpty();
    }

    // Ecopetrol, 2021: a later filing repeats the year's total without its parts, as its interim reports state theirs.
    [Fact]
    public void ProvenTotals_AYearWithAnUnprovenTotal_KeepsThemAll_AndSaysNothingOfAnother()
    {
        Proven(
                [Fact(3_469), Fact(3_469, "later report"), Fact(3_472, year: 2024)],
                [Fact(2_665), Fact(2_570, year: 2024)],
                [Fact(805), Fact(902, year: 2024)]
            )
            .Should()
            .Equal(3_472);
    }

    private static IEnumerable<decimal> Proven(
        FinancialFact[] totals,
        FinancialFact[] parents,
        FinancialFact[] minorities
    ) =>
        OwnersSplit
            .ProvenTotals(totals, parents, minorities)
            .Select(total => total.Value / 1_000_000m);

    private static FinancialFact Fact(
        decimal millions,
        string filing = "report",
        string unit = "EUR",
        int year = 2025
    ) =>
        new()
        {
            EquityIssuerId = Issuer,
            Value = millions * 1_000_000m,
            Decimals = -6,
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
