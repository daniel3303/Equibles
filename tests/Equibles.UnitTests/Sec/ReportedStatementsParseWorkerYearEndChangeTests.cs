using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.HostedService;

namespace Equibles.UnitTests.Sec;

public class ReportedStatementsParseWorkerYearEndChangeTests
{
    private static readonly DateTime Changed = new(2026, 12, 8, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void LabelledBeforeYearEndChange_SelectsOnlyStatementsLabelledUnderTheOldYearEnd()
    {
        var corrected = new EquityIssuer { FiscalYearEndMonthChangedAt = Changed };
        var stale = Captured(corrected);
        var parsedSince = Captured(corrected);
        var withoutStatements = Captured(corrected);
        var outOfAttempts = Captured(corrected);
        outOfAttempts.ReportedStatementsParseAttempts = Document.MaxReportedStatementsParseAttempts;
        var unchanged = Captured(new EquityIssuer());

        var selected = ReportedStatementsParseWorker
            .LabelledBeforeYearEndChange(
                new[]
                {
                    stale,
                    parsedSince,
                    withoutStatements,
                    outOfAttempts,
                    unchanged,
                }.AsQueryable(),
                new[]
                {
                    Statement(stale, Changed.AddDays(-30)),
                    Statement(parsedSince, Changed.AddHours(2)),
                    Statement(outOfAttempts, Changed.AddDays(-30)),
                    Statement(unchanged, Changed.AddDays(-30)),
                }.AsQueryable()
            )
            .ToList();

        selected.Should().Equal(stale);
    }

    private static Document Captured(EquityIssuer issuer) =>
        new() { Id = Guid.NewGuid(), Issuer = issuer };

    private static ReportedFinancialStatement Statement(Document document, DateTime created) =>
        new() { DocumentId = document.Id, CreationTime = created };
}
