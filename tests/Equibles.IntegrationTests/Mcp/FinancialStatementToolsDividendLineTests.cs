using System.Text;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Media.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Newtonsoft.Json;
using Xunit;
using File = Equibles.Media.Data.Models.File;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// The dividend lines of a cash flow statement, on the figures and the printed rows of three annual reports: one that
/// states what it paid beside the dividends its equity statement declares, one that tags a part of its total as the
/// parent's, and one that prints the equity concept itself.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialStatementToolsDividendLineTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    private const string Declared = "DividendsPaid";
    private const string PaidToParent =
        "DividendsPaidToEquityHoldersOfParentClassifiedAsFinancingActivities";
    private const string PaidInTotal = "DividendsPaidClassifiedAsFinancingActivities";
    private const string PaidToMinorities =
        "DividendsPaidToNoncontrollingInterestsClassifiedAsFinancingActivities";
    private const string Operating = "CashFlowsFromUsedInOperatingActivities";
    private const string Financing = "CashFlowsFromUsedInFinancingActivities";

    // Petrobras' 20-F filed 2026-04-09, in USD millions.
    [Theory]
    [InlineData(2023, "$19,670,000,000", "$49,000,000", "11,903,000,000")]
    [InlineData(2024, "$18,327,000,000", "$77,000,000", "11,656,000,000")]
    [InlineData(2025, "$8,114,000,000", "$40,000,000", "6,060,000,000")]
    public async Task GetFinancialStatement_DeclaredBesidePaid_ShowsOneLineOfWhatWasPaid(
        int year,
        string paid,
        string toMinorities,
        string declared
    )
    {
        await Seed(
            "PBR",
            DocumentType.TwentyF,
            "0001292814-26-002168",
            new DateOnly(2026, 4, 9),
            1_000_000m,
            [2025, 2024, 2023],
            [
                (
                    Operating,
                    "Net cash provided by operating activities",
                    [36_047m, 37_984m, 43_212m]
                ),
                (
                    PaidToParent,
                    "Dividends paid to Shareholders of Petrobras",
                    [-8_114m, -18_327m, -19_670m]
                ),
                (
                    PaidToMinorities,
                    "Dividends paid to non-controlling interests",
                    [-40m, -77m, -49m]
                ),
                (
                    Financing,
                    "Net cash used in financing activities",
                    [-17_406m, -33_088m, -30_700m]
                ),
            ],
            [(Declared, [6_060m, 11_656m, 11_903m])]
        );

        var statement = await Tool()
            .GetFinancialStatement("PBR", statement: "cashflow", year: year, period: "FY");

        statement.Should().Contain($"| Dividends Paid | {paid} |");
        statement
            .Should()
            .Contain($"| Dividends paid to non-controlling interests | {toMinorities} |");
        statement.Should().NotContain(declared).And.NotContain("Shareholders of Petrobras");
    }

    // Equinor's 20-F filed 2026-03-19, in USD millions: it tags a part of the dividends it prints as the parent's.
    [Fact]
    public async Task GetFinancialStatement_PartTaggedAsTheParents_ShowsThePrintedTotal()
    {
        await Seed(
            "EQNR",
            DocumentType.TwentyF,
            "0001140625-26-000013",
            new DateOnly(2026, 3, 19),
            1_000_000m,
            [2025, 2024],
            [
                (Operating, "Cash flows provided by operating activities", [19_971m, 19_465m]),
                (PaidInTotal, "Dividends paid", [-4_791m, -8_578m]),
                (
                    Financing,
                    "Cash flows provided by/(used in) financing activities",
                    [-11_526m, -17_741m]
                ),
            ],
            [(Declared, [3_787m, 7_802m]), (PaidToParent, [269m, 152m])]
        );

        var statement = await Tool().GetFinancialStatement("EQNR", statement: "cashflow");

        statement.Should().Contain("| Dividends Paid | $4,791,000,000 |");
        statement.Should().NotContain("$269,000,000").And.NotContain("$3,787,000,000");
    }

    // Vox Royalty's 40-F filed 2026-03-30, in USD thousands.
    [Fact]
    public async Task GetFinancialStatement_EquityConceptPrintedAsACashFlow_KeepsTheFilersOwnLine()
    {
        await Seed(
            "VOXR",
            DocumentType.FortyF,
            "0001654954-26-002978",
            new DateOnly(2026, 3, 30),
            1_000m,
            [2025, 2024],
            [
                (Operating, "Net cash flows from operating activities", [10_737m, 5_459m]),
                (Declared, "Dividends paid", [-2_707m, -2_272m]),
                (
                    Financing,
                    "Net cash flows from (used in) financing activities",
                    [62_430m, -2_867m]
                ),
            ],
            [],
            asPrinted: true
        );

        var statement = await Tool().GetFinancialStatement("VOXR", statement: "cashflow");

        statement.Should().Contain("| Dividends paid | -$2,707,000 |");
        statement.Should().NotContain("| Dividends Paid |");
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

    // The rows a report prints, with the facts it tags for them, and the facts it tags only elsewhere. A printed
    // outflow is negative; its fact is the positive payment unless the filer tagged it as printed.
    private async Task Seed(
        string ticker,
        DocumentType form,
        string accession,
        DateOnly filed,
        decimal scale,
        int[] years,
        (string Tag, string Label, decimal[] Values)[] printed,
        (string Tag, decimal[] Values)[] elsewhere,
        bool asPrinted = false
    )
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: ticker,
            FiscalYearEndMonth: 12,
            FiscalYearEndDay: 31
        );
        DbContext.Set<EquityIssuer>().Add(issuer);
        var content = new FileContent { Bytes = Encoding.UTF8.GetBytes("annual report") };
        var report = new Document
        {
            Issuer = issuer,
            Content = new File
            {
                Name = "filing",
                Extension = "txt",
                ContentType = "text/plain",
                Size = content.Bytes.Length,
                FileContent = content,
            },
            DocumentType = form,
            AccessionNumber = accession,
            ReportingDate = filed,
            ReportingForDate = new DateOnly(years[0], 12, 31),
            LineCount = 1,
        };
        DbContext.Set<Document>().Add(report);
        foreach (var year in years)
        {
            // Each year's own report prints the same rows, so a reader of an earlier year finds its statement too.
            DbContext
                .Set<ReportedFinancialStatement>()
                .Add(
                    new ReportedFinancialStatement
                    {
                        EquityIssuerId = issuer.Id,
                        Document = report,
                        AccessionNumber = accession,
                        Kind = ReportedStatementKind.CashFlow,
                        RoleUri = $"http://example.com/role/CashFlows{year}",
                        FiscalYear = year,
                        FiscalPeriod = SecFiscalPeriod.FullYear,
                        PrimaryPeriodEnd = new DateOnly(year, 12, 31),
                        Form = form,
                        FiledDate = filed,
                        Currency = "USD",
                        Scale = (long)scale,
                        Payload = Payload(scale, years, printed),
                    }
                );
        }
        foreach (
            var (tag, values, signed) in printed
                .Select(row => (row.Tag, row.Values, Signed: asPrinted || row.Tag == Financing))
                .Concat(elsewhere.Select(row => (row.Tag, row.Values, Signed: true)))
        )
        {
            var concept = new FinancialConcept
            {
                Id = Guid.NewGuid(),
                Taxonomy = FactTaxonomy.IfrsFull,
                Tag = tag,
                Label = tag,
            };
            DbContext.Set<FinancialConcept>().Add(concept);
            for (var index = 0; index < years.Length; index++)
            {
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
                            PeriodStart = new DateOnly(years[index], 1, 1),
                            PeriodEnd = new DateOnly(years[index], 12, 31),
                            Value = (signed ? values[index] : Math.Abs(values[index])) * scale,
                            FiscalYear = years[index],
                            FiscalPeriod = SecFiscalPeriod.FullYear,
                            Form = form,
                            FiledDate = filed,
                            AccessionNumber = accession,
                            DimensionsKey = "",
                        }
                    );
            }
        }
        await DbContext.SaveChangesAsync();
    }

    private static string Payload(
        decimal scale,
        int[] years,
        (string Tag, string Label, decimal[] Values)[] printed
    ) =>
        JsonConvert.SerializeObject(
            new ReportedStatementPayload
            {
                Columns =
                [
                    .. years.Select(year => new ReportedStatementColumn
                    {
                        Label = $"Dec. 31, {year}",
                        PeriodEnd = new DateOnly(year, 12, 31),
                        Duration = "12 Months Ended",
                        Currency = "USD",
                        Scale = (long)scale,
                        PerShareScale = 1,
                    }),
                ],
                Rows =
                [
                    .. printed.Select(row => new ReportedStatementRow
                    {
                        Label = row.Label,
                        Taxonomy = "ifrs-full",
                        Concept = row.Tag,
                        Values = [.. row.Values.Select(value => (decimal?)value)],
                    }),
                ],
            }
        );
}
