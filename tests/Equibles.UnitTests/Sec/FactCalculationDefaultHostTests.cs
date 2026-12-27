using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Captures;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A host that describes no calculation reads what it read before one could: the fixture holds the answers, rows
/// and card notes recorded before <c>IFactCalculationReader</c> existed.
/// </summary>
public sealed class FactCalculationDefaultHostTests : FactCalculationTestBase
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly StringBuilder _answers = new();

    [Fact]
    public async Task Tools_NoCalculationDescribed_AnswerAsRecorded()
    {
        var quarterly = QuarterlyCompany("ACME", "2024 FullYear", "2023 Q1");
        HalfYearlyCompany("HALF", halfMark: Mark, yearMark: Mark);
        await Db.SaveChangesAsync();

        foreach (var original in new[] { false, true })
            await History("ACME", asOriginallyReported: original);
        await History("HALF");
        foreach (var period in new[] { "FY", "Q1", "Q3", "Q4" })
            await Statement("ACME", period);
        foreach (var period in new[] { "FY", "H2" })
            await Statement("HALF", period);
        await Comparison();

        var annual = new AnnualHost(
            quarterly.Id,
            Year(2024, 54m) with
            {
                InOwnReport = Year(2024, 55m, DocumentType.TenK),
            }
        );
        await History("ACME", annual);
        await Statement("ACME", "FY", annual);
        await Comparison(annual);

        var fourth = HostFact(quarterly, SecFiscalPeriod.Q4, 15m, null);
        var netIncome = new NetIncomeHost(
            new NetIncomeReading(
                [
                    HostFact(quarterly, SecFiscalPeriod.FullYear, 55m, DocumentType.TenK),
                    HostFact(quarterly, SecFiscalPeriod.Q3, 14m, DocumentType.TenQ),
                    fourth,
                ],
                HostConcepts,
                new HashSet<FinancialFact> { fourth }
            )
        );
        await History("ACME", netIncome: netIncome);
        await Comparison(netIncome: netIncome);

        _answers
            .ToString()
            .Should()
            .Be(
                (
                    await File.ReadAllTextAsync(
                        Path.Combine(
                            AppContext.BaseDirectory,
                            "Sec/Fixtures/financial-tools-without-a-calculation.txt"
                        )
                    )
                ).ReplaceLineEndings("\n")
            );
    }

    private async Task History(
        string ticker,
        IAnnualFinancialFactsReader annual = null,
        INetIncomeFactsReader netIncome = null,
        bool asOriginallyReported = false
    )
    {
        using var captured = McpResultCapture.Begin();
        var answer = await Facts(annual, netIncome)
            .GetFinancialFact(ticker, "net-income", asOriginallyReported: asOriginallyReported);
        var capture = captured.Get<FinancialFactHistoryCapture>();
        Record(answer, capture.Rows, capture.Notes);
    }

    private async Task Statement(
        string ticker,
        string period,
        IAnnualFinancialFactsReader annual = null
    )
    {
        using var captured = McpResultCapture.Begin();
        var answer = await Statements(annual).GetFinancialStatement(ticker, "income", 2024, period);
        var capture = captured.Get<FinancialStatementCapture>();
        Record(answer, capture.Lines, capture.Notes);
    }

    private async Task Comparison(
        IAnnualFinancialFactsReader annual = null,
        INetIncomeFactsReader netIncome = null
    )
    {
        using var captured = McpResultCapture.Begin();
        var answer = await Facts(annual, netIncome)
            .CompareFinancialFact(["ACME", "HALF", "NONE"], "net-income", 2024);
        var capture = captured.Get<FinancialFactComparisonCapture>();
        Record(answer, capture.Rows, capture.Notes);
    }

    private void Record<TRow>(
        string answer,
        IReadOnlyList<TRow> rows,
        IReadOnlyList<string> notes
    ) =>
        _answers
            .Append(answer.ReplaceLineEndings("\n"))
            .Append('\n')
            .Append(JsonSerializer.Serialize(rows, Json))
            .Append('\n')
            .Append(JsonSerializer.Serialize(notes, Json))
            .Append("\n=====\n");
}
