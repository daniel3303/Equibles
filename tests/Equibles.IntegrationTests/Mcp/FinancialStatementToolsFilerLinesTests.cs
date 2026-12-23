using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Integrations.Sec.Models.Responses;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.HostedService;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// A digital-asset custodian's quarter ended 2026-09-30, seeded from the facts SEC Company Facts
/// served on 2026-12-07 and the income statement of its 10-Q: the statement tool lists the costs
/// the filer states on the statement's face, and a year-end correction re-labels the statement.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialStatementToolsFilerLinesTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Accession = "0001740604-26-000069";
    private static readonly DateOnly QuarterStart = new(2026, 7, 1);
    private static readonly DateOnly QuarterEnd = new(2026, 9, 30);
    private static readonly DateOnly Filed = new(2026, 11, 9);

    [Fact]
    public async Task GetFinancialStatement_ListsTheLinesTheFilerStatesOnTheStatementsFace()
    {
        await Seed();

        using var scope = McpResultCapture.Begin();
        var income = await Tool().GetFinancialStatement("BTGO", statement: "income");

        // GetFinancialFact reads no alias for a filer line, so its card row carries no drill.
        var captured = scope.Get<FinancialStatementCapture>().Lines;
        captured.Single(line => line.Label == "Staking fees").Concept.Should().BeNull();
        captured.Single(line => line.Label == "Revenue").Concept.Should().Be("revenue");
        income.Should().Contain("— FY2026 Q3:");
        income
            .Should()
            .Contain("| Digital assets sales cost | $2,715,832,000 |")
            .And.Contain("| Staking fees | $64,194,000 |")
            .And.Contain("| Stablecoin sponsor fees | $34,490,000 |")
            .And.Contain("| Compensation and benefits | $28,892,000 |")
            .And.Contain("| Depreciation and amortization | $2,761,000 |")
            .And.Contain("| Total Operating Expenses | $2,871,100,000 |");
        new[]
        {
            "| Revenue |",
            "| Digital assets sales cost |",
            "| Staking fees |",
            "| General & Administrative |",
            "| Total Operating Expenses |",
        }
            .Select(row => income.IndexOf(row, StringComparison.Ordinal))
            .Should()
            .BeInAscendingOrder()
            .And.NotContain(-1);
        // The filer's row repeats net income to the dollar, so it is not a second line.
        income.Should().NotContain("attributable to common stockholders");
    }

    [Fact]
    public async Task ForHistory_AddsTheFilersLinesOfItsNewestStatement()
    {
        var issuer = await Seed();
        var template = FinancialStatementConcepts.For(FinancialStatementType.IncomeStatement);

        var lines = await FilerStatementLineFacts.ForHistory(
            new ReportedFinancialStatementRepository(DbContext),
            issuer.Id,
            FinancialStatementType.IncomeStatement,
            template
        );

        lines
            .Where(FilerStatementLines.IsFilerLine)
            .Select(line => line.Label)
            .Should()
            .Contain(["Digital assets sales cost", "Staking fees", "Compensation and benefits"]);
        lines.Should().Contain(template);
    }

    [Fact]
    public async Task GetFinancialStatement_ReadAsOfADayBeforeTheFiling_NamesNoneOfItsLines()
    {
        await Seed();

        var income = await Tool()
            .GetFinancialStatement("BTGO", statement: "income", asOf: "2026-08-31");

        income.Should().NotContain("Digital assets sales cost");
    }

    [Fact]
    public async Task ParseWorker_SelectsAStatementLabelledBeforeItsIssuersYearEndWasCorrected()
    {
        var issuer = await Seed();
        var captured = new DocumentRepository(DbContext).GetByReportedStatementsStatus(
            XbrlCaptureStatus.Captured
        );
        var statements = new ReportedFinancialStatementRepository(DbContext).GetAll();

        (
            await ReportedStatementsParseWorker
                .LabelledBeforeYearEndChange(captured, statements)
                .ToListAsync()
        )
            .Should()
            .BeEmpty();

        issuer.FiscalYearEndMonthChangedAt = DateTime.UtcNow.AddMinutes(5);
        await DbContext.SaveChangesAsync();

        (
            await ReportedStatementsParseWorker
                .LabelledBeforeYearEndChange(captured, statements)
                .Select(document => document.AccessionNumber)
                .ToListAsync()
        )
            .Should()
            .Equal(Accession);
    }

    private FinancialStatementTools Tool() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            reportedStatementRepository: new ReportedFinancialStatementRepository(DbContext)
        );

    private async Task<EquityIssuer> Seed()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "BTGO",
            Name: "BitGo Holdings",
            Cik: "0001740604",
            FiscalYearEndMonth: 12,
            FiscalYearEndDay: 31
        );
        DbContext.Set<EquityIssuer>().Add(issuer);

        var response = JsonConvert.DeserializeObject<CompanyFactsResponse>(
            Asset("companyfacts-bitgo")
        );
        foreach (var (tag, concept) in response.Facts["us-gaap"])
        {
            var stored = Concept(FactTaxonomy.UsGaap, tag);
            DbContext.Set<FinancialConcept>().Add(stored);
            DbContext
                .Set<FinancialFact>()
                .AddRange(
                    concept
                        .Units.SelectMany(unit => unit.Value)
                        .Select(value =>
                            Fact(
                                issuer,
                                stored,
                                value.Start ?? value.End,
                                value.End,
                                value.Val,
                                value.Accn,
                                value.Filed
                            )
                        )
                );
        }
        // Company Facts never carries a concept of the filer's own taxonomy; this is the figure
        // the 10-Q's own XBRL tags.
        var stakingFees = Concept(FactTaxonomy.Custom, "btgo:CryptoAssetStakingFeesExpense");
        DbContext.Set<FinancialConcept>().Add(stakingFees);
        DbContext
            .Set<FinancialFact>()
            .Add(
                Fact(issuer, stakingFees, QuarterStart, QuarterEnd, 64_194_000m, Accession, Filed)
            );

        var content = new FileContent { Bytes = Encoding.UTF8.GetBytes("10-Q") };
        var file = new File
        {
            Name = "filing",
            Extension = "txt",
            ContentType = "text/plain",
            Size = content.Bytes.Length,
            FileContent = content,
        };
        content.FileId = file.Id;
        DbContext.Set<File>().Add(file);
        var report = new Document
        {
            EquityIssuerId = issuer.Id,
            Content = file,
            ContentId = file.Id,
            DocumentType = DocumentType.TenQ,
            AccessionNumber = Accession,
            ReportingDate = Filed,
            ReportingForDate = QuarterEnd,
            LineCount = 1,
            ReportedStatementsStatus = XbrlCaptureStatus.Captured,
        };
        DbContext.Set<Document>().Add(report);
        DbContext
            .Set<ReportedFinancialStatement>()
            .Add(
                new ReportedFinancialStatement
                {
                    EquityIssuerId = issuer.Id,
                    Document = report,
                    AccessionNumber = Accession,
                    Kind = ReportedStatementKind.Income,
                    RoleUri = "http://bitgo.com/role/ConsolidatedStatementsOfOperations",
                    FiscalYear = 2026,
                    FiscalPeriod = SecFiscalPeriod.Q3,
                    PrimaryPeriodEnd = QuarterEnd,
                    Form = DocumentType.TenQ,
                    FiledDate = Filed,
                    Payload = Asset("reported-income-statement-bitgo"),
                }
            );
        await DbContext.SaveChangesAsync();
        return issuer;
    }

    private static FinancialConcept Concept(FactTaxonomy taxonomy, string tag) =>
        new()
        {
            Id = Guid.NewGuid(),
            Taxonomy = taxonomy,
            Tag = tag,
            Label = tag,
        };

    private static FinancialFact Fact(
        EquityIssuer issuer,
        FinancialConcept concept,
        DateOnly start,
        DateOnly end,
        decimal value,
        string accession,
        DateOnly filed
    ) =>
        new()
        {
            EquityIssuerId = issuer.Id,
            FinancialConceptId = concept.Id,
            Unit = "USD",
            PeriodType = start == end ? FactPeriodType.Instant : FactPeriodType.Duration,
            PeriodStart = start,
            PeriodEnd = end,
            Value = value,
            FiscalYear = end.Year,
            FiscalPeriod = end.Month switch
            {
                3 => SecFiscalPeriod.Q1,
                6 => SecFiscalPeriod.Q2,
                9 => SecFiscalPeriod.Q3,
                _ => SecFiscalPeriod.FullYear,
            },
            Form = DocumentType.TenQ,
            FiledDate = filed,
            AccessionNumber = accession,
        };

    private static string Asset(string prefix) =>
        System.IO.File.ReadAllText(
            Directory
                .GetFiles(Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures"), prefix + "*")
                .Single()
        );
}
