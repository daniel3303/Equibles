using System.Text.Json;
using Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

public class StatementColumnProofTests
{
    private const string Improvements = "PaymentsForCapitalImprovements";
    private static readonly DateOnly YearEnd = new(2026, 1, 3);

    // SEC names Snap-on's 53-week FY2025 and its 52-week FY2024 alike.
    [Fact]
    public void StatedIn_FiftyTwoAndFiftyThreeWeekYears_AreTheirColumns()
    {
        FinancialFact[] years =
        [
            Fact(new(2024, 12, 29), YearEnd, 76_000_000m),
            Fact(new(2023, 12, 31), new(2024, 12, 28), 83_500_000m),
        ];

        StatementColumnProof.StatedIn(Statement(), Improvements, years).Should().Equal(years);
    }

    [Theory]
    [InlineData("12 Months Ended", 371, true)]
    [InlineData("12 Months Ended", 364, true)]
    [InlineData("12 Months Ended", 273, false)]
    [InlineData("12 Months Ended", 334, false)]
    [InlineData("12 Months Ended", 91, false)]
    [InlineData("3 Months Ended", 84, true)]
    [InlineData("3 Months Ended", 182, false)]
    [InlineData("53 Weeks Ended", 371, true)]
    [InlineData("53 Weeks Ended", 364, false)]
    [InlineData("52 Weeks Ended", 364, true)]
    [InlineData("52 Weeks Ended", 366, true)]
    [InlineData("52 Weeks Ended", 371, false)]
    [InlineData("", 371, false)]
    [InlineData(null, 371, false)]
    public void IsSpanOf_AStatedLength_HoldsOnlyItsOwnSpans(
        string duration,
        int days,
        bool expected
    )
    {
        var column = new ReportedStatementColumn { PeriodEnd = YearEnd, Duration = duration };

        StatementColumnProof
            .IsSpanOf(column, YearEnd.AddDays(1 - days), YearEnd)
            .Should()
            .Be(expected);
    }

    [Theory]
    [InlineData("no currency")]
    [InlineData("another currency")]
    [InlineData("no scale")]
    [InlineData("an instant")]
    [InlineData("another end")]
    public void StatedIn_AColumnThatDoesNotProveTheFigure_StatesNothing(string column)
    {
        var statement = Statement();
        var year = statement.Columns[0];
        switch (column)
        {
            case "no currency":
                year.Currency = null;
                break;
            case "another currency":
                year.Currency = "EUR";
                break;
            case "no scale":
                year.Scale = null;
                break;
            case "an instant":
                year.IsInstant = true;
                break;
            default:
                year.PeriodEnd = YearEnd.AddDays(-3);
                break;
        }

        StatementColumnProof
            .StatedIn(statement, Improvements, [Fact(new(2024, 12, 29), YearEnd, 76_000_000m)])
            .Should()
            .BeEmpty();
    }

    private static FinancialFact Fact(DateOnly start, DateOnly end, decimal value) =>
        new()
        {
            Unit = "USD",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = end,
            Value = value,
        };

    private static ReportedStatementPayload Statement() =>
        JsonSerializer.Deserialize<ReportedStatementPayload>(
            File.ReadAllText(
                Path.Combine(
                    AppContext.BaseDirectory,
                    "TestAssets",
                    "ReportedStatements",
                    "Presented",
                    "sna-10k-2025-cashflow.json"
                )
            )
        );
}
