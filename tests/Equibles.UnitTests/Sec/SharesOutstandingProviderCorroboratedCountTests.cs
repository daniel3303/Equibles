using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Equibles.Sec.FinancialFacts.Data;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Repositories;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Equibles.UnitTests.Sec;

// Pins the count a caller may read as the shares behind a depositary receipt: the cover-page
// count as filed, and only when the same filing's balance sheet states a count in its unit. A
// cover-page count typed in thousands is a real filing shape (36,710 against 36.4M), and beside a
// correct receipt count it reads exactly like a feed counting the wrong unit.
public class SharesOutstandingProviderCorroboratedCountTests
{
    private const string Accession = "0001213900-26-039520";
    private static readonly DateOnly Filed = new(2026, 4, 2);
    private static readonly DateOnly AsOf = new(2025, 12, 31);

    private static EquiblesFinancialDbContext NewDb()
    {
        var options = new DbContextOptionsBuilder<EquiblesFinancialDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .EnableServiceProviderCaching(false)
            .Options;
        var ctx = new EquiblesFinancialDbContext(
            options,
            new IModuleConfiguration[]
            {
                new CommonStocksModuleConfiguration(),
                new FinancialFactsTestModuleConfiguration(),
                new CorporateActionsModuleConfiguration(),
            }
        );
        ctx.Database.EnsureCreated();
        return ctx;
    }

    private static SharesOutstandingProvider NewProvider(EquiblesFinancialDbContext db) =>
        new(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

    private static FinancialFact Fact(
        EquityIssuer stock,
        FinancialConcept concept,
        decimal value
    ) =>
        new()
        {
            EquityIssuerId = stock.Id,
            FinancialConceptId = concept.Id,
            Unit = "shares",
            PeriodType = FactPeriodType.Instant,
            PeriodStart = AsOf,
            PeriodEnd = AsOf,
            Value = value,
            FiscalYear = AsOf.Year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TwentyF,
            FiledDate = Filed,
            AccessionNumber = Accession,
            DimensionsKey = "",
        };

    private static async Task<(EquityIssuer Stock, EquiblesFinancialDbContext Db)> Seed(
        decimal? coverPage,
        decimal? balanceSheet
    )
    {
        var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "QH",
            Name: "Quhuo",
            Cik: "0001781193"
        );
        var cover = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        var sheet = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "CommonStockSharesOutstanding",
        };
        db.AddRange(stock, cover, sheet);
        if (coverPage is { } covered)
            db.Add(Fact(stock, cover, covered));
        if (balanceSheet is { } stated)
            db.Add(Fact(stock, sheet, stated));
        await db.SaveChangesAsync();
        return (stock, db);
    }

    [Fact]
    public async Task ACoverPageCountItsBalanceSheetAgreesWith_IsReturnedAsFiled()
    {
        // A year-old count on the cover page beside the balance sheet's newer one: 4.2 times
        // apart, the same unit.
        var (stock, db) = await Seed(coverPage: 996_950_139m, balanceSheet: 4_188_561_139m);
        await using var _ = db;
        // A change of the deposit ratio, recorded as a 1-for-30 split after the count's date,
        // restates the current count and must leave this one alone.
        db.Add(
            new StockSplit
            {
                EquityIssuerId = stock.Id,
                EffectiveDate = new DateOnly(2026, 4, 27),
                Numerator = 1m,
                Denominator = 30m,
                Source = StockSplitSource.External,
                PriceSeriesTicker = "QH",
            }
        );
        await db.SaveChangesAsync();
        var provider = NewProvider(db);

        (await provider.GetCorroboratedSharesOutstanding(stock)).Should().Be(996_950_139);
        (await provider.GetCurrentSharesOutstanding(stock)).Should().Be(33_231_671);
    }

    [Fact]
    public async Task ACoverPageCountTypedInThousands_IsNotCorroborated()
    {
        var (stock, db) = await Seed(coverPage: 1_500_000m, balanceSheet: 1_500_000_000m);
        await using var _ = db;

        (await NewProvider(db).GetCorroboratedSharesOutstanding(stock)).Should().BeNull();
    }

    [Fact]
    public async Task ACoverPageCountWithNoBalanceSheetCountBesideIt_IsNotCorroborated()
    {
        var (stock, db) = await Seed(coverPage: 996_950_139m, balanceSheet: null);
        await using var _ = db;

        (await NewProvider(db).GetCorroboratedSharesOutstanding(stock)).Should().BeNull();
    }

    [Fact]
    public async Task ABalanceSheetCountWithNoCoverPageCount_IsNotCorroboratedByItself()
    {
        var (stock, db) = await Seed(coverPage: null, balanceSheet: 996_950_139m);
        await using var _ = db;
        var provider = NewProvider(db);

        (await provider.GetCurrentSharesOutstanding(stock)).Should().Be(996_950_139);
        (await provider.GetCorroboratedSharesOutstanding(stock)).Should().BeNull();
    }
}
