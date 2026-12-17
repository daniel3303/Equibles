using System.Globalization;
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

// Pins SharesOutstandingProvider: the entity share count comes from the latest-filed CONSOLIDATED
// dei:EntityCommonStockSharesOutstanding cover-page fact (so a reverse split is reflected at once,
// #3575), and a multi-class issuer — which reports the count only per share class (dimensional
// facts on the class-of-stock axis, no consolidated fact) — has its classes summed into the
// entity total instead of a single class being mistaken for it (#2503).
public class SharesOutstandingProviderTests
{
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

    [Fact]
    public async Task GetReportedSharesOutstanding_PicksLatestFiledConsolidatedFact_IgnoringDimensional()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "COPR",
            Name: "Idaho Copper",
            Cik: "0001263364"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        // Older filing — the stale pre-split figure a price feed also carries.
        db.Add(
            Fact(
                stock,
                concept,
                276_898_105m,
                new DateOnly(2025, 11, 25),
                new DateOnly(2025, 11, 25)
            )
        );
        // Latest filing — the current post-reverse-split entity total.
        db.Add(
            Fact(stock, concept, 14_061_261m, new DateOnly(2026, 6, 1), new DateOnly(2026, 5, 29))
        );
        // A per-class dimensional fact in the same latest filing must never be chosen.
        db.Add(
            Fact(
                stock,
                concept,
                99_999m,
                new DateOnly(2026, 6, 1),
                new DateOnly(2026, 5, 29),
                dimensionsKey: "dei:SecurityClassAxis=copr:ClassAMember"
            )
        );
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var shares = await provider.GetReportedSharesOutstanding(stock);

        shares.Should().Be(14_061_261);
    }

    [Fact]
    public async Task GetReportedSharesOutstanding_OnlyDimensionalPerClassFacts_ReturnsNull()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "GOOGL",
            Name: "Alphabet",
            Cik: "0001652044"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        // Multi-class issuer: the cover-page count is reported only per share class (dimensional),
        // so there is no consolidated fact for the entity total — that is summed across classes
        // separately, not sourced here.
        db.Add(
            Fact(
                stock,
                concept,
                5_800_000_000m,
                new DateOnly(2026, 4, 24),
                new DateOnly(2026, 4, 17),
                dimensionsKey: "dei:SecurityClassAxis=goog:ClassAMember"
            )
        );
        db.Add(
            Fact(
                stock,
                concept,
                6_400_000_000m,
                new DateOnly(2026, 4, 24),
                new DateOnly(2026, 4, 17),
                dimensionsKey: "dei:SecurityClassAxis=goog:ClassCMember"
            )
        );
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var shares = await provider.GetReportedSharesOutstanding(stock);

        shares.Should().BeNull();
    }

    [Fact]
    public async Task GetSummedPerClassSharesOutstanding_SumsLatestFilingAcrossShareClasses()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "GOOGL",
            Name: "Alphabet",
            Cik: "0001652044"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        // An older filing whose per-class counts must be ignored entirely.
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                5_671_000_000m,
                new(2026, 1, 31),
                new(2026, 1, 24),
                "0001652044-26-000018",
                "us-gaap:CommonClassAMember"
            )
        );
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                5_438_000_000m,
                new(2026, 1, 31),
                new(2026, 1, 24),
                "0001652044-26-000018",
                "goog:CapitalClassCMember"
            )
        );
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                837_000_000m,
                new(2026, 1, 31),
                new(2026, 1, 24),
                "0001652044-26-000018",
                "us-gaap:CommonClassBMember"
            )
        );
        // The latest filing: Class A + Class C + Class B = 12,116,000,000 (the entity total).
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                5_824_000_000m,
                new(2026, 4, 30),
                new(2026, 4, 23),
                "0001652044-26-000048",
                "us-gaap:CommonClassAMember"
            )
        );
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                5_456_000_000m,
                new(2026, 4, 30),
                new(2026, 4, 23),
                "0001652044-26-000048",
                "goog:CapitalClassCMember"
            )
        );
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                836_000_000m,
                new(2026, 4, 30),
                new(2026, 4, 23),
                "0001652044-26-000048",
                "us-gaap:CommonClassBMember"
            )
        );
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var shares = await provider.GetSummedPerClassSharesOutstanding(stock);

        shares.Should().Be(12_116_000_000);
    }

    [Fact]
    public async Task GetSummedPerClassSharesOutstanding_OnlyConsolidatedFact_ReturnsNull()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        // Single-class issuer: only a consolidated fact, no per-class dimensional facts — summing
        // has nothing to sum, so the consolidated path (GetReportedSharesOutstanding) is used.
        db.Add(
            Fact(
                stock,
                concept,
                14_687_356_000m,
                new DateOnly(2026, 5, 1),
                new DateOnly(2026, 4, 26)
            )
        );
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var shares = await provider.GetSummedPerClassSharesOutstanding(stock);

        shares.Should().BeNull();
    }

    [Fact]
    public async Task GetSummedPerClassSharesOutstanding_IgnoresNonClassAxisDimensionalFacts()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "GOOGL",
            Name: "Alphabet",
            Cik: "0001652044"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        // A dimensional fact on a non-class axis must never be summed as a share class — only
        // genuine per-class counts on the class-of-stock axis count toward the entity total.
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                5_824_000_000m,
                new(2026, 4, 30),
                new(2026, 4, 23),
                "0001652044-26-000048",
                "aapl:IPhoneMember",
                axis: "srt:ProductOrServiceAxis"
            )
        );
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var shares = await provider.GetSummedPerClassSharesOutstanding(stock);

        shares.Should().BeNull();
    }

    [Fact]
    public async Task GetSummedPerClassSharesOutstanding_DeduplicatesRestatedClassRow_InLatestFiling()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "GOOGL",
            Name: "Alphabet",
            Cik: "0001652044"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        // The latest filing carries Class A twice (a restated/duplicate row). The contract pins each
        // class is counted once, so the entity total must not double-count Class A.
        const string acc = "0001652044-26-000048";
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                5_824_000_000m,
                new(2026, 4, 30),
                new(2026, 4, 23),
                acc,
                "us-gaap:CommonClassAMember"
            )
        );
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                5_824_000_000m,
                new(2026, 4, 30),
                new(2026, 4, 23),
                acc,
                "us-gaap:CommonClassAMember"
            )
        );
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                5_456_000_000m,
                new(2026, 4, 30),
                new(2026, 4, 23),
                acc,
                "goog:CapitalClassCMember"
            )
        );
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                836_000_000m,
                new(2026, 4, 30),
                new(2026, 4, 23),
                acc,
                "us-gaap:CommonClassBMember"
            )
        );
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var shares = await provider.GetSummedPerClassSharesOutstanding(stock);

        shares.Should().Be(12_116_000_000);
    }

    [Fact]
    public async Task GetCurrentSharesOutstanding_StaleConsolidatedAndCurrentPerClass_PrefersCurrentPerClassSum()
    {
        await using var db = NewDb();
        // Mastercard: the classless dei:EntityCommonStockSharesOutstanding series stopped in 2010
        // when it switched to per-class reporting, so the latest CONSOLIDATED fact is the stale
        // 2010 122,530,193 while the current entity total is the sum of the 2026 per-class facts.
        // The stale consolidated value must not win (#5158).
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MA",
            Name: "Mastercard Incorporated",
            Cik: "0001141391"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        // The stale classless cover-page fact, last reported in the 2010 Q3 10-Q.
        db.Add(
            Fact(
                stock,
                concept,
                122_530_193m,
                new DateOnly(2010, 10, 27),
                new DateOnly(2010, 9, 30)
            )
        );
        // The current entity total, reported per share class in the latest 2026 filing.
        const string acc = "0001141391-26-000050";
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                900_000_000m,
                new(2026, 4, 30),
                new(2026, 4, 23),
                acc,
                "us-gaap:CommonClassAMember"
            )
        );
        db.Add(
            ClassFact(
                db,
                stock,
                concept,
                8_000_000m,
                new(2026, 4, 30),
                new(2026, 4, 23),
                acc,
                "ma:ClassBMember"
            )
        );
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var shares = await provider.GetCurrentSharesOutstanding(stock);

        shares.Should().Be(908_000_000);
    }

    [Theory]
    [InlineData("TwentyF")]
    [InlineData("TwentyFa")]
    [InlineData("FortyF")]
    [InlineData("FortyFa")]
    public async Task IsForeignPrivateIssuer_LatestSharesFactIsForeignAnnualForm_ReturnsTrue(
        string formValue
    )
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "LTM",
            Name: "Latam Airlines Group S.A.",
            Cik: "0001047716"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        // A foreign private issuer reports its ordinary-share cover-page count on a 20-F (or 40-F
        // for Canadian cross-listings), including amendments, never a 10-K.
        db.Add(
            Fact(
                stock,
                concept,
                574_215_983_709m,
                new DateOnly(2026, 4, 30),
                new DateOnly(2025, 12, 31),
                form: DocumentType.FromValue(formValue)
            )
        );
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var isForeign = await provider.IsForeignPrivateIssuer(stock);

        isForeign.Should().BeTrue();
    }

    [Fact]
    public async Task IsForeignPrivateIssuer_DomesticTenKFiler_ReturnsFalse()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "0000320193"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        db.Add(
            Fact(
                stock,
                concept,
                14_687_356_000m,
                new DateOnly(2026, 5, 1),
                new DateOnly(2026, 4, 26),
                form: DocumentType.TenK
            )
        );
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var isForeign = await provider.IsForeignPrivateIssuer(stock);

        isForeign.Should().BeFalse();
    }

    [Fact]
    public async Task IsForeignPrivateIssuer_NoSharesFacts_ReturnsFalse()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NEW",
            Name: "Freshly Listed Co",
            Cik: "0009999999"
        );
        db.Add(stock);
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var isForeign = await provider.IsForeignPrivateIssuer(stock);

        isForeign.Should().BeFalse();
    }

    [Fact]
    public async Task IsForeignPrivateIssuer_KeysOffLatestFiledFact()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "XYZ",
            Name: "Redomiciled Co",
            Cik: "0008888888"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        // An older 20-F must not win over the most-recently-filed 10-K — the gate keys off the same
        // latest-filed fact GetReportedSharesOutstanding reconciles against.
        db.Add(
            Fact(
                stock,
                concept,
                1_000_000m,
                new DateOnly(2024, 4, 30),
                new DateOnly(2023, 12, 31),
                form: DocumentType.TwentyF
            )
        );
        db.Add(
            Fact(
                stock,
                concept,
                2_000_000m,
                new DateOnly(2026, 2, 20),
                new DateOnly(2025, 12, 31),
                form: DocumentType.TenK
            )
        );
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var isForeign = await provider.IsForeignPrivateIssuer(stock);

        isForeign.Should().BeFalse();
    }

    [Fact]
    public async Task GetCurrentSharesOutstanding_UsGaapBalanceSheetPlaceholder_PrefersDeiPerClassSum()
    {
        await using var db = NewDb();
        // A multi-class filer (e.g. XNDU, BRUN) whose latest 10-Q reports the real count only per
        // share class via the dei cover-page tag, while the us-gaap balance-sheet
        // CommonStockSharesOutstanding line carries a nominal placeholder of 1 — filed the SAME day.
        // The placeholder must never be chosen as the entity total; the per-class cover-page sum is
        // authoritative, else SharesOutStanding is pinned to 1 and short interest % of shares explodes.
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BRUN",
            Name: "Boost Run Inc.",
            Cik: "0001999001"
        );
        var deiCoverPage = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        var usGaapBalanceSheet = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "CommonStockSharesOutstanding",
        };
        db.AddRange(stock, deiCoverPage, usGaapBalanceSheet);

        const string acc = "0001493152-26-026667";
        db.Add(
            ClassFact(
                db,
                stock,
                deiCoverPage,
                31_895_656m,
                new(2026, 6, 1),
                new(2026, 6, 1),
                acc,
                "us-gaap:CommonClassAMember"
            )
        );
        db.Add(
            ClassFact(
                db,
                stock,
                deiCoverPage,
                29_533_018m,
                new(2026, 6, 1),
                new(2026, 6, 1),
                acc,
                "us-gaap:CommonClassBMember"
            )
        );
        // The balance-sheet placeholder: consolidated (no class dimension), same filing date.
        db.Add(Fact(stock, usGaapBalanceSheet, 1m, new(2026, 6, 1), new(2026, 6, 1)));
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var shares = await provider.GetCurrentSharesOutstanding(stock);

        shares.Should().Be(61_428_674);
    }

    [Fact]
    public async Task GetCurrentSharesOutstanding_OnlyUsGaapBalanceSheetConsolidated_FallsBackToIt()
    {
        await using var db = NewDb();
        // An issuer that reports no dei cover-page count at all — only the us-gaap balance-sheet
        // CommonStockSharesOutstanding consolidated line. With no authoritative cover-page figure to
        // prefer, the balance-sheet count is the best available and must still be returned.
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OLD",
            Name: "Legacy Filer",
            Cik: "0007777001"
        );
        var usGaapBalanceSheet = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "CommonStockSharesOutstanding",
        };
        db.AddRange(stock, usGaapBalanceSheet);
        db.Add(Fact(stock, usGaapBalanceSheet, 5_000_000m, new(2026, 5, 1), new(2026, 4, 26)));
        await db.SaveChangesAsync();

        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

        var shares = await provider.GetCurrentSharesOutstanding(stock);

        shares.Should().Be(5_000_000);
    }

    [Fact]
    public async Task GetCurrentSharesOutstanding_UsesInjectedClockForEffectiveSplits()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "CLK",
            Name: "Clocked Split Co",
            Cik: "0007777002"
        );
        var cover = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, cover);
        db.Add(Fact(stock, cover, 10_000_000m, new(2026, 5, 1), new(2026, 4, 26)));
        db.Add(
            new StockSplit
            {
                EquityIssuerId = stock.Id,
                EffectiveDate = new(2026, 5, 15),
                Numerator = 2,
                Denominator = 1,
            }
        );
        await db.SaveChangesAsync();

        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(
            new DateTimeOffset(2026, 5, 14, 12, 0, 0, TimeSpan.Zero)
        );
        var provider = new SharesOutstandingProvider(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db),
            clock
        );

        provider.CurrentUtcDay().Should().Be(new DateOnly(2026, 5, 14));
        (await provider.GetCurrentSharesOutstanding(stock)).Should().Be(10_000_000);

        clock.Advance(TimeSpan.FromDays(1));
        provider.CurrentUtcDay().Should().Be(new DateOnly(2026, 5, 15));
        (await provider.GetCurrentSharesOutstanding(stock)).Should().Be(20_000_000);
    }

    // Fastly's 10-Q of 4 November 2026 counted its shares on 23 October; the 10-K/A it filed six days
    // later repeated the count of 13 February. An amendment of the latest report itself still wins.
    [Theory]
    [InlineData("2026-02-13", 161_200_000)]
    [InlineData("2026-10-23", 151_800_000)]
    [InlineData("2026-11-06", 151_800_000)]
    public async Task GetCurrentSharesOutstanding_AnAmendmentFiledLast_WinsOnlyWhenItsCountIsNotOlder(
        string amendedAsOf,
        long expected
    )
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "FSLY",
            Name: "Fastly",
            Cik: "0001517413"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        db.AddRange(
            Fact(
                stock,
                concept,
                161_200_000m,
                new DateOnly(2026, 11, 4),
                new DateOnly(2026, 10, 23)
            ),
            Fact(
                stock,
                concept,
                151_800_000m,
                new DateOnly(2026, 11, 10),
                DateOnly.Parse(amendedAsOf, CultureInfo.InvariantCulture),
                form: DocumentType.TenKa
            )
        );
        await db.SaveChangesAsync();

        (await Provider(db).GetCurrentSharesOutstanding(stock)).Should().Be(expected);
    }

    [Theory]
    [InlineData("2026-02-13", 110_000_000)]
    [InlineData("2026-10-23", 95_000_000)]
    public async Task GetCurrentSharesOutstanding_AnAmendmentStatesOneCountPerClass_FollowsTheSameRule(
        string amendedAsOf,
        long expected
    )
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "DUAL",
            Name: "Dual Class",
            Cik: "0000000042"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        var asOf = DateOnly.Parse(amendedAsOf, CultureInfo.InvariantCulture);
        foreach (
            var (member, quarterly, amended) in new[]
            {
                ("us-gaap:CommonClassAMember", 100_000_000m, 90_000_000m),
                ("us-gaap:CommonClassBMember", 10_000_000m, 5_000_000m),
            }
        )
        {
            db.Add(
                ClassFact(
                    db,
                    stock,
                    concept,
                    quarterly,
                    new DateOnly(2026, 11, 4),
                    new DateOnly(2026, 10, 23),
                    "QUARTER",
                    member
                )
            );
            var fact = ClassFact(
                db,
                stock,
                concept,
                amended,
                new DateOnly(2026, 11, 10),
                asOf,
                "AMENDED",
                member
            );
            fact.Form = DocumentType.TenKa;
            db.Add(fact);
        }
        await db.SaveChangesAsync();

        (await Provider(db).GetCurrentSharesOutstanding(stock)).Should().Be(expected);
    }

    // Atacama's 10-Q/A of 2017 corrected the count of its own 10-Q and dated it five days earlier.
    [Theory]
    [InlineData("2026-09-30", 226_000_000)]
    [InlineData("2026-06-30", 141_900_000)]
    public async Task GetCurrentSharesOutstanding_AnAmendmentOfTheSamePeriod_CorrectsItsReport(
        string amendedPeriod,
        long expected
    )
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ACRL",
            Name: "Atacama",
            Cik: "0000000043"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.Dei,
            Tag = "EntityCommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        var report = Fact(
            stock,
            concept,
            141_900_000m,
            new DateOnly(2026, 11, 16),
            new DateOnly(2026, 11, 14)
        );
        var amendment = Fact(
            stock,
            concept,
            226_000_000m,
            new DateOnly(2026, 11, 20),
            new DateOnly(2026, 11, 9),
            form: DocumentType.TenQa
        );
        report.Document = Filing(stock, report, new DateOnly(2026, 9, 30));
        amendment.Document = Filing(
            stock,
            amendment,
            DateOnly.Parse(amendedPeriod, CultureInfo.InvariantCulture)
        );
        db.AddRange(report, amendment);
        await db.SaveChangesAsync();

        (await Provider(db).GetCurrentSharesOutstanding(stock)).Should().Be(expected);
    }

    // Bird Global has no cover-page count, and its 10-Q states the 100 shares of the shell it merged with.
    [Fact]
    public async Task GetCurrentSharesOutstanding_OnlyBalanceSheetCounts_KeepsTheLatestFiling()
    {
        await using var db = NewDb();
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BRDS",
            Name: "Bird Global",
            Cik: "0001861449"
        );
        var concept = new FinancialConcept
        {
            Taxonomy = FactTaxonomy.UsGaap,
            Tag = "CommonStockSharesOutstanding",
        };
        db.AddRange(stock, concept);
        db.AddRange(
            Fact(stock, concept, 100m, new DateOnly(2021, 11, 15), new DateOnly(2021, 9, 30)),
            Fact(
                stock,
                concept,
                47_713_169m,
                new DateOnly(2022, 5, 12),
                new DateOnly(2020, 12, 31),
                form: DocumentType.TenKa
            )
        );
        await db.SaveChangesAsync();

        (await Provider(db).GetCurrentSharesOutstanding(stock)).Should().Be(47_713_169);
    }

    private static Document Filing(EquityIssuer stock, FinancialFact fact, DateOnly period) =>
        new()
        {
            EquityIssuerId = stock.Id,
            DocumentType = fact.Form,
            ReportingDate = fact.FiledDate,
            ReportingForDate = period,
            AccessionNumber = fact.AccessionNumber,
            Content = new Equibles.Media.Data.Models.File
            {
                Name = "filing",
                Extension = "htm",
                ContentType = "text/html",
            },
        };

    private static SharesOutstandingProvider Provider(EquiblesFinancialDbContext db) =>
        new(
            new FinancialFactRepository(db),
            new FinancialConceptRepository(db),
            new StockSplitRepository(db)
        );

    private static FinancialFact ClassFact(
        EquiblesFinancialDbContext db,
        EquityIssuer stock,
        FinancialConcept concept,
        decimal value,
        DateOnly filed,
        DateOnly asOf,
        string accession,
        string member,
        string axis = "us-gaap:StatementClassOfStockAxis"
    )
    {
        var fact = new FinancialFact
        {
            EquityIssuerId = stock.Id,
            FinancialConceptId = concept.Id,
            Unit = "shares",
            PeriodType = FactPeriodType.Instant,
            PeriodStart = asOf,
            PeriodEnd = asOf,
            Value = value,
            FiscalYear = asOf.Year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = DocumentType.TenQ,
            FiledDate = filed,
            AccessionNumber = accession,
            DimensionsKey = Equibles.TestSupport.FinancialDimensionSeed.Key(db, (axis, member)),
        };
        return fact;
    }

    private static FinancialFact Fact(
        EquityIssuer stock,
        FinancialConcept concept,
        decimal value,
        DateOnly filed,
        DateOnly asOf,
        string dimensionsKey = "",
        DocumentType form = null
    ) =>
        new()
        {
            EquityIssuerId = stock.Id,
            FinancialConceptId = concept.Id,
            Unit = "shares",
            PeriodType = FactPeriodType.Instant,
            PeriodStart = asOf,
            PeriodEnd = asOf,
            Value = value,
            FiscalYear = asOf.Year,
            FiscalPeriod = SecFiscalPeriod.FullYear,
            Form = form ?? DocumentType.TenQ,
            FiledDate = filed,
            AccessionNumber = $"ACC-{Guid.NewGuid():N}"[..20],
            DimensionsKey = dimensionsKey,
        };
}
