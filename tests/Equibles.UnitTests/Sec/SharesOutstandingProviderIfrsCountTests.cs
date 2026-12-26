using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A read of the reported fact answers shares outstanding with the IFRS period-end count; market values keep the
/// counts they read before it, so a stated count never moves one.
/// </summary>
public class SharesOutstandingProviderIfrsCountTests
{
    private static readonly DateOnly Filed = new(2026, 5, 29);

    [Fact]
    public void TryResolve_SharesOutstanding_GivesMarketValuesOnlyTheCoverAndBalanceSheetCounts()
    {
        FinancialConceptAliases
            .TryResolve("shares-outstanding", out var marketValue)
            .Should()
            .BeTrue();
        FinancialConceptAliases
            .TryResolveReported("shares-outstanding", out var reported)
            .Should()
            .BeTrue();

        marketValue
            .Select(reference => (reference.Taxonomy, reference.Tag))
            .Should()
            .Equal(
                (FactTaxonomy.Dei, "EntityCommonStockSharesOutstanding"),
                (FactTaxonomy.UsGaap, "CommonStockSharesOutstanding")
            );
        // The reported count comes after them, so it only fills dates they leave empty.
        reported
            .Select(reference => (reference.Taxonomy, reference.Tag))
            .Should()
            .Equal(
                (FactTaxonomy.Dei, "EntityCommonStockSharesOutstanding"),
                (FactTaxonomy.UsGaap, "CommonStockSharesOutstanding"),
                (FactTaxonomy.IfrsFull, "NumberOfSharesOutstanding")
            );
    }

    [Fact]
    public async Task SharesOutstanding_NewerIfrsCountBesideTheCoverCount_KeepsTheCoverCount()
    {
        var (reported, current, corroborated) = await Counts(
            (FactTaxonomy.Dei, "EntityCommonStockSharesOutstanding", 14_061_261m, Filed),
            // A corroborated count needs the same filing's balance sheet to agree with its cover page.
            (FactTaxonomy.UsGaap, "CommonStockSharesOutstanding", 14_061_261m, Filed),
            (FactTaxonomy.IfrsFull, "NumberOfSharesOutstanding", 93_540_000m, Filed.AddMonths(3))
        );

        reported.Should().Be(14_061_261);
        current.Should().Be(14_061_261);
        corroborated.Should().Be(14_061_261);
    }

    [Fact]
    public async Task SharesOutstanding_OnlyAnIfrsCount_StatesNone()
    {
        var (reported, current, corroborated) = await Counts(
            (FactTaxonomy.IfrsFull, "NumberOfSharesOutstanding", 93_540_000m, Filed)
        );

        reported.Should().BeNull();
        current.Should().BeNull();
        corroborated.Should().BeNull();
    }

    private static async Task<(long? Reported, long? Current, long? Corroborated)> Counts(
        params (FactTaxonomy Taxonomy, string Tag, decimal Value, DateOnly Filed)[] counts
    )
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ACME",
            Name: "Acme",
            Cik: "0001263364"
        );
        db.Add(stock);
        foreach (var count in counts)
        {
            var concept = new FinancialConcept { Taxonomy = count.Taxonomy, Tag = count.Tag };
            db.Add(concept);
            db.Add(
                new FinancialFact
                {
                    EquityIssuerId = stock.Id,
                    FinancialConceptId = concept.Id,
                    Unit = "shares",
                    PeriodType = FactPeriodType.Instant,
                    PeriodStart = count.Filed.AddDays(-3),
                    PeriodEnd = count.Filed.AddDays(-3),
                    Value = count.Value,
                    FiscalYear = count.Filed.Year,
                    FiscalPeriod = SecFiscalPeriod.FullYear,
                    Form = DocumentType.TenQ,
                    FiledDate = count.Filed,
                    AccessionNumber = "0001263364-26-" + count.Filed.DayOfYear.ToString("D6"),
                    DimensionsKey = "",
                }
            );
        }
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );
        return (
            await provider.GetReportedSharesOutstanding(stock),
            await provider.GetCurrentSharesOutstanding(stock),
            await provider.GetCorroboratedSharesOutstanding(stock)
        );
    }

    private static EquiblesFinancialDbContext NewDb()
    {
        var context = new EquiblesFinancialDbContext(
            new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new FinancialFactsTestModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
            }
        );
        context.Database.EnsureCreated();
        return context;
    }
}
