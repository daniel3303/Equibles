using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Captures;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A host without an <c>INotedFigureSource</c> reads what it read before one could be registered: the fixture holds
/// the answers, rows and card notes recorded on the code before it.
/// </summary>
public sealed class NotedFigureDefaultHostTests : FactCalculationTestBase
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly StringBuilder _answers = new();

    [Fact]
    public async Task Tools_NoSource_AnswerAsRecorded()
    {
        await Seed();

        foreach (var statement in new[] { "income", "balance", "cashflow" })
        {
            await Statement("ACME", statement);
            foreach (var period in new[] { "FY", "Q1", "Q2", "Q4" })
                await Statement("ACME", statement, 2024, period);
            await Statement("ACME", statement, 2024, "FY", "2025-01-31");
            await Statement("HALF", statement);
            foreach (var period in new[] { "H1", "H2" })
                await Statement("HALF", statement, 2024, period);
            await Statement("NONE", statement);
        }
        foreach (var concept in new[] { "revenue", "net-income", "total-assets", "capex" })
        foreach (var ticker in new[] { "ACME", "HALF", "NONE" })
        {
            await History(ticker, concept);
            await History(ticker, concept, original: true);
            await History(ticker, concept, form: "10-K");
            await History(ticker, concept, period: "Q4");
            await History(ticker, concept, period: "H2");
            await History(ticker, concept, maxResults: 2);
            await History(ticker, concept, from: "2030-01-01");
        }
        foreach (var basis in new[] { "fiscal", "calendar" })
        {
            using var captured = McpResultCapture.Begin();
            Record(
                await Facts()
                    .CompareFinancialFact(["ACME", "HALF", "NONE"], "revenue", 2024, basis: basis),
                captured.Get<FinancialFactComparisonCapture>() is { } capture
                    ? new { capture.Rows, capture.Notes }
                    : null
            );
        }

        _answers
            .ToString()
            .Should()
            .Be(
                (
                    await System.IO.File.ReadAllTextAsync(
                        Path.Combine(
                            AppContext.BaseDirectory,
                            "Sec/Fixtures/financial-tools-without-a-noted-figure.txt"
                        )
                    )
                ).ReplaceLineEndings("\n")
            );
    }

    // Every hole a source could fill is here: a year without net income, a quarter that cannot be worked out, a
    // half-year without its year, a statement with no line of its own and a company with no fact at all.
    private async Task Seed()
    {
        var issuer = QuarterlyCompany("ACME");
        foreach (
            var fact in Db
                .ChangeTracker.Entries<FinancialFact>()
                .Select(entry => entry.Entity)
                .Where(fact =>
                    ReferenceEquals(fact.FinancialConcept, NetIncome)
                    && fact.FiscalYear == 2024
                    && fact.FiscalPeriod is SecFiscalPeriod.FullYear or SecFiscalPeriod.Q2
                )
                .ToList()
        )
            Db.Entry(fact).State = Microsoft.EntityFrameworkCore.EntityState.Detached;
        var assets = Concept("Assets");
        foreach (var year in new[] { 2022, 2023 })
            Fact(
                issuer,
                assets,
                900m,
                $"{year}-12-31",
                $"{year}-12-31",
                SecFiscalPeriod.FullYear,
                $"{year + 1}-02-14",
                DocumentType.TenK
            ).PeriodType = FactPeriodType.Instant;
        HalfYearlyCompany("HALF");
        Issuer("NONE");
        await Db.SaveChangesAsync();
    }

    private async Task Statement(
        string ticker,
        string statement,
        int? year = null,
        string period = null,
        string asOf = null
    )
    {
        using var captured = McpResultCapture.Begin();
        Record(
            await Statements().GetFinancialStatement(ticker, statement, year, period, asOf),
            captured.Get<FinancialStatementCapture>() is { } capture
                ? new
                {
                    capture.Period,
                    capture.Lines,
                    capture.Notes,
                }
                : null
        );
    }

    private async Task History(
        string ticker,
        string concept,
        string form = null,
        string from = null,
        int maxResults = 40,
        bool original = false,
        string period = null
    )
    {
        using var captured = McpResultCapture.Begin();
        Record(
            await Facts()
                .GetFinancialFact(ticker, concept, form, from, null, maxResults, original, period),
            captured.Get<FinancialFactHistoryCapture>() is { } capture
                ? new
                {
                    capture.Rows,
                    capture.TotalPeriods,
                    capture.Notes,
                }
                : null
        );
    }

    private void Record(string answer, object capture) =>
        _answers
            .Append(answer.ReplaceLineEndings("\n"))
            .Append('\n')
            .Append(JsonSerializer.Serialize(capture, Json))
            .Append("\n=====\n");
}
