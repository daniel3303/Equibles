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
/// GetFinancialStatement shows the fiscal-year revenue, net income and diluted EPS lines a host states
/// (<see cref="IAnnualFinancialFactsReader"/>): a stated line replaces the fact, a withheld one is left out like an
/// unreported line, and a statement left with no line falls back as an empty one does. Made-up issuer: 2025 revenue
/// 120M, cost of revenue 60M, net income 20M, diluted EPS 2.00 and operating cash flow 30M; a third quarter with
/// revenue 35M.
/// </summary>
[Collection(ParadeDbCollection.Name)]
[Trait("Category", "Postgres")]
public class FinancialStatementToolsAnnualFactsReaderTests : ParadeDbMcpTestBase
{
    public FinancialStatementToolsAnnualFactsReaderTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private FinancialStatementTools Sut(IAnnualFinancialFactsReader reader = null) =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>(),
            new DocumentRepository(DbContext),
            annualFactsReader: reader
        );

    private readonly Dictionary<string, FinancialConcept> _concepts = [];

    private FinancialConcept Concept(string tag)
    {
        if (_concepts.TryGetValue(tag, out var known))
            return known;
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(concept);
        return _concepts[tag] = concept;
    }

    private void AddFact(
        EquityIssuer stock,
        string tag,
        SecFiscalPeriod period,
        decimal value,
        string unit = "USD"
    )
    {
        var (start, end) =
            period == SecFiscalPeriod.Q3
                ? (new DateOnly(2025, 7, 1), new DateOnly(2025, 9, 30))
                : (new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31));
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = Concept(tag).Id,
                    Unit = unit,
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = start,
                    PeriodEnd = end,
                    Value = value,
                    FiscalYear = 2025,
                    FiscalPeriod = period,
                    Form =
                        period == SecFiscalPeriod.FullYear ? DocumentType.TenK : DocumentType.TenQ,
                    FiledDate = end.AddDays(40),
                    AccessionNumber = $"{stock.Id:N}"[..10] + $"-25-{(int)period:000}",
                }
            );
    }

    private EquityIssuer AddStock(string ticker)
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: $"{ticker} Inc.",
            Cik: "0000000001"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        return stock;
    }

    private async Task<EquityIssuer> Seed()
    {
        var stock = AddStock("ACME");
        AddFact(stock, "Revenues", SecFiscalPeriod.FullYear, 120_000_000m);
        AddFact(stock, "CostOfRevenue", SecFiscalPeriod.FullYear, 60_000_000m);
        AddFact(stock, "NetIncomeLoss", SecFiscalPeriod.FullYear, 20_000_000m);
        AddFact(stock, "EarningsPerShareDiluted", SecFiscalPeriod.FullYear, 2m, "USD/shares");
        AddFact(
            stock,
            "NetCashProvidedByUsedInOperatingActivities",
            SecFiscalPeriod.FullYear,
            30_000_000m
        );
        AddFact(stock, "Revenues", SecFiscalPeriod.Q3, 35_000_000m);
        await DbContext.SaveChangesAsync();
        return stock;
    }

    [Fact]
    public async Task GetFinancialStatement_NoReaderOrUnhandled_AnswersTheSame()
    {
        var stock = await Seed();
        var otherIssuer = new FakeAnnualFactsReader().States(
            Guid.NewGuid(),
            AnnualFactsMetric.Revenue
        );

        var standalone = await Sut().GetFinancialStatement("ACME", "income", 2025, "FY");

        (await Sut(otherIssuer).GetFinancialStatement("ACME", "income", 2025, "FY"))
            .Should()
            .Be(standalone);
        (
            await Sut(new FakeAnnualFactsReader())
                .GetFinancialStatement("ACME", "cashflow", 2025, "FY")
        )
            .Should()
            .Be(await Sut().GetFinancialStatement("ACME", "cashflow", 2025, "FY"));
        standalone.Should().Contain("| Revenue | $120,000,000 |").And.Contain(stock.Name);
    }

    [Fact]
    public async Task GetFinancialStatement_StatedAndWithheldLines_ReplaceAndLeaveOut()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader()
            .States(
                stock.Id,
                AnnualFactsMetric.Revenue,
                FakeAnnualFactsReader.Figure(2025, 110_000_000m)
            )
            .States(stock.Id, AnnualFactsMetric.NetIncome);

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialStatement("ACME", "income", 2025, "FY");

        result
            .Should()
            .Contain(
                "| Revenue | $110,000,000 | USD |  | 2025-01-01 | 2025-12-31 |  | 2026-02-15 |"
            );
        result.Should().Contain("| Cost of Revenue | $60,000,000 |");
        result.Should().NotContain("| Net Income |").And.NotContain("$20,000,000");
        result.Should().Contain("| EPS (Diluted) | $2.00 |", "the host does not state diluted EPS");
        var capture = scope.Get<FinancialStatementCapture>();
        capture
            .Lines.Single(line => line.Concept == "revenue")
            .Fact.Value.Should()
            .Be(110_000_000m);
        capture.Lines.Should().NotContain(line => line.Concept == "net-income");
        capture
            .Lines.Single(line => line.Concept == "revenue")
            .Basis.Should()
            .BeEmpty("no filing states the figure, so it is not shown as reported");
        reader.Reads.Should().Be(1);
    }

    [Fact]
    public async Task GetFinancialStatement_FigureNamingNoFilingDate_LeavesItsProvenanceEmpty()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader()
            .States(
                stock.Id,
                AnnualFactsMetric.Revenue,
                FakeAnnualFactsReader.Figure(2025, 110_000_000m) with
                {
                    FiledDate = null,
                }
            )
            .States(
                stock.Id,
                AnnualFactsMetric.NetIncome,
                FakeAnnualFactsReader.Figure(2025, 18_000_000m) with
                {
                    Form = DocumentType.TenK,
                    AccessionNumber = "0000000001-26-000009",
                }
            );

        using var scope = McpResultCapture.Begin();
        var result = await Sut(reader).GetFinancialStatement("ACME", "income", 2025, "FY");

        result
            .Should()
            .Contain("| Revenue | $110,000,000 | USD |  | 2025-01-01 | 2025-12-31 |  |  |");
        result
            .Should()
            .Contain(
                "| Net Income | $18,000,000 | USD | Reported | 2025-01-01 | 2025-12-31 | 10-K | 2026-02-15 |"
            );
        result.Should().NotContain("0001-01-01");
        var revenue = scope
            .Get<FinancialStatementCapture>()
            .Lines.Single(line => line.Concept == "revenue");
        revenue.Fact.Filed.Should().BeNull();
        revenue.Basis.Should().BeEmpty();
    }

    [Fact]
    public async Task GetFinancialStatement_CashFlow_ReadsTheStatedNetIncome()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.NetIncome,
            FakeAnnualFactsReader.Figure(2025, 18_000_000m)
        );

        var result = await Sut(reader).GetFinancialStatement("ACME", "cashflow", 2025, "FY");

        result.Should().Contain("| Net Income | $18,000,000 |").And.NotContain("$20,000,000");
        result.Should().Contain("$30,000,000");
    }

    [Fact]
    public async Task GetFinancialStatement_StatedPerShareLine_IsRestatedAcrossALaterSplit()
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
                    Numerator = 2m,
                    Denominator = 1m,
                }
            );
        await DbContext.SaveChangesAsync();
        var reader = new FakeAnnualFactsReader().States(
            stock.Id,
            AnnualFactsMetric.DilutedEps,
            FakeAnnualFactsReader.Figure(2025, 3m, "USD/shares", FactSplitKind.PerShare)
        );

        var result = await Sut(reader).GetFinancialStatement("ACME", "income", 2025, "FY");

        result.Should().Contain("| EPS (Diluted) | $1.50 | USD/shares |");
        result.Should().Contain("are split-adjusted to today's share basis");
    }

    [Fact]
    public async Task GetFinancialStatement_EveryLineWithheld_FallsBackAsAnEmptyPeriodDoes()
    {
        var stock = AddStock("SOLO");
        AddFact(stock, "Revenues", SecFiscalPeriod.FullYear, 120_000_000m);
        AddFact(stock, "Revenues", SecFiscalPeriod.Q3, 35_000_000m);
        await DbContext.SaveChangesAsync();
        var reader = new FakeAnnualFactsReader().States(stock.Id, AnnualFactsMetric.Revenue);

        var latest = await Sut(reader).GetFinancialStatement("SOLO", "income");
        var pinned = await Sut(reader).GetFinancialStatement("SOLO", "income", 2025, "FY");

        latest.Should().Contain("— FY2025 Q3:").And.Contain("$35,000,000");
        latest.Should().Contain("FY2025 FY is newer but has no income statement line items");
        latest.Should().NotContain("$120,000,000");
        pinned.Should().Be("No income statement line items were reported by SOLO for FY2025 FY.");
    }

    [Fact]
    public async Task GetFinancialStatement_AsOfOrQuarter_KeepsTheFacts()
    {
        var stock = await Seed();
        var reader = new FakeAnnualFactsReader().States(stock.Id, AnnualFactsMetric.Revenue);

        var asOf = await Sut(reader)
            .GetFinancialStatement("ACME", "income", 2025, "FY", "2026-12-31");
        reader
            .Reads.Should()
            .Be(0, "a statement read as of a past day shows what was filed by then");
        var quarter = await Sut(reader).GetFinancialStatement("ACME", "income", 2025, "Q3");

        asOf.Should().Contain("| Revenue | $120,000,000 |");
        quarter.Should().Contain("| Revenue | $35,000,000 |");
    }
}
