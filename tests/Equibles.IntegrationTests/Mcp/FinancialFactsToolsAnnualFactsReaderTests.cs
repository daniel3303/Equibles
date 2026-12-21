using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Mcp;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Captures;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// GetFinancialFact reads the annual figures a host states (<see cref="IAnnualFinancialFactsReader"/>) in place of
/// the facts' annual rows: stated years replace and add, a year left out or an empty history is withheld, quarters
/// stay the facts'. Made-up issuer: revenue of 80M, 100M and 120M for 2023 to 2025, and 2025 quarters of 25M, 32M and
/// 35M, so the facts work out a fourth quarter of 28M.
/// </summary>
[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public class FinancialFactsToolsAnnualFactsReaderTests : ParadeDbMcpTestBase
{
    public FinancialFactsToolsAnnualFactsReaderTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private FinancialFactsTools Sut(IAnnualFinancialFactsReader reader = null) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>(),
            documentRepository: new DocumentRepository(DbContext),
            annualFactsReader: reader
        );

    private FinancialConcept AddConcept(string tag)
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

    private void AddFact(
        EquityIssuer stock,
        FinancialConcept concept,
        int year,
        SecFiscalPeriod period,
        DateOnly start,
        DateOnly end,
        decimal value,
        string unit = "USD"
    ) =>
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = concept.Id,
                    Unit = unit,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = start,
                    PeriodEnd = end,
                    Value = value,
                    FiscalYear = year,
                    FiscalPeriod = period,
                    Form =
                        period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
                    FiledDate = end.AddDays(40),
                    AccessionNumber = $"0000000001-{year % 100:00}-{(int)period:000}{end.Month:00}",
                }
            );

    private void AddYear(EquityIssuer stock, FinancialConcept concept, int year, decimal value) =>
        AddFact(
            stock,
            concept,
            year,
            SecFiscalPeriod.FullYear,
            new DateOnly(year, 1, 1),
            new DateOnly(year, 12, 31),
            value
        );

    private async Task<EquityIssuer> Seed()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "ACME",
            Name: "Acme Corp",
            Cik: "0000000001"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        var revenue = AddConcept("Revenues");
        AddYear(stock, revenue, 2023, 80_000_000m);
        AddYear(stock, revenue, 2024, 100_000_000m);
        AddYear(stock, revenue, 2025, 120_000_000m);
        AddFact(
            stock,
            revenue,
            2025,
            SecFiscalPeriod.Q1,
            new(2025, 1, 1),
            new(2025, 3, 31),
            25_000_000m
        );
        AddFact(
            stock,
            revenue,
            2025,
            SecFiscalPeriod.Q2,
            new(2025, 4, 1),
            new(2025, 6, 30),
            32_000_000m
        );
        AddFact(
            stock,
            revenue,
            2025,
            SecFiscalPeriod.Q3,
            new(2025, 7, 1),
            new(2025, 9, 30),
            35_000_000m
        );
        await DbContext.SaveChangesAsync();
        return stock;
    }

    [Fact]
    public async Task GetFinancialFact_NoReaderOrUnhandled_AnswersTheSame()
    {
        var stock = await Seed();
        var otherMetric = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.NetIncome,
            FakeAnnualFactsReader.Figure(2025, 1m)
        );

        var standalone = await Sut().GetFinancialFact("ACME", "revenue");

        (await Sut(new FakeAnnualFactsReader()).GetFinancialFact("ACME", "revenue"))
            .Should()
            .Be(standalone);
        (await Sut(otherMetric).GetFinancialFact("ACME", "revenue")).Should().Be(standalone);
        standalone.Should().Contain("$120,000,000").And.Contain("$28,000,000 (derived)");
    }

    [Fact]
    public async Task GetFinancialFact_StatedYears_ReplaceWithholdAndAdd_QuartersStayTheFacts()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m),
            FakeAnnualFactsReader.Figure(2024, 100_000_000m),
            FakeAnnualFactsReader.Figure(2022, 60_000_000m)
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "revenue");

        result.Should().Contain("$110,000,000").And.NotContain("$120,000,000");
        result.Should().Contain("$60,000,000", "a year the facts lack is added");
        result.Should().NotContain("$80,000,000", "2023 is withheld");
        result
            .Should()
            .Contain("$28,000,000 (derived)", "quarters are worked out from the facts first");
        var capture = scope.Get<FinancialFactHistoryCapture>();
        capture
            .Rows.Where(row => row.Period == SecFiscalPeriod.FullYear)
            .Select(row => (row.FiscalYear, row.Value))
            .Should()
            .Equal((2025, 110_000_000m), (2024, 100_000_000m), (2022, 60_000_000m));
        capture.TotalPeriods.Should().Be(7);
        reader.Reads.Should().Be(1);
    }

    [Fact]
    public async Task GetFinancialFact_EmptyHistory_WithholdsEveryYearAndKeepsTheQuarters()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(stock.Id, AnnualFactsMetric.Revenue);

        var all = await Sut(reader).GetFinancialFact("ACME", "revenue");
        var years = await Sut(reader).GetFinancialFact("ACME", "revenue", fiscalPeriod: "FY");

        all.Should().Contain("$25,000,000").And.Contain("$28,000,000 (derived)");
        all.Should().NotContain("$120,000,000").And.NotContain("$100,000,000");
        years.Should().StartWith("No 'revenue' data found for ACME with the given filters.");
        years.Should().Contain("Rows on record for 'revenue'").And.Contain("fiscal periods Q1");
    }

    [Fact]
    public async Task GetFinancialFact_Synonym_ReadsTheStatedFigures()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m)
        );

        var result = await Sut(reader).GetFinancialFact("ACME", "sales", fiscalPeriod: "FY");

        result.Should().Contain("$110,000,000").And.NotContain("$120,000,000");
    }

    [Fact]
    public async Task GetFinancialFact_AliasWithNoIngestedConcept_ShowsTheStatedFigures()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.DilutedEps,
            FakeAnnualFactsReader.Figure(2025, 2.5m, "USD/shares", FactSplitKind.PerShare)
        );

        var standalone = await Sut().GetFinancialFact("ACME", "eps-diluted");
        var result = await Sut(reader).GetFinancialFact("ACME", "eps-diluted");

        standalone.Should().StartWith("No 'eps-diluted' data has been ingested");
        result.Should().Contain("| 2025-01-01 | 2025-12-31 | 2025 | FY | $2.50 | USD/shares |");
    }

    [Fact]
    public async Task GetFinancialFact_DateLimits_ApplyToTheStatedYears()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m),
            FakeAnnualFactsReader.Figure(2024, 99_000_000m)
        );

        var result = await Sut(reader)
            .GetFinancialFact("ACME", "revenue", fromDate: "2024-01-01", toDate: "2024-12-31");

        result.Should().Contain("$99,000,000").And.NotContain("$110,000,000");
    }

    [Fact]
    public async Task GetFinancialFact_ResultCap_CountsTheStatedHistory()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m)
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "revenue", maxResults: 3);

        result.Should().Contain("_Showing first 3 of 5 results");
        var capture = scope.Get<FinancialFactHistoryCapture>();
        capture.Rows.Should().HaveCount(3);
        capture.TotalPeriods.Should().Be(5, "four quarters and the one stated year");
    }

    [Fact]
    public async Task GetFinancialFact_OriginallyReportedOrFormFiltered_KeepsTheFiledYears()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(stock.Id, AnnualFactsMetric.Revenue);

        (await Sut(reader).GetFinancialFact("ACME", "revenue", asOriginallyReported: true))
            .Should()
            .Contain("$120,000,000");
        (await Sut(reader).GetFinancialFact("ACME", "revenue", form: "10-K"))
            .Should()
            .Contain("$120,000,000");
        reader.Reads.Should().Be(0);
    }

    [Fact]
    public async Task GetFinancialFact_StatedPerShareFigure_IsRestatedAcrossALaterSplit()
    {
        var stock = await Seed();
        DbContext
            .Set<StockSplit>()
            .Add(
                new StockSplit
                {
                    EquityIssuerId = stock.Id,
                    EquityListingId = stock.Presentation.EquityListingId,
                    PriceSeriesTicker = stock.Presentation.Listing.Ticker,
                    EffectiveDate = new DateOnly(2026, 6, 1),
                    Numerator = 4m,
                    Denominator = 1m,
                }
            );
        await DbContext.SaveChangesAsync();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.DilutedEps,
            FakeAnnualFactsReader.Figure(2025, 8m, "USD/shares", FactSplitKind.PerShare)
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "eps-diluted");

        result.Should().Contain("| $2.00 | USD/shares |").And.Contain("split-adjusted");
        scope.Get<FinancialFactHistoryCapture>().Rows.Single().Value.Should().Be(2m);
    }

    [Fact]
    public async Task GetFinancialFact_FigureWithoutAFiling_LeavesItsCellsEmpty()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m)
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "revenue", fiscalPeriod: "FY");

        result
            .Should()
            .Contain(
                "| 2025-01-01 | 2025-12-31 | 2025 | FY | $110,000,000 | USD |  | 2026-02-15 |  |"
            );
        result.Should().NotContain("documentId");
        var row = scope.Get<FinancialFactHistoryCapture>().Rows.Single();
        row.Form.Should().BeNull();
        row.DocumentId.Should().BeNull();
    }

    [Fact]
    public async Task GetFinancialFact_FigureWithItsFiling_PointsAtTheDocument()
    {
        var stock = await Seed();
        var filing = FactDocumentSeed.Filing(stock, DocumentType.TenK, "Revenue 110 million");
        DbContext.Set<Document>().Add(filing);
        await DbContext.SaveChangesAsync();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.Revenue,
            FakeAnnualFactsReader.Figure(2025, 110_000_000m) with
            {
                Form = DocumentType.TenK,
                AccessionNumber = "0000000001-26-000009",
                DocumentId = filing.Id,
            }
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "revenue", fiscalPeriod: "FY");

        result.Should().Contain($"| 10-K | 2026-02-15 | 0000000001-26-000009 | {filing.Id} |");
        scope.Get<FinancialFactHistoryCapture>().Rows.Single().DocumentId.Should().Be(filing.Id);
    }

    [Fact]
    public async Task GetFinancialFact_SignCorrectedNetIncome_CarriesTheSignNote()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.NetIncome,
            FakeAnnualFactsReader.Figure(2025, -7_000_000m) with
            {
                Flags = AnnualFactFlags.SignCorrected,
            }
        );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialFact("ACME", "net-income");

        result.Should().Contain("7,000,000");
        scope
            .Get<FinancialFactHistoryCapture>()
            .Notes.Should()
            .Contain("Net income takes the sign the filing's own totals prove.");
    }
}
