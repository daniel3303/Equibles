using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.ReportedStatements;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService.Services;

namespace Equibles.UnitTests.Sec;

public class ReportedStatementsParseServiceBuildTests
{
    [Fact]
    public void Build_ReadsTheKindFromTheLongTitleWhereTheShortOneNamesNone()
    {
        var statement = ReportedStatementsParseService.Build(
            new Document { DocumentType = DocumentType.TenK },
            new FilingSummaryReport
            {
                ShortName = "Consolidated Results",
                LongName = "0000004 - Statement - Consolidated Statements of Operations",
                Role = "http://www.example.com/role/ConsolidatedResults",
            },
            new RFileStatement
            {
                Payload = new ReportedStatementPayload
                {
                    Rows =
                    [
                        new ReportedStatementRow { Taxonomy = "us-gaap", Concept = "Revenues" },
                        new ReportedStatementRow
                        {
                            Taxonomy = "us-gaap",
                            Concept = "NetIncomeLoss",
                        },
                    ],
                },
            },
            2025,
            SecFiscalPeriod.FullYear
        );

        statement.Kind.Should().Be(ReportedStatementKind.Income);
    }
}
