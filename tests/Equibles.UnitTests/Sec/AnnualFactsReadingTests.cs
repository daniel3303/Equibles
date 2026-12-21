using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

namespace Equibles.UnitTests.Sec;

// A reading tells a metric it does not state (the facts answer) from one it states with no figure (withheld).
public class AnnualFactsReadingTests
{
    private static AnnualFact Figure(int year) =>
        new()
        {
            FiscalYear = year,
            PeriodStart = new DateOnly(year, 1, 1),
            PeriodEnd = new DateOnly(year, 12, 31),
            Unit = "USD",
            FiledValue = 1m,
            FiledDate = new DateOnly(year + 1, 2, 1),
            SplitKind = FactSplitKind.None,
        };

    [Fact]
    public void History_TellsAMetricLeftOutFromAnEmptyOne()
    {
        var reading = new AnnualFactsReading(
            new Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>>
            {
                [AnnualFactsMetric.Revenue] = [Figure(2025)],
                [AnnualFactsMetric.NetIncome] = [],
            }
        );

        reading.History(AnnualFactsMetric.Revenue).Should().ContainSingle();
        reading.Overrides(AnnualFactsMetric.NetIncome).Should().BeTrue();
        reading.History(AnnualFactsMetric.NetIncome).Should().BeEmpty();
        reading.Overrides(AnnualFactsMetric.DilutedEps).Should().BeFalse();
        reading.History(AnnualFactsMetric.DilutedEps).Should().BeNull();
    }

    [Fact]
    public void Constructor_CopiesTheHistories()
    {
        var figures = new List<AnnualFact> { Figure(2025) };
        var reading = new AnnualFactsReading(
            new Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>>
            {
                [AnnualFactsMetric.Revenue] = figures,
            }
        );

        figures.Add(Figure(2024));

        reading.History(AnnualFactsMetric.Revenue).Should().ContainSingle();
    }

    [Fact]
    public void Constructor_NullHistory_Throws()
    {
        var act = () =>
            new AnnualFactsReading(
                new Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>>
                {
                    [AnnualFactsMetric.Revenue] = null,
                }
            );

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void None_StatesNoMetric() => AnnualFactsReading.None.Metrics.Should().BeEmpty();
}
