using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.FinancialFacts.Mcp.Captures;

// What GetFinancialFact printed: one concept's rows newest first, how many periods matched before maxResults cut them,
// and the notes under the table. TotalPeriods counts the noted periods too.
public sealed record FinancialFactHistoryCapture(
    EquityIssuer Stock,
    string Concept,
    bool AsOriginallyReported,
    IReadOnlyList<FinancialFactCaptureRow> Rows,
    int TotalPeriods,
    IReadOnlyList<string> Notes
)
{
    // The printed rows a host holds outside its facts (FinancialFactCaptureRow.Noted), newest first. They stand apart
    // because Rows is a series: a reader that works a change or a total out of it must not find them there.
    public IReadOnlyList<FinancialFactCaptureRow> NotedRows { get; init; } = [];
}
