using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Repositories;
using Equibles.Finra.BusinessLogic;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Mcp.Tools;
using Equibles.Finra.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Repositories;
using Equibles.Sec.Repositories;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class ShortDataToolsGetShortSqueezeScoresTests : ParadeDbMcpTestBase
{
    private ShortDataTools Sut() =>
        new(
            new DailyShortVolumeRepository(DbContext),
            new ShortInterestRepository(DbContext),
            new EquityIssuerRepository(DbContext),
            new ShortSqueezeScoreManager(
                new ShortInterestRepository(DbContext),
                new DailyShortVolumeRepository(DbContext),
                new EquityIssuerRepository(DbContext),
                new StockSplitRepository(DbContext),
                new FailToDeliverRepository(DbContext),
                new EquityDailyStockPriceRepository(DbContext),
                []
            ),
            new StockSplitRepository(DbContext),
            new MemoryCache(new MemoryCacheOptions()),
            estimateSources: [],
            ErrorManager,
            NullLogger<ShortDataTools>()
        );

    public ShortDataToolsGetShortSqueezeScoresTests(ParadeDbFixture fixture)
        : base(fixture) { }

    // The tool renders the scored universe highest-composite first, anchored to the
    // latest settlement date, and says so plainly when nothing is scored.
    [Fact]
    public async Task GetShortSqueezeScores_RanksScoredStocksHighestFirst()
    {
        var settlement = new DateOnly(2026, 4, 15);
        EquityIssuer hot = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "HOT",
            Name: "Hot Corp",
            Cik: "0000000101",
            SharesOutStanding: 1_000_000
        );
        EquityIssuer cold = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "COLD",
            Name: "Cold Corp",
            Cik: "0000000102",
            SharesOutStanding: 1_000_000
        );
        DbContext.Set<EquityIssuer>().AddRange(hot, cold);
        DbContext
            .Set<ShortInterest>()
            .AddRange(
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            hot,
                            hot.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = hot.Presentation.Listing.Ticker,
                    SettlementDate = settlement,
                    CurrentShortPosition = 300_000,
                    DaysToCover = 8m,
                },
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            cold,
                            cold.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = cold.Presentation.Listing.Ticker,
                    SettlementDate = settlement,
                    CurrentShortPosition = 50_000,
                    DaysToCover = 1m,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortSqueezeScores();

        result.Should().Contain("settlement 2026-04-15");
        result
            .IndexOf("| 1 | HOT |")
            .Should()
            .BeGreaterThan(0, "the harder-shorted stock ranks first");
        result.IndexOf("| 2 | COLD |").Should().BeGreaterThan(result.IndexOf("| 1 | HOT |"));
        result.Should().Contain("30.0");

        var byId = await Sut().GetShortSqueezeScores(ticker: $"{hot.Presentation.Listing.Id}");

        byId.Should().StartWith("# Short-squeeze score — HOT (Hot Corp)");
        byId.Should().Contain("rank 1 of 2 scored stocks");
    }

    // The score is a company's, so a sibling line has none, whether it is named by ticker or by ID.
    [Fact]
    public async Task GetShortSqueezeScores_IdOfASiblingLine_IsRefused()
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MAIN",
            Name: "Two lines",
            Cik: "0000000198",
            SecondaryTickers: ["SIDE"]
        );
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        var side = issuer
            .Securities.SelectMany(security => security.Listings)
            .Single(listing => listing.Ticker == "SIDE");

        var result = await Sut().GetShortSqueezeScores(ticker: $"{side.Id}");

        result.Should().Contain("is computed for a company's main listing only");
    }

    [Fact]
    public async Task GetShortSqueezeScores_NoData_SaysSo()
    {
        var result = await Sut().GetShortSqueezeScores();

        result.Should().Contain("No short-squeeze scores available");
    }

    [Fact]
    public async Task GetShortSqueezeScores_SecondaryTicker_IsRefusedBeforeEmptyUniverse()
    {
        DbContext
            .Set<EquityIssuer>()
            .Add(
                Equibles.TestSupport.EquityIssuerSeed.Create(
                    Ticker: "AAXJ",
                    Name: "iShares Trust",
                    Cik: "0000000199",
                    SecondaryTickers: ["SOXX"]
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortSqueezeScores(ticker: "SOXX");

        result.Should().Contain("No short-squeeze score model is available for SOXX");
        result.Should().Contain("raw FINRA series is listing-specific");
        result
            .Should()
            .Contain("issuer-level shares outstanding and primary-listing market factors");
        result.Should().NotContain("No short-squeeze scores available");
    }

    // The raw board is dominated by untradeable micro-caps; the liquidity gates must
    // drop them from the view (nulls fail an active gate) while leaving the scored
    // universe — and therefore every score — untouched.
    [Fact]
    public async Task GetShortSqueezeScores_MinMarketCap_DropsMicroCapsAndUnknowns()
    {
        var settlement = new DateOnly(2026, 4, 15);
        EquityIssuer large = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BIG",
            Name: "Big Corp",
            Cik: "0000000201",
            SharesOutStanding: 100_000_000,
            MarketCapitalization: 5_000_000_000
        );
        EquityIssuer micro = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "TINY",
            Name: "Tiny Bio",
            Cik: "0000000202",
            SharesOutStanding: 1_000_000,
            MarketCapitalization: 50_000_000
        );
        EquityIssuer unknown = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "NOCAP",
            Name: "No Cap Corp",
            Cik: "0000000203",
            SharesOutStanding: 1_000_000
        );
        DbContext.Set<EquityIssuer>().AddRange(large, micro, unknown);
        DbContext
            .Set<ShortInterest>()
            .AddRange(
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            large,
                            large.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = large.Presentation.Listing.Ticker,
                    SettlementDate = settlement,
                    CurrentShortPosition = 10_000_000,
                    AverageDailyVolume = 2_000_000,
                    DaysToCover = 5m,
                },
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            micro,
                            micro.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = micro.Presentation.Listing.Ticker,
                    SettlementDate = settlement,
                    CurrentShortPosition = 400_000,
                    DaysToCover = 20m,
                },
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            unknown,
                            unknown.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = unknown.Presentation.Listing.Ticker,
                    SettlementDate = settlement,
                    CurrentShortPosition = 300_000,
                    DaysToCover = 15m,
                }
            );
        await DbContext.SaveChangesAsync();

        var unfiltered = await Sut().GetShortSqueezeScores();
        var filtered = await Sut().GetShortSqueezeScores(minMarketCap: 300_000_000);

        unfiltered.Should().Contain("TINY").And.Contain("NOCAP").And.Contain("BIG");
        filtered.Should().Contain("BIG");
        filtered.Should().NotContain("TINY", "a $50M cap fails the $300M floor");
        filtered.Should().NotContain("NOCAP", "an unknown market cap fails an active gate");

        // Liquidity context renders: $5B cap and ~$100M/day (2M shares × $50 implied).
        filtered.Should().Contain("$5B");
        filtered.Should().Contain("$100M");
    }

    [Fact]
    public async Task GetShortSqueezeScores_MinDollarVolume_NothingClears_ExplainsInsteadOfEmptyTable()
    {
        var settlement = new DateOnly(2026, 4, 15);
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "THIN",
            Name: "Thinly Traded Corp",
            Cik: "0000000204",
            SharesOutStanding: 1_000_000,
            MarketCapitalization: 10_000_000
        );
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext
            .Set<ShortInterest>()
            .Add(
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            stock,
                            stock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = stock.Presentation.Listing.Ticker,
                    SettlementDate = settlement,
                    CurrentShortPosition = 100_000,
                    AverageDailyVolume = 10_000,
                    DaysToCover = 10m,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortSqueezeScores(minDollarVolume: 5_000_000);

        result.Should().Contain("No scored stocks clear the requested liquidity floor");
    }

    // The single-ticker lookup answers "does MY stock look squeeze-prone": the score,
    // its rank within the scored universe, and the factor breakdown — data the board
    // only exposes for the top of the ranking.
    [Fact]
    public async Task GetShortSqueezeScores_Ticker_RendersScoreCardWithUniverseRank()
    {
        var settlement = new DateOnly(2026, 4, 15);
        EquityIssuer hot = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "HOT",
            Name: "Hot Corp",
            Cik: "0000000301",
            SharesOutStanding: 1_000_000
        );
        EquityIssuer cold = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "COLD",
            Name: "Cold Corp",
            Cik: "0000000302",
            SharesOutStanding: 1_000_000
        );
        DbContext.Set<EquityIssuer>().AddRange(hot, cold);
        DbContext
            .Set<ShortInterest>()
            .AddRange(
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            hot,
                            hot.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = hot.Presentation.Listing.Ticker,
                    SettlementDate = settlement,
                    CurrentShortPosition = 300_000,
                    DaysToCover = 8m,
                },
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            cold,
                            cold.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = cold.Presentation.Listing.Ticker,
                    SettlementDate = settlement,
                    CurrentShortPosition = 50_000,
                    DaysToCover = 1m,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortSqueezeScores(ticker: "cold");

        result.Should().Contain("Short-squeeze score — COLD (Cold Corp)");
        result.Should().Contain("rank 2 of 2 scored stocks");
        // Invariant "P1" renders a space before the percent sign.
        result.Should().Contain("Short interest: 5.0 % of shares outstanding");
        result.Should().Contain("settlement 2026-04-15");
    }

    [Fact]
    public async Task GetShortSqueezeScores_TickerNotScored_ExplainsWhy()
    {
        var settlement = new DateOnly(2026, 4, 15);
        EquityIssuer scored = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "HOT",
            Name: "Hot Corp",
            Cik: "0000000303",
            SharesOutStanding: 1_000_000
        );
        EquityIssuer unscored = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "QUIET",
            Name: "Quiet Corp",
            Cik: "0000000304",
            SharesOutStanding: 1_000_000
        );
        DbContext.Set<EquityIssuer>().AddRange(scored, unscored);
        DbContext
            .Set<ShortInterest>()
            .Add(
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            scored,
                            scored.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = scored.Presentation.Listing.Ticker,
                    SettlementDate = settlement,
                    CurrentShortPosition = 300_000,
                    DaysToCover = 8m,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortSqueezeScores(ticker: "QUIET");

        result.Should().Contain("QUIET is not in the scored universe at settlement 2026-04-15");
    }

    // A SIC-6221 commodity/currency trust registers "units" on its 12(b) cover exactly
    // like an MLP, but its creatable units cannot be squeezed — the authoritative
    // (Units, SIC 6221) pair must keep it off the board while the MLP stays ranked.
    [Fact]
    public async Task GetShortSqueezeScores_CommodityTrustUnits_ExcludedWhileMlpUnitsRank()
    {
        var settlement = new DateOnly(2026, 4, 15);
        EquityIssuer mlp = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "MLP",
            Name: "Pipeline Partners LP",
            Cik: "0000000305",
            SharesOutStanding: 1_000_000,
            ListedSecurityType: ListedSecurityType.Units,
            Sic: "4922"
        );
        EquityIssuer trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "FXZ",
            Name: "CurrencyShares Test Trust",
            Cik: "0000000306",
            SharesOutStanding: 1_000_000,
            ListedSecurityType: ListedSecurityType.Units,
            Sic: "6221"
        );
        DbContext.Set<EquityIssuer>().AddRange(mlp, trust);
        DbContext
            .Set<ShortInterest>()
            .AddRange(
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            mlp,
                            mlp.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = mlp.Presentation.Listing.Ticker,
                    SettlementDate = settlement,
                    CurrentShortPosition = 200_000,
                    DaysToCover = 5m,
                },
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            trust,
                            trust.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = trust.Presentation.Listing.Ticker,
                    SettlementDate = settlement,
                    CurrentShortPosition = 300_000,
                    DaysToCover = 9m,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortSqueezeScores();

        result.Should().Contain("MLP", "MLP common units are genuine operating equity");
        result.Should().NotContain("FXZ", "trust units are created/redeemed at NAV — no squeeze");
    }

    [Fact]
    public async Task GetShortSqueezeScores_OffsetPaging_TiedScoresSplitCleanlyAcrossPages()
    {
        // Four identical stocks score identically, so only the manager's ticker tiebreak
        // orders the board — exactly where a partial order would repeat or skip rows
        // between offset pages. Ranks must stay ABSOLUTE across pages.
        var settlement = new DateOnly(2026, 4, 15);
        foreach (
            var (ticker, cik) in new[]
            {
                ("AAA", "0000000301"),
                ("BBB", "0000000302"),
                ("CCC", "0000000303"),
                ("DDD", "0000000304"),
            }
        )
        {
            EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: ticker,
                Name: $"{ticker} Corp",
                Cik: cik,
                SharesOutStanding: 1_000_000
            );
            DbContext.Set<EquityIssuer>().Add(stock);
            DbContext
                .Set<ShortInterest>()
                .Add(
                    new ShortInterest
                    {
                        EquityListingId = Equibles
                            .TestSupport.NativeListingSeed.ForStock(
                                DbContext,
                                stock,
                                stock.Presentation.Listing.Ticker
                            )
                            .Id,
                        ListedTicker = stock.Presentation.Listing.Ticker,
                        SettlementDate = settlement,
                        CurrentShortPosition = 300_000,
                        DaysToCover = 8m,
                    }
                );
        }
        await DbContext.SaveChangesAsync();

        var page1 = await Sut().GetShortSqueezeScores(maxResults: 2);
        var page2 = await Sut().GetShortSqueezeScores(maxResults: 2, offset: 2);

        page1.Should().Contain("| 1 | AAA |").And.Contain("| 2 | BBB |");
        page1.Should().NotContain("CCC").And.NotContain("DDD");
        page2.Should().Contain("| 3 | CCC |").And.Contain("| 4 | DDD |");
        page2.Should().NotContain("| 1 |").And.NotContain("AAA").And.NotContain("BBB");
        page2.Should().Contain("Showing results 3-4 of 4 (the last page).");
    }
}
