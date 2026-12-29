using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.InsiderTrading.Data.Models;
using Equibles.InsiderTrading.Mcp.Tools;
using Equibles.InsiderTrading.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Mcp.Tools;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.TestSupport;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

/// <summary>
/// LO was Lorillard's ticker until 2015-06-15 and is a fund's now. The company-level tools read Lorillard by its dated
/// symbol alone and print that symbol, while LO keeps reading the fund.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class DatedUsSymbolToolTests(ParadeDbFixture fixture) : ParadeDbMcpTestBase(fixture)
{
    private const string Dated = "LO@2015-06-15";

    [Fact]
    public async Task GetFinancialStatement_DatedSymbol_ReadsAndNamesTheDepartedCompany()
    {
        await Seed();
        var tools = new FinancialStatementTools(
            new StatementFactRepository(DbContext),
            new FinancialConceptRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<FinancialStatementTools>()
        );

        var dated = await tools.GetFinancialStatement(Dated, statement: "income");
        var bare = await tools.GetFinancialStatement("LO", statement: "income");

        dated.Should().Contain($"for {Dated} (Lorillard, Inc.)").And.Contain("6,990,000,000");
        bare.Should().NotContain("6,990,000,000").And.NotContain("Lorillard");
    }

    [Fact]
    public async Task GetInsiderTransactions_DatedSymbol_ReadsAndNamesTheDepartedCompany()
    {
        await Seed();
        var tools = new InsiderTradingTools(
            new InsiderTransactionRepository(DbContext),
            new InsiderOwnerRepository(DbContext),
            new Form144FilingRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new StockSplitRepository(DbContext),
            ErrorManager,
            NullLogger<InsiderTradingTools>()
        );

        var dated = await tools.GetInsiderTransactions("lo@2015");
        var bare = await tools.GetInsiderTransactions("LO");

        dated.Should().Contain($"for Lorillard, Inc. ({Dated})").And.Contain("Departed Officer");
        bare.Should().Be("No insider transactions found for LO.");
    }

    private async Task Seed()
    {
        var departed = EquityIssuerSeed.Create(
            Ticker: "LO",
            Name: "Lorillard, Inc.",
            Cik: "0001424847",
            Active: false,
            DelistedOn: new DateOnly(2015, 6, 15)
        );
        var fund = EquityIssuerSeed.Create(Ticker: "LO", Name: "Fund trust", Cik: "0001722388");
        var revenue = new FinancialConcept
        {
            Id = Guid.NewGuid(),
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "Revenues",
            Label = "Revenues",
        };
        var owner = new InsiderOwner
        {
            OwnerCik = "0001234567",
            Name = "Departed Officer",
            City = "Greensboro",
            StateOrCountry = "NC",
            IsOfficer = true,
            OfficerTitle = "CFO",
        };
        DbContext.AddRange(departed, fund, revenue, owner);
        DbContext.Add(
            new FinancialFact
            {
                Id = Guid.NewGuid(),
                EquityIssuerId = departed.Id,
                FinancialConceptId = revenue.Id,
                Unit = "USD",
                PeriodType = FactPeriodType.Duration,
                PeriodStart = new DateOnly(2014, 1, 1),
                PeriodEnd = new DateOnly(2014, 12, 31),
                Value = 6_990_000_000m,
                FiscalYear = 2014,
                FiscalPeriod = SecFiscalPeriod.FullYear,
                Form = DocumentType.TenK,
                FiledDate = new DateOnly(2015, 2, 13),
                AccessionNumber = "0001424847-15-000001",
            }
        );
        DbContext.Add(
            new InsiderTransaction
            {
                EquityIssuerId = departed.Id,
                InsiderOwnerId = owner.Id,
                InsiderOwner = owner,
                TransactionDate = new DateOnly(2015, 3, 2),
                FilingDate = new DateOnly(2015, 3, 3),
                TransactionCode = TransactionCode.Sale,
                Shares = 1_000,
                PricePerShare = 68m,
                AcquiredDisposed = AcquiredDisposed.Disposed,
                SharesOwnedAfter = 5_000,
                OwnershipNature = OwnershipNature.Direct,
                SecurityTitle = "Common Stock",
                AccessionNumber = "0001424847-15-000002",
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }
}
