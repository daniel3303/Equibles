using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Mcp.Tools;

namespace Equibles.UnitTests.Sec;

// The consolidated revenue row a breakdown shows is the annual revenue a host states; without it, the facts' total.
public class RevenueBreakdownToolsStatedRevenueTotalsTests
{
    private static readonly Guid Issuer = Guid.NewGuid();

    private static AnnualFact Figure(
        int year,
        decimal value,
        int? filedDay = 1,
        Guid? document = null
    ) =>
        new()
        {
            FiscalYear = year,
            PeriodStart = new DateOnly(year, 1, 1),
            PeriodEnd = new DateOnly(year, 12, 31),
            Unit = "USD",
            FiledValue = value,
            FiledDate = filedDay is { } day ? new DateOnly(year + 1, 2, day) : null,
            SplitKind = FactSplitKind.None,
            DocumentId = document,
        };

    private static Dictionary<
        (DateOnly PeriodEnd, string Unit),
        (decimal Value, Guid? DocumentId)
    > Filed() =>
        new()
        {
            [(new DateOnly(2025, 12, 31), "USD")] = (100m, Guid.NewGuid()),
            [(new DateOnly(2024, 12, 31), "USD")] = (80m, Guid.NewGuid()),
        };

    private static AnnualFactRows Stated(AnnualFactsMetric metric, params AnnualFact[] figures) =>
        AnnualFactRows.From([
            (
                Issuer,
                new AnnualFactsReading(
                    new Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>>
                    {
                        [metric] = figures,
                    }
                )
            ),
        ]);

    [Fact]
    public void StatedRevenueTotals_StatedRevenue_IsTheTotalRowWithItsDocument()
    {
        var document = Guid.NewGuid();

        var totals = RevenueBreakdownTools.StatedRevenueTotals(
            Issuer,
            Filed(),
            Stated(
                AnnualFactsMetric.Revenue,
                Figure(2025, 90m, document: document),
                Figure(2023, 70m)
            )
        );

        totals.Should().HaveCount(2, "2024 is withheld");
        totals[(new DateOnly(2025, 12, 31), "USD")].Should().Be((90m, document));
        totals[(new DateOnly(2023, 12, 31), "USD")].Should().Be((70m, (Guid?)null));
    }

    [Fact]
    public void StatedRevenueTotals_AYearALaterReportRestates_IsTheTotalOfItsOwnReport()
    {
        var totals = RevenueBreakdownTools.StatedRevenueTotals(
            Issuer,
            Filed(),
            Stated(
                AnnualFactsMetric.Revenue,
                Figure(2025, 70m) with
                {
                    InOwnReport = Figure(2025, 90m),
                }
            )
        );

        totals[(new DateOnly(2025, 12, 31), "USD")].Value.Should().Be(90m);
    }

    [Fact]
    public void StatedRevenueTotals_TwoFiguresOnOnePeriod_TakesTheHostsFirstEvenWithoutAFiledDate()
    {
        // A figure naming no filing has no date to rank by, and none stands in for it: the host's order decides.
        var totals = RevenueBreakdownTools.StatedRevenueTotals(
            Issuer,
            Filed(),
            Stated(
                AnnualFactsMetric.Revenue,
                Figure(2025, 90m, filedDay: null),
                Figure(2025, 95m, filedDay: 20)
            )
        );

        totals[(new DateOnly(2025, 12, 31), "USD")].Value.Should().Be(90m);
    }

    [Fact]
    public void StatedRevenueTotals_RevenueNotStated_KeepsTheFactsTotals()
    {
        var filed = Filed();

        RevenueBreakdownTools
            .StatedRevenueTotals(
                Issuer,
                filed,
                Stated(AnnualFactsMetric.NetIncome, Figure(2025, 5m))
            )
            .Should()
            .BeSameAs(filed);
        RevenueBreakdownTools
            .StatedRevenueTotals(Issuer, filed, AnnualFactRows.Empty)
            .Should()
            .BeSameAs(filed);
    }

    [Fact]
    public void StatedRevenueTotals_EmptyHistory_ShowsNoTotal() =>
        RevenueBreakdownTools
            .StatedRevenueTotals(Issuer, Filed(), Stated(AnnualFactsMetric.Revenue))
            .Should()
            .BeEmpty();
}
