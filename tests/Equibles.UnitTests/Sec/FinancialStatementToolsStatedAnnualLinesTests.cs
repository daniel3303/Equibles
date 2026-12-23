using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;

namespace Equibles.UnitTests.Sec;

// A fiscal-year statement shows the line a host states for the period it is anchored to; a line the host withholds
// stays empty, and every other line, the filer's own included, keeps its fact.
public class FinancialStatementToolsStatedAnnualLinesTests
{
    private static readonly Guid Issuer = Guid.NewGuid();
    private static readonly DateOnly YearEnd = new(2025, 12, 31);

    private static StatementLine Line(string alias) =>
        new(alias, alias, FinancialConceptAliases.TryResolve(alias, out var refs) ? refs : []);

    private static FinancialFact Fact(decimal value, DateOnly? end = null) =>
        new()
        {
            EquityIssuerId = Issuer,
            FinancialConceptId = Guid.NewGuid(),
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(2025, 1, 1),
            PeriodEnd = end ?? YearEnd,
            Value = value,
            FiscalYear = 2025,
            FiscalPeriod = SecFiscalPeriod.FullYear,
        };

    private static AnnualFact Figure(decimal value, DateOnly end) =>
        new()
        {
            FiscalYear = 2025,
            PeriodStart = new DateOnly(2025, 1, 1),
            PeriodEnd = end,
            Unit = "USD",
            FiledValue = value,
            FiledDate = new DateOnly(2026, 2, 1),
            SplitKind = FactSplitKind.None,
        };

    private static AnnualFactRows Stated(
        Dictionary<AnnualFactsMetric, IReadOnlyList<AnnualFact>> histories
    ) => AnnualFactRows.From([(Issuer, new AnnualFactsReading(histories))]);

    private static (
        List<(
            StatementLine Line,
            FinancialConceptAliases.ConceptRef Concept,
            FinancialFact Fact
        )> Selected,
        Dictionary<Guid, FinancialFact> Latest
    ) Statement(params (string Alias, FinancialFact Fact)[] lines)
    {
        var selected = lines
            .Select(entry =>
                (
                    Line: Line(entry.Alias),
                    Concept: entry.Fact == null
                        ? null
                        : new FinancialConceptAliases.ConceptRef(FactTaxonomy.UsGaap, "Tag"),
                    entry.Fact
                )
            )
            .ToList();
        return (
            selected,
            lines
                .Where(entry => entry.Fact != null)
                .ToDictionary(entry => entry.Fact.FinancialConceptId, entry => entry.Fact)
        );
    }

    [Fact]
    public void StatedAnnualLines_ReplacesWithholdsAndKeeps()
    {
        var costs = Fact(60m);
        var filerLine = Fact(5m);
        var (selected, latest) = Statement(
            ("revenue", Fact(100m)),
            ("cost-of-revenue", costs),
            ("net-income", Fact(20m)),
            ("reported:us-gaap:OtherCosts", filerLine)
        );
        var annual = Stated(
            new()
            {
                [AnnualFactsMetric.Revenue] = [Figure(90m, YearEnd)],
                [AnnualFactsMetric.NetIncome] = [],
            }
        );

        var lines = FinancialStatementTools.StatedAnnualLines(
            Issuer,
            2025,
            selected,
            latest,
            annual
        );

        lines[0].Fact.Value.Should().Be(90m);
        lines[0].Concept.Should().BeNull("the stated figure classifies itself");
        lines[1].Fact.Should().BeSameAs(costs);
        lines[2].Fact.Should().BeNull("the host withholds the year's net income");
        lines[3].Fact.Should().BeSameAs(filerLine);
    }

    [Fact]
    public void StatedAnnualLines_FigureForAnotherPeriodEnd_LeavesTheLineEmpty()
    {
        var (selected, latest) = Statement(("revenue", Fact(100m)), ("cost-of-revenue", Fact(60m)));
        var annual = Stated(
            new() { [AnnualFactsMetric.Revenue] = [Figure(90m, new DateOnly(2025, 9, 30))] }
        );

        var lines = FinancialStatementTools.StatedAnnualLines(
            Issuer,
            2025,
            selected,
            latest,
            annual
        );

        lines[0]
            .Fact.Should()
            .BeNull("a figure for another period never moves the statement's period");
        lines[1].Fact.Value.Should().Be(60m);
    }

    [Fact]
    public void StatedAnnualLines_LineTheFactsLack_IsAdded()
    {
        var (selected, latest) = Statement(("revenue", null), ("cost-of-revenue", Fact(60m)));
        var annual = Stated(new() { [AnnualFactsMetric.Revenue] = [Figure(90m, YearEnd)] });

        var lines = FinancialStatementTools.StatedAnnualLines(
            Issuer,
            2025,
            selected,
            latest,
            annual
        );

        lines[0].Fact.Value.Should().Be(90m);
    }

    // The statement stays one filing's column: its costs are the year's own report's.
    [Fact]
    public void StatedAnnualLines_AYearALaterReportRestates_ShowsItsOwnReportsFigure()
    {
        var (selected, latest) = Statement(("revenue", Fact(100m)), ("cost-of-revenue", Fact(60m)));
        var annual = Stated(
            new()
            {
                [AnnualFactsMetric.Revenue] =
                [
                    Figure(70m, YearEnd) with
                    {
                        InOwnReport = Figure(100m, YearEnd),
                    },
                ],
            }
        );

        var lines = FinancialStatementTools.StatedAnnualLines(
            Issuer,
            2025,
            selected,
            latest,
            annual
        );

        lines[0].Fact.Value.Should().Be(100m);
        annual.FigureOf(lines[0].Fact).FiledValue.Should().Be(100m);
    }

    [Fact]
    public void StatedAnnualLines_MetricNotStated_KeepsTheFact()
    {
        var eps = Fact(4m);
        var (selected, latest) = Statement(("eps-diluted", eps));
        var annual = Stated(new() { [AnnualFactsMetric.Revenue] = [Figure(90m, YearEnd)] });

        var lines = FinancialStatementTools.StatedAnnualLines(
            Issuer,
            2025,
            selected,
            latest,
            annual
        );

        lines[0].Fact.Should().BeSameAs(eps);
    }
}
