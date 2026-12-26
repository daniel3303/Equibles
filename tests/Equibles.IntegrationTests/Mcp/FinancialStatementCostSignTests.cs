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

    [Fact]
    public async Task GetFinancialStatement_DerivedQuarterFromPositiveCostsBesideNegatedQuarter_OmitsNegatedNote()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "VALE",
            Name: "Vale S.A.",
            Cik: "0000917851"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        var revenue = Concept("Revenue");
        var cost = Concept("CostOfSales");
        var grossProfit = Concept("GrossProfit");
        AddSpan(
            stock,
            revenue,
            new DateOnly(2023, 1, 1),
            new DateOnly(2023, 3, 31),
            2023,
            SecFiscalPeriod.Q1,
            300m,
            "0001292814-23-001001",
            new DateOnly(2023, 5, 1),
            DocumentType.SixK,
            "USD"
        );
        AddSpan(
            stock,
            cost,
            new DateOnly(2023, 1, 1),
            new DateOnly(2023, 3, 31),
            2023,
            SecFiscalPeriod.Q1,
            100m,
            "0001292814-23-001001",
            new DateOnly(2023, 5, 1),
            DocumentType.SixK,
            "USD"
        );
        AddSpan(
            stock,
            grossProfit,
            new DateOnly(2023, 1, 1),
            new DateOnly(2023, 3, 31),
            2023,
            SecFiscalPeriod.Q1,
            200m,
            "0001292814-23-001001",
            new DateOnly(2023, 5, 1),
            DocumentType.SixK,
            "USD"
        );
        AddSpan(
            stock,
            revenue,
            new DateOnly(2023, 1, 1),
            new DateOnly(2023, 6, 30),
            2023,
            SecFiscalPeriod.Q2,
            700m,
            "0001292814-23-002001",
            new DateOnly(2023, 8, 1),
            DocumentType.SixK,
            "USD"
        );
        AddSpan(
            stock,
            cost,
            new DateOnly(2023, 1, 1),
            new DateOnly(2023, 6, 30),
            2023,
            SecFiscalPeriod.Q2,
            250m,
            "0001292814-23-002001",
            new DateOnly(2023, 8, 1),
            DocumentType.SixK,
            "USD"
        );
        AddSpan(
            stock,
            grossProfit,
            new DateOnly(2023, 1, 1),
            new DateOnly(2023, 6, 30),
            2023,
            SecFiscalPeriod.Q2,
            450m,
            "0001292814-23-002001",
            new DateOnly(2023, 8, 1),
            DocumentType.SixK,
            "USD"
        );
        AddSpan(
            stock,
            revenue,
            new DateOnly(2023, 7, 1),
            new DateOnly(2023, 9, 30),
            2023,
            SecFiscalPeriod.Q3,
            500m,
            "0001292814-23-003001",
            new DateOnly(2023, 11, 1),
            DocumentType.SixK,
            "USD"
        );
        AddSpan(
            stock,
            cost,
            new DateOnly(2023, 7, 1),
            new DateOnly(2023, 9, 30),
            2023,
            SecFiscalPeriod.Q3,
            -200m,
            "0001292814-23-003001",
            new DateOnly(2023, 11, 1),
            DocumentType.SixK,
            "USD"
        );
        AddSpan(
            stock,
            grossProfit,
            new DateOnly(2023, 7, 1),
            new DateOnly(2023, 9, 30),
            2023,
            SecFiscalPeriod.Q3,
            300m,
            "0001292814-23-003001",
            new DateOnly(2023, 11, 1),
            DocumentType.SixK,
            "USD"
        );
        await DbContext.SaveChangesAsync();

        var secondQuarter = await StatementSut()
            .GetFinancialStatement("VALE", statement: "income", year: 2023, period: "Q2");
        var thirdQuarter = await StatementSut()
            .GetFinancialStatement("VALE", statement: "income", year: 2023, period: "Q3");

        secondQuarter.Should().Contain("| Cost of Revenue | $150 | USD | Derived quarter |");
        secondQuarter.Should().NotContain(CostSign.NegatedNote);
        thirdQuarter.Should().Contain("| Cost of Revenue | $200 | USD | Reported |");
        thirdQuarter.Should().Contain(CostSign.NegatedNote);
    }

    [Fact]
    public async Task GetFinancialStatement_PromotedDiscreteFourthQuarterTaggedUnderFullYear_IncludesNegatedNote()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "VALE",
            Name: "Vale S.A.",
            Cik: "0000917851"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        var revenue = Concept("Revenue");
        var cost = Concept("CostOfSales");
        var grossProfit = Concept("GrossProfit");
        const string annualAccession = "0001292814-24-001001";
        DateOnly filed = new(2024, 4, 15);
        AddSpan(
            stock,
            revenue,
            new DateOnly(2023, 1, 1),
            new DateOnly(2023, 12, 31),
            2023,
            SecFiscalPeriod.FullYear,
            2_000m,
            annualAccession,
            filed,
            DocumentType.TwentyF,
            "USD"
        );
        AddSpan(
            stock,
            cost,
            new DateOnly(2023, 1, 1),
            new DateOnly(2023, 12, 31),
            2023,
            SecFiscalPeriod.FullYear,
            800m,
            annualAccession,
            filed,
            DocumentType.TwentyF,
            "USD"
        );
        AddSpan(
            stock,
            grossProfit,
            new DateOnly(2023, 1, 1),
            new DateOnly(2023, 12, 31),
            2023,
            SecFiscalPeriod.FullYear,
            1_200m,
            annualAccession,
            filed,
            DocumentType.TwentyF,
            "USD"
        );
        AddSpan(
            stock,
            revenue,
            new DateOnly(2023, 10, 1),
            new DateOnly(2023, 12, 31),
            2023,
            SecFiscalPeriod.FullYear,
            500m,
            annualAccession,
            filed,
            DocumentType.TwentyF,
            "USD"
        );
        AddSpan(
            stock,
            cost,
            new DateOnly(2023, 10, 1),
            new DateOnly(2023, 12, 31),
            2023,
            SecFiscalPeriod.FullYear,
            -200m,
            annualAccession,
            filed,
            DocumentType.TwentyF,
            "USD"
        );
        AddSpan(
            stock,
            grossProfit,
            new DateOnly(2023, 10, 1),
            new DateOnly(2023, 12, 31),
            2023,
            SecFiscalPeriod.FullYear,
            300m,
            annualAccession,
            filed,
            DocumentType.TwentyF,
            "USD"
        );
        await DbContext.SaveChangesAsync();

        var fourthQuarter = await StatementSut()
            .GetFinancialStatement("VALE", statement: "income", year: 2023, period: "Q4");

        fourthQuarter.Should().Contain("| Cost of Revenue | $200 | USD | Reported |");
        fourthQuarter.Should().Contain(CostSign.NegatedNote);
    }

    [Fact]
    public async Task GetFinancialStatement_SupersedingAmendmentRestatesCostWithoutGrossProfit_WithholdsCost()
    {
        var stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "ACME",
            Name: "Acme Corp",
            Cik: "0001000001"
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        var revenue = Concept("Revenues", FactTaxonomy.UsGaap);
        var cost = Concept("CostOfRevenue", FactTaxonomy.UsGaap);
        var grossProfit = Concept("GrossProfit", FactTaxonomy.UsGaap);
        DateOnly start = new(2023, 1, 1);
        DateOnly end = new(2023, 12, 31);
        AddSpan(
            stock,
            revenue,
            start,
            end,
            2023,
            SecFiscalPeriod.FullYear,
            10_000_000m,
            "0001000001-24-000001",
            new DateOnly(2024, 3, 1),
            DocumentType.TenK,
            "USD"
        );
        AddSpan(
            stock,
            cost,
            start,
            end,
            2023,
            SecFiscalPeriod.FullYear,
            -4_000_000m,
            "0001000001-24-000001",
            new DateOnly(2024, 3, 1),
            DocumentType.TenK,
            "USD"
        );
        AddSpan(
            stock,
            grossProfit,
            start,
            end,
            2023,
            SecFiscalPeriod.FullYear,
            6_000_000m,
            "0001000001-24-000001",
            new DateOnly(2024, 3, 1),
            DocumentType.TenK,
            "USD"
        );
        AddSpan(
            stock,
            revenue,
            start,
            end,
            2023,
            SecFiscalPeriod.FullYear,
            10_000_000m,
            "0001000001-24-000002",
            new DateOnly(2024, 5, 1),
            DocumentType.TenKa,
            "USD"
        );
        AddSpan(
            stock,
            cost,
            start,
            end,
            2023,
            SecFiscalPeriod.FullYear,
            -5_000_000m,
            "0001000001-24-000002",
            new DateOnly(2024, 5, 1),
            DocumentType.TenKa,
            "USD"
        );
        await DbContext.SaveChangesAsync();

        var statement = await StatementSut()
            .GetFinancialStatement("ACME", statement: "income", year: 2023, period: "FY");

        statement.Should().Contain("| Revenue | $10,000,000 | USD |");
        statement.Should().NotContain("Cost of Revenue");
        statement.Should().NotContain("4,000,000");
        statement.Should().NotContain("5,000,000");
        statement.Should().NotContain(CostSign.NegatedNote);
    }

    private FinancialStatementTools StatementSut() =>
        new(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>()
        );

    private FinancialConcept Concept(string tag, FactTaxonomy taxonomy = FactTaxonomy.IfrsFull)
    {
        var concept = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = taxonomy,
            Tag = tag,
            Label = tag,
        };
        DbContext.Set<FinancialConcept>().Add(concept);
        return concept;
    }

    private void AddYear(EquityIssuer stock, string tag, decimal value) =>
        AddSpan(
            stock,
            Concept(tag),
            new DateOnly(2021, 1, 1),
            new DateOnly(2021, 12, 31),
            2021,
            SecFiscalPeriod.FullYear,
            value,
            "0001292814-22-001951",
            new DateOnly(2022, 4, 29),
            DocumentType.TwentyF,
            "BRL"
        );

    private void AddSpan(
        EquityIssuer stock,
        FinancialConcept concept,
        DateOnly start,
        DateOnly end,
        int fiscalYear,
        SecFiscalPeriod fiscalPeriod,
        decimal value,
        string accession,
        DateOnly filed,
        DocumentType form,
        string unit
    )
    {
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
                    FiscalYear = fiscalYear,
                    FiscalPeriod = fiscalPeriod,
                    Form = form,
                    FiledDate = filed,
                    AccessionNumber = accession,
                }
            );
    }
}
