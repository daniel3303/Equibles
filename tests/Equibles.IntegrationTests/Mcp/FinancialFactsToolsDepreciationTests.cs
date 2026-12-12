using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

// Recorded from Alphabet's FY2025 filings: depreciation only, year to date in each 10-Q, and no
// depreciation-and-amortization total, so the D&A concept has no FY2025 figure and depreciation does.
[Collection(ParadeDbCollection.Name)]
public class FinancialFactsToolsDepreciationTests : ParadeDbMcpTestBase
{
    public FinancialFactsToolsDepreciationTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private FinancialFactsTools Sut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>()
        );

    [Fact]
    public async Task GetFinancialFact_Depreciation_ReadsTheFilersOwnLineWithDerivedQuarters()
    {
        await SeedAlphabet();

        var result = await Sut().GetFinancialFact("GOOGL", "depreciation");

        result.Should().Contain("| 2025-01-01 | 2025-12-31 | 2025 | FY | $21,136,000,000");
        result.Should().Contain("| 2025-01-01 | 2025-03-31 | 2025 | Q1 | $4,487,000,000");
        // Each later quarter is the year-to-date figure less the one before it, as D&A's are.
        result.Should().Contain("| 2025-04-01 | 2025-06-30 | 2025 | Q2 | $4,998,000,000");
        result.Should().Contain("| 2025-07-01 | 2025-09-30 | 2025 | Q3 | $5,611,000,000");
        result.Should().Contain("| 2025-10-01 | 2025-12-31 | 2025 | Q4 | $6,040,000,000");
    }

    // A part alone is never the D&A total: depreciation without amortization leaves D&A empty.
    [Fact]
    public async Task GetFinancialFact_DepreciationAndAmortization_NeverReadsDepreciationAlone()
    {
        await SeedAlphabet();

        var result = await Sut().GetFinancialFact("GOOGL", "depreciation-and-amortization");

        result.Should().NotContain("21,136,000,000");
    }

    private async Task SeedAlphabet()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "GOOGL",
            Name: "Alphabet Inc.",
            Cik: "0001652044"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        var depreciation = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Depreciation",
            Label = "Depreciation",
        };
        DbContext.Set<FinancialConcept>().Add(depreciation);
        Add(
            stock,
            depreciation,
            "2025-03-31",
            SecFiscalPeriod.Q1,
            4_487m,
            DocumentType.TenQ,
            "2025-04-25",
            "0001652044-25-000043"
        );
        Add(
            stock,
            depreciation,
            "2025-06-30",
            SecFiscalPeriod.Q2,
            9_485m,
            DocumentType.TenQ,
            "2025-07-24",
            "0001652044-25-000062"
        );
        Add(
            stock,
            depreciation,
            "2025-09-30",
            SecFiscalPeriod.Q3,
            15_096m,
            DocumentType.TenQ,
            "2025-10-30",
            "0001652044-25-000091"
        );
        Add(
            stock,
            depreciation,
            "2025-12-31",
            SecFiscalPeriod.FullYear,
            21_136m,
            DocumentType.TenK,
            "2026-02-05",
            "0001652044-26-000018"
        );
        await DbContext.SaveChangesAsync();
    }

    // Each figure in US$ millions, as filed: year to date from January 1.
    private void Add(
        EquityIssuer stock,
        FinancialConcept concept,
        string end,
        SecFiscalPeriod period,
        decimal millions,
        DocumentType form,
        string filed,
        string accession
    ) =>
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = concept.Id,
                    Unit = "USD",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(2025, 1, 1),
                    PeriodEnd = DateOnly.Parse(end),
                    Value = millions * 1_000_000m,
                    FiscalYear = 2025,
                    FiscalPeriod = period,
                    Form = form,
                    FiledDate = DateOnly.Parse(filed),
                    AccessionNumber = accession,
                    DimensionsKey = "",
                }
            );
}
