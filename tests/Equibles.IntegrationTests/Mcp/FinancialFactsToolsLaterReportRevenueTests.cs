using System.Text.Json;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// A company sells a business after its 2023 report (revenue 120M under <c>Revenues</c>, quarters of 25M,
/// 30M and 35M); its 2024 report presents 2023 under the contract tag at 70M and stamps it into fiscal
/// 2024. The series and the comparison show 70M, and every other reading keeps the filed figure.
/// </summary>
[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public class FinancialFactsToolsLaterReportRevenueTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Contract = "RevenueFromContractWithCustomerExcludingAssessedTax";
    private const string LaterReport = "0000999077-25-000001";
    private const string Restated = "| 2023-01-01 | 2023-12-31 | 2023 | FY | $70,000,000 |";
    private const string AsFiled = "| 2023-01-01 | 2023-12-31 | 2023 | FY | $120,000,000 |";

    [Fact]
    public async Task GetFinancialFact_ShowsTheRestatedYearAndLeavesTheQuartersOnTheirOwnReports()
    {
        await Seed(withStatement: true);

        var result = await Sut().GetFinancialFact("SOLD", "revenue");

        result.Should().Contain(Restated).And.NotContain(AsFiled);
        result
            .Should()
            .Contain("| 2023-10-01 | 2023-12-31 | 2023 | Q4 | $30,000,000 (derived) | USD |");
        result.Should().Contain("| 2024-01-01 | 2024-12-31 | 2024 | FY | $80,000,000 |");
    }

    [Fact]
    public async Task GetFinancialFact_OriginallyReportedOrFormFiltered_ShowsTheFiledYear()
    {
        await Seed(withStatement: true);

        var original = await Sut().GetFinancialFact("SOLD", "revenue", asOriginallyReported: true);
        var filtered = await Sut().GetFinancialFact("SOLD", "revenue", form: "10-K");

        original.Should().Contain(AsFiled).And.NotContain("$70,000,000");
        filtered.Should().Contain(AsFiled);
    }

    [Fact]
    public async Task GetFinancialFact_NoStoredStatement_ShowsTheFiledYear()
    {
        await Seed(withStatement: false);

        (await Sut().GetFinancialFact("SOLD", "revenue"))
            .Should()
            .Contain(AsFiled)
            .And.NotContain(Restated);
    }

    // The next year's quarterly reports restate the 2023 quarters to the filed nine months of 70M, so the
    // year of 100M leaves 30M. The next annual report presents 2023 at 90M under the contract tag.
    [Theory]
    [InlineData(false, "$100,000,000")]
    [InlineData(true, "$90,000,000")]
    public async Task GetFinancialFact_ALaterReportReplacesTheYearOfAConfirmedQuarter_DropsTheQuarter(
        bool withStatement,
        string year
    )
    {
        var issuer = AddIssuer();
        var revenues = Concept("Revenues");
        var contract = Concept(Contract);
        (decimal Value, SecFiscalPeriod Period, string Start, string End, string Filed)[] rows =
        [
            (25m, SecFiscalPeriod.Q1, "2023-01-01", "2023-03-31", "2023-05-10"),
            (20m, SecFiscalPeriod.Q2, "2023-04-01", "2023-06-30", "2023-08-09"),
            (30m, SecFiscalPeriod.Q3, "2023-07-01", "2023-09-30", "2023-11-08"),
            (70m, SecFiscalPeriod.Q3, "2023-01-01", "2023-09-30", "2023-11-08"),
            (100m, SecFiscalPeriod.FullYear, "2023-01-01", "2023-12-31", "2024-02-14"),
            (20m, SecFiscalPeriod.Q1, "2023-01-01", "2023-03-31", "2024-05-10"),
            (20m, SecFiscalPeriod.Q2, "2023-04-01", "2023-06-30", "2024-08-09"),
            (30m, SecFiscalPeriod.Q3, "2023-07-01", "2023-09-30", "2024-11-08"),
            (70m, SecFiscalPeriod.Q3, "2023-01-01", "2023-09-30", "2024-11-08"),
        ];
        foreach (var row in rows)
            Add(issuer, revenues, row.Value, row.Period, 2023, row.Start, row.End, row.Filed);
        Add(issuer, contract, 80m, SecFiscalPeriod.FullYear, 2024, "2024-01-01", "2024-12-31");
        Add(issuer, contract, 90m, SecFiscalPeriod.FullYear, 2024, "2023-01-01", "2023-12-31");
        if (withStatement)
            AddStatement(issuer, 90m);
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetFinancialFact("SOLD", "revenue");

        result.Should().Contain($"| 2023-01-01 | 2023-12-31 | 2023 | FY | {year} |");
        result.Should().Contain("| 2023 | Q3 | $30,000,000 |");
        if (withStatement)
            result.Should().NotContain("| 2023 | Q4 |");
        else
            result.Should().Contain("| 2023 | Q4 | $30,000,000 (derived) | USD |");
    }

    // A bank's 2023 report totals 100M, the sum of its two lines, and its quarters state the lines alone at 25M each.
    // Where the next annual report presents 2023 at 90M, no reader may keep the fourth taken from the 100M. Stated under
    // the tag alone, the 90M can be a part of revenue and replaces nothing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALaterReportPresentsTheYearOfABanksSumsAtAnotherFigure_EveryReaderDropsItsFourth(
        bool withStatement
    )
    {
        var issuer = AddIssuer();
        var revenues = Concept("Revenues");
        var contract = Concept(Contract);
        var interest = Concept("InterestIncomeExpenseNet");
        var other = Concept("NoninterestIncome");
        (
            SecFiscalPeriod Period,
            string Start,
            string End,
            decimal Interest,
            decimal Other
        )[] rows =
        [
            (SecFiscalPeriod.Q1, "2023-01-01", "2023-03-31", 15m, 10m),
            (SecFiscalPeriod.Q2, "2023-04-01", "2023-06-30", 15m, 10m),
            (SecFiscalPeriod.Q3, "2023-07-01", "2023-09-30", 15m, 10m),
            (SecFiscalPeriod.FullYear, "2023-01-01", "2023-12-31", 60m, 40m),
        ];
        foreach (var row in rows)
        {
            Add(issuer, interest, row.Interest, row.Period, 2023, row.Start, row.End);
            Add(issuer, other, row.Other, row.Period, 2023, row.Start, row.End);
        }
        Add(issuer, revenues, 100m, SecFiscalPeriod.FullYear, 2023, "2023-01-01", "2023-12-31");
        await DbContext.SaveChangesAsync();
        (await Sut().GetFinancialFact("SOLD", "revenue"))
            .Should()
            .Contain("| 2023 | Q1 | $25,000,000 |")
            .And.Contain("| 2023 | Q4 | $25,000,000 (derived) |");

        Add(issuer, contract, 80m, SecFiscalPeriod.FullYear, 2024, "2024-01-01", "2024-12-31");
        Add(issuer, contract, 90m, SecFiscalPeriod.FullYear, 2024, "2023-01-01", "2023-12-31");
        if (withStatement)
            AddStatement(issuer, 90m);
        await DbContext.SaveChangesAsync();

        var history = await Sut().GetFinancialFact("SOLD", "revenue");
        var statement = await Statements().GetFinancialStatement("SOLD", "income", 2023, "Q4");
        if (withStatement)
        {
            history.Should().Contain("| 2023 | FY | $90,000,000 |").And.NotContain("| 2023 | Q4 |");
            statement.Should().NotContain("| Revenue |");
        }
        else
        {
            history
                .Should()
                .Contain("| 2023 | FY | $100,000,000 |")
                .And.Contain("| 2023 | Q4 | $25,000,000 (derived) |");
            statement.Should().Contain("| Revenue | $25,000,000 |");
        }
    }

    [Fact]
    public async Task CompareFinancialFact_ShowsTheFigureTheSeriesShows()
    {
        await Seed(withStatement: true);

        var fiscal = await Sut().CompareFinancialFact(["SOLD"], "revenue", 2023, "FY");
        var calendar = await Sut()
            .CompareFinancialFact(["SOLD"], "revenue", 2023, "FY", basis: "calendar");
        var quarter = await Sut().CompareFinancialFact(["SOLD"], "revenue", 2023, "Q1");

        fiscal.Should().Contain("$70,000,000").And.NotContain("$120,000,000");
        calendar.Should().Contain("$70,000,000").And.NotContain("$120,000,000");
        quarter.Should().Contain("$25,000,000");
    }

    // A host with annual figures of its own keeps its answer, also for a company it states none for.
    [Fact]
    public async Task GetFinancialFactAndCompare_AHostStatesAnnualFigures_AreLeftToTheHost()
    {
        await Seed(withStatement: true);
        var host = new FakeAnnualFactsReader();

        (await Sut(host).GetFinancialFact("SOLD", "revenue")).Should().Contain(AsFiled);
        (await Sut(host).CompareFinancialFact(["SOLD"], "revenue", 2023, "FY"))
            .Should()
            .Contain("$120,000,000");
    }

    private FinancialFactsTools Sut(IAnnualFinancialFactsReader host = null) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            annualFactsReader: host,
            reportedStatementRepository: new ReportedFinancialStatementRepository(DbContext)
        );

    private FinancialStatementTools Statements() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            new DocumentRepository(DbContext),
            reportedStatementRepository: new ReportedFinancialStatementRepository(DbContext)
        );

    private EquityIssuer AddIssuer()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "SOLD",
            Name: "Sold A Business",
            Cik: "0000999077"
        );
        DbContext.Set<EquityIssuer>().Add(issuer);
        return issuer;
    }

    private async Task Seed(bool withStatement)
    {
        var issuer = AddIssuer();
        var revenues = Concept("Revenues");
        var contract = Concept(Contract);
        Add(issuer, revenues, 25m, SecFiscalPeriod.Q1, 2023, "2023-01-01", "2023-03-31");
        Add(issuer, revenues, 30m, SecFiscalPeriod.Q2, 2023, "2023-04-01", "2023-06-30");
        Add(issuer, revenues, 35m, SecFiscalPeriod.Q3, 2023, "2023-07-01", "2023-09-30");
        Add(issuer, revenues, 120m, SecFiscalPeriod.FullYear, 2023, "2023-01-01", "2023-12-31");
        Add(issuer, contract, 80m, SecFiscalPeriod.FullYear, 2024, "2024-01-01", "2024-12-31");
        Add(issuer, contract, 70m, SecFiscalPeriod.FullYear, 2024, "2023-01-01", "2023-12-31");
        if (withStatement)
            AddStatement(issuer);
        await DbContext.SaveChangesAsync();
    }

    private void AddStatement(EquityIssuer issuer, decimal prior = 70m)
    {
        var filed = new DateOnly(2025, 2, 14);
        DbContext
            .Set<ReportedFinancialStatement>()
            .Add(
                new ReportedFinancialStatement
                {
                    EquityIssuerId = issuer.Id,
                    Document = new Document
                    {
                        Issuer = issuer,
                        Content = new File
                        {
                            Name = "report",
                            Extension = "txt",
                            ContentType = "text/plain",
                            Size = 1,
                            FileContent = new FileContent { Bytes = [1] },
                        },
                        DocumentType = DocumentType.TenK,
                        ReportingDate = filed,
                        ReportingForDate = new DateOnly(2024, 12, 31),
                        AccessionNumber = LaterReport,
                        LineCount = 1,
                    },
                    AccessionNumber = LaterReport,
                    Kind = ReportedStatementKind.Income,
                    RoleUri = "http://example.com/role/Operations",
                    FiscalYear = 2024,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    PrimaryPeriodEnd = new DateOnly(2024, 12, 31),
                    Form = DocumentType.TenK,
                    FiledDate = filed,
                    Scale = 1_000_000,
                    Payload = JsonSerializer.Serialize(
                        new ReportedStatementPayload
                        {
                            Columns = [Column(2024), Column(2023)],
                            Rows = [Row(Contract, 80m, prior), Row("CostOfRevenue", 50m, 45m)],
                        }
                    ),
                }
            );
    }

    private static ReportedStatementColumn Column(int year) =>
        new()
        {
            PeriodEnd = new DateOnly(year, 12, 31),
            Duration = "12 Months Ended",
            Currency = "USD",
            Scale = 1_000_000,
        };

    private static ReportedStatementRow Row(string concept, params decimal?[] values) =>
        new()
        {
            Taxonomy = "us-gaap",
            Concept = concept,
            Values = [.. values],
        };

    private FinancialConcept Concept(string tag)
    {
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(concept);
        return concept;
    }

    private void Add(
        EquityIssuer issuer,
        FinancialConcept concept,
        decimal millions,
        SecFiscalPeriod period,
        int fiscalYear,
        string start,
        string end,
        string filed = null
    )
    {
        var isYear = period == SecFiscalPeriod.FullYear;
        var periodEnd = DateOnly.Parse(end);
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = issuer.Id,
                    FinancialConceptId = concept.Id,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = DateOnly.Parse(start),
                    PeriodEnd = periodEnd,
                    Value = millions * 1_000_000m,
                    FiscalYear = fiscalYear,
                    FiscalPeriod = period,
                    Form = isYear ? DocumentType.TenK : DocumentType.TenQ,
                    FiledDate =
                        filed != null ? DateOnly.Parse(filed)
                        : isYear ? new DateOnly(fiscalYear + 1, 2, 14)
                        : periodEnd.AddDays(40),
                    AccessionNumber =
                        filed != null ? $"filed-{filed}"
                        : isYear ? $"0000999077-{fiscalYear - 1999}-000001"
                        : $"0000999077-{fiscalYear - 2000}-{period}",
                }
            );
    }
}
