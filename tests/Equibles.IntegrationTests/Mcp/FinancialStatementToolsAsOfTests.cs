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

/// <summary>
/// A backtest reads the statement as it stood: the revenue first filed, before a later annual report
/// restated it, and no statement at all before the first filing.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialStatementToolsAsOfTests(ParadeDbFixture fixture)
    : ParadeDbMcpTestBase(fixture)
{
    [Fact]
    public async Task GetFinancialStatement_AsOf_ReadsTheFigureAsFirstFiled()
    {
        var stock = await SeedRestatedRevenue();

        var dated = await Tools()
            .GetFinancialStatement("PIT", statement: "income", year: 2025, asOf: "2026-02-01");
        var current = await Tools().GetFinancialStatement("PIT", statement: "income", year: 2025);

        dated.Should().Contain("1,111,000,000").And.NotContain("2,222,000,000");
        current.Should().Contain("2,222,000,000");
        _ = stock;
    }

    [Fact]
    public async Task GetFinancialStatement_AsOfNotADate_AsksForTheFormat()
    {
        await SeedRestatedRevenue();

        var result = await Tools()
            .GetFinancialStatement("PIT", statement: "income", asOf: "June 2025");

        result.Should().Contain("asOf").And.Contain("yyyy-MM-dd");
    }

    private FinancialStatementTools Tools() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>()
        );

    private async Task<EquityIssuer> SeedRestatedRevenue()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "PIT",
            Name: "Point in time issuer",
            Cik: "0001999998"
        );
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.IfrsFull,
            Tag = "Revenue",
            Label = "Revenue",
        };
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext.Set<FinancialConcept>().Add(revenue);
        DbContext
            .Set<FinancialFact>()
            .AddRange(
                Fact(
                    stock,
                    revenue,
                    1_111_000_000m,
                    new DateOnly(2026, 1, 20),
                    "0001999998-26-000001"
                ),
                Fact(
                    stock,
                    revenue,
                    2_222_000_000m,
                    new DateOnly(2026, 2, 20),
                    "0001999998-26-000002"
                )
            );
        await DbContext.SaveChangesAsync();
        return stock;
    }

    private static FinancialFact Fact(
        EquityIssuer stock,
        FinancialConcept concept,
        decimal value,
        DateOnly filed,
        string accession
    ) =>
        new()
        {
            Id = Guid.NewGuid(),
            EquityIssuerId = stock.Id,
            FinancialConceptId = concept.Id,
            Unit = "EUR",
            PeriodType = FactPeriodType.Duration,
            PeriodStart = new DateOnly(2025, 1, 1),
            PeriodEnd = new DateOnly(2025, 12, 31),
            Value = value,
            FiscalYear = 2025,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TwentyF,
            FiledDate = filed,
            AccessionNumber = accession,
        };
}
