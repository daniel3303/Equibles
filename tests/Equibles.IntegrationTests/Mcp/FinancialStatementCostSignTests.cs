using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// The statement tool reads a cost of revenue tagged below zero with the sign its filing proves,
/// while the fact tool keeps the figure as tagged. Afya's 20-F for 2021 tags its cost of BRL
/// 652,300,000 below zero.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FinancialStatementCostSignTests : ParadeDbMcpTestBase
{
    public FinancialStatementCostSignTests(ParadeDbFixture fixture)
        : base(fixture) { }

    [Fact]
    public async Task GetFinancialStatement_CostTaggedBelowZero_ReadsTheProvenCost()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AFYA",
            Name: "Afya Ltd",
            Cik: "0001771007"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        AddYear(stock, "Revenue", 1_719_371_000m);
        AddYear(stock, "CostOfSales", -652_300_000m);
        AddYear(stock, "GrossProfit", 1_067_071_000m);
        await DbContext.SaveChangesAsync();

        var statement = await new FinancialStatementTools(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>()
        ).GetFinancialStatement("AFYA", statement: "income", year: 2021, period: "FY");
        var fact = await new FinancialFactsTools(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialFactsTools>()
        ).GetFinancialFact("AFYA", "cost-of-revenue");

        statement.Should().Contain("| 652,300,000 | BRL |").And.NotContain("-652,300,000");
        statement.Should().Contain(CostSign.NegatedNote);
        fact.Should().Contain("-652,300,000");
    }

    private void AddYear(EquityIssuer stock, string tag, decimal value)
    {
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.IfrsFull,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(concept);
        DbContext
            .Set<FinancialFact>()
            .Add(
                new FinancialFact
                {
                    Id = Guid.NewGuid(),
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = concept.Id,
                    Unit = "BRL",
                    PeriodType = FactPeriodType.Duration,
                    PeriodStart = new DateOnly(2021, 1, 1),
                    PeriodEnd = new DateOnly(2021, 12, 31),
                    Value = value,
                    FiscalYear = 2021,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.TwentyF,
                    FiledDate = new DateOnly(2022, 4, 29),
                    AccessionNumber = "0001292814-22-001951",
                }
            );
    }
}
