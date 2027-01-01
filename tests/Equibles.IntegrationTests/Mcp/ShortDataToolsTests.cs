using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Finra.BusinessLogic;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Mcp.Tools;
using Equibles.Finra.Repositories;
using Equibles.IntegrationTests.Helpers;
using Equibles.Prices.Repositories;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Equibles.IntegrationTests.Mcp;

[Collection(ParadeDbCollection.Name)]
public class ShortDataToolsTests : ParadeDbMcpTestBase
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

    public ShortDataToolsTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private static EquityIssuer GmeStock() =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "GME",
            Name: "GameStop Corp",
            Cik: "0001326380"
        );

    private static EquityIssuer AmcStock() =>
        Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AMC",
            Name: "AMC Entertainment",
            Cik: "0001411579"
        );

    // ── GetShortVolume ───────────────────────────────────────────────────

    [Fact]
    public async Task GetShortVolume_UnknownSplit_PublishesReportedCountsWithTheirBasis()
    {
        var stock = GmeStock();
        DbContext.Add(stock);
        DbContext.Add(
            new DailyShortVolume
            {
                Listing = stock.Presentation.Listing,
                ListedTicker = "GME",
                Date = new DateOnly(2026, 4, 1),
                ShortVolume = 1000,
                TotalVolume = 2000,
                Market = "ALL",
            }
        );
        DbContext.Add(
            new StockSplit
            {
                Issuer = stock,
                EffectiveDate = new DateOnly(2026, 4, 2),
                Numerator = 2,
                Denominator = 1,
            }
        );
        await DbContext.SaveChangesAsync();
        var result = await Sut().GetShortVolume("GME", "2026-04-01", "2026-04-30");
        result.Should().Contain("as reported on each date");
        result.Should().Contain("1,000");
        result.Should().NotContain("restated onto today's split basis");
    }

    [Fact]
    public async Task GetShortVolume_UnknownTicker_ReturnsStockNotFoundMessage()
    {
        // ShortDataTools must short-circuit when the ticker doesn't match any stock —
        // otherwise the subsequent GetHistoryByStock(null) call dereferences the missing
        // entity and the tool returns the generic McpToolExecutor error, masking the real
        // user-facing "stock not found" feedback. Pin the early-return path.
        var result = await Sut().GetShortVolume("ZZZZ");

        result.Should().Be("Stock 'ZZZZ' not found.");
    }

    [Fact]
    public async Task GetShortVolume_StockWithoutData_SaysNoHistoryIsStored()
    {
        DbContext.Set<EquityIssuer>().Add(GmeStock());
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetShortVolume("GME", startDate: "2026-04-01", endDate: "2026-04-30");

        result.Should().Be("No FINRA short volume history is stored for GME.");
    }

    // Both claimants come from PostgreSQL with the IDs that read them, so the reply is enough to ask again.
    [Fact]
    public async Task GetShortVolume_TickerOfTwoCompanies_NamesTheIdsThatReadEach()
    {
        EquityIssuer first = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "DUP",
            Name: "First owner",
            Cik: "0000005001"
        );
        EquityIssuer second = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "OTHR",
            Name: "Second owner",
            Cik: "0000005002",
            ReferenceTickers: ["DUP"]
        );
        DbContext.AddRange(first, second);
        DbContext.Add(ShortVolume(first, new DateOnly(2026, 4, 1), 1_234, 5_000));
        await DbContext.SaveChangesAsync();
        var id = first.Presentation.Listing.Id;

        var ambiguous = await Sut().GetShortVolume("DUP");
        var byId = await Sut().GetShortVolume(id.ToString(), "2026-04-01", "2026-04-30");

        ambiguous
            .Should()
            .StartWith("Listed security 'DUP' is ambiguous. Name the listing by its ID: ")
            .And.Contain($"First owner (DUP), active, listing ID {id}")
            .And.Contain("Second owner (DUP), active, listing ID ");
        byId.Should().Contain("| 2026-04-01 | 1,234 |");
    }

    [Fact]
    public async Task GetShortInterest_VenueSymbolOfTwoLines_NamesBothSpellings()
    {
        foreach (var (mic, name) in new[] { ("XMLI", "Access line"), ("ALXP", "Growth line") })
        {
            EquityIssuer issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "DUP",
                Name: name,
                MarketCountryCode: "FR",
                MarketIdentifierCode: mic,
                IdentityState: EquityIdentityState.Verified,
                TradingCurrency: "EUR",
                QuoteUnitMultiplier: 1m
            );
            issuer.Presentation.Listing.IdentitySourceUrl = "https://example.test/directory";
            DbContext.Add(issuer);
        }
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterest("XPAR:DUP");

        result
            .Should()
            .Be(
                "Listing 'XPAR:DUP' is ambiguous. Pass the MIC:TICKER spelling of the one you mean: "
                    + "ALXP:DUP (Growth line); XMLI:DUP (Access line)."
            );
    }

    [Fact]
    public async Task GetShortVolume_SecondaryListing_DoesNotReturnPrimarySeries()
    {
        EquityIssuer stock = GmeStock();
        Equibles.TestSupport.EquityIssuerSeed.SetSecondaryTickers(stock, ["GME-A"]);
        DbContext.Add(stock);
        DbContext.Add(
            new DailyShortVolume
            {
                EquityListingId = Equibles
                    .TestSupport.NativeListingSeed.ForStock(
                        DbContext,
                        stock,
                        stock.Presentation.Listing.Ticker
                    )
                    .Id,
                ListedTicker = stock.Presentation.Listing.Ticker,
                Date = DateOnly.FromDateTime(DateTime.UtcNow),
                ShortVolume = 100,
                TotalVolume = 200,
            }
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortVolume("GME-A");

        result.Should().Be("No FINRA short volume history is stored for GME-A.");
        result.Should().NotContain("100");
    }

    [Fact]
    public async Task GetShortVolume_StockWithData_RendersAscendingTable()
    {
        EquityIssuer stock = GmeStock();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext
            .Set<DailyShortVolume>()
            .AddRange(
                new DailyShortVolume
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            stock,
                            stock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = stock.Presentation.Listing.Ticker,
                    Date = new DateOnly(2026, 4, 1),
                    ShortVolume = 1_000_000,
                    ShortExemptVolume = 50_000,
                    TotalVolume = 2_500_000,
                    Market = "ALL",
                },
                new DailyShortVolume
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            stock,
                            stock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = stock.Presentation.Listing.Ticker,
                    Date = new DateOnly(2026, 4, 2),
                    ShortVolume = 1_500_000,
                    ShortExemptVolume = 75_000,
                    TotalVolume = 3_000_000,
                    Market = "ALL",
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetShortVolume("GME", startDate: "2026-03-01", endDate: "2026-04-30");

        result.Should().Contain("Daily short volume for GME (GameStop Corp)");
        result.Should().Contain("2026-04-01");
        result.Should().Contain("2026-04-02");
        result.Should().Contain("1,000,000");
        // ShortVolume / TotalVolume = 1,000,000 / 2,500,000 = 0.40 → "40.0%"
        result.Should().Contain("40.0%");
        // Ascending render order in the body of the table.
        result.IndexOf("2026-04-01").Should().BeLessThan(result.IndexOf("2026-04-02"));
    }

    [Fact]
    public async Task GetShortVolume_ComputesShortPercentageCorrectly()
    {
        EquityIssuer stock = GmeStock();
        DbContext.Set<EquityIssuer>().Add(stock);
        DbContext
            .Set<DailyShortVolume>()
            .Add(
                new DailyShortVolume
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            stock,
                            stock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = stock.Presentation.Listing.Ticker,
                    Date = new DateOnly(2026, 4, 1),
                    ShortVolume = 750_000,
                    ShortExemptVolume = 25_000,
                    TotalVolume = 1_000_000,
                    Market = "ALL",
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetShortVolume("GME", startDate: "2026-03-01", endDate: "2026-04-30");

        result.Should().Contain("75.0%");
    }

    [Fact]
    public async Task GetShortVolume_MaxResultsLimitsRows()
    {
        EquityIssuer stock = GmeStock();
        DbContext.Set<EquityIssuer>().Add(stock);
        var days = Enumerable
            .Range(1, 5)
            .Select(i => new DailyShortVolume
            {
                EquityListingId = Equibles
                    .TestSupport.NativeListingSeed.ForStock(
                        DbContext,
                        stock,
                        stock.Presentation.Listing.Ticker
                    )
                    .Id,
                ListedTicker = stock.Presentation.Listing.Ticker,
                Date = new DateOnly(2026, 4, i),
                ShortVolume = 1_000_000,
                ShortExemptVolume = 0,
                TotalVolume = 2_000_000,
                Market = "ALL",
            });
        DbContext.Set<DailyShortVolume>().AddRange(days);
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetShortVolume("GME", startDate: "2026-04-01", endDate: "2026-04-30", maxResults: 2);

        // Newest two retained, then re-ordered ascending in render.
        result.Should().Contain("2026-04-04");
        result.Should().Contain("2026-04-05");
        result.Should().NotContain("2026-04-03");
    }

    [Fact]
    public async Task GetShortVolume_TrimsAndUppercasesTicker()
    {
        DbContext.Set<EquityIssuer>().Add(GmeStock());
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortVolume("  gme  ");

        result.Should().NotContain("not found");
    }

    // ── GetShortInterest ─────────────────────────────────────────────────

    [Fact]
    public async Task GetShortInterest_UnknownTicker_ReturnsStockNotFoundMessage()
    {
        var result = await Sut().GetShortInterest("ZZZZ");

        result.Should().Be("Stock 'ZZZZ' not found.");
    }

    [Fact]
    public async Task GetShortInterest_SecondaryListing_DoesNotReturnPrimarySeries()
    {
        EquityIssuer stock = GmeStock();
        Equibles.TestSupport.EquityIssuerSeed.SetSecondaryTickers(stock, ["GME-A"]);
        DbContext.Add(stock);
        DbContext.Add(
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
                SettlementDate = DateOnly.FromDateTime(DateTime.UtcNow),
                CurrentShortPosition = 100,
            }
        );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterest("GME-A");

        result.Should().Contain("No short interest data found for GME-A");
        result.Should().NotContain("100");
    }

    [Fact]
    public async Task GetShortInterest_StockWithData_RendersTable()
    {
        EquityIssuer stock = GmeStock();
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
                    SettlementDate = new DateOnly(2026, 3, 15),
                    CurrentShortPosition = 50_000_000,
                    PreviousShortPosition = 45_000_000,
                    ChangeInShortPosition = 5_000_000,
                    AverageDailyVolume = 10_000_000,
                    DaysToCover = 5.0m,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetShortInterest("GME", startDate: "2026-01-01", endDate: "2026-04-30");

        result.Should().Contain("Short interest for GME (GameStop Corp)");
        result.Should().Contain("2026-03-15");
        result.Should().Contain("50,000,000");
        result.Should().Contain("+5,000,000"); // Positive sign rendered explicitly.
        result.Should().Contain("5.0");
    }

    [Fact]
    public async Task GetShortInterest_NegativeChange_RendersWithoutPlusSign()
    {
        EquityIssuer stock = GmeStock();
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
                    SettlementDate = new DateOnly(2026, 3, 15),
                    CurrentShortPosition = 40_000_000,
                    PreviousShortPosition = 45_000_000,
                    ChangeInShortPosition = -5_000_000,
                    DaysToCover = 4.0m,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut()
            .GetShortInterest("GME", startDate: "2026-01-01", endDate: "2026-04-30");

        result.Should().Contain("-5,000,000");
        result.Should().NotContain("+-5"); // Make sure we didn't double-sign.
    }

    [Fact]
    public async Task GetShortInterest_NullDaysToCover_RendersEmDash()
    {
        EquityIssuer stock = GmeStock();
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
                    SettlementDate = new DateOnly(2026, 3, 15),
                    CurrentShortPosition = 1_000,
                    ChangeInShortPosition = 0,
                    DaysToCover = null,
                    AverageDailyVolume = null,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterest("GME");

        result.Should().Contain("| — | — |");
    }

    // ── GetShortInterestSnapshot ─────────────────────────────────────────

    [Fact]
    public async Task GetShortInterestSnapshot_NoData_ReturnsEmptyMessage()
    {
        var result = await Sut().GetShortInterestSnapshot();

        result.Should().Be("No short interest data available.");
    }

    [Fact]
    public async Task GetShortInterestSnapshot_RanksByDaysToCoverDescending()
    {
        EquityIssuer gme = GmeStock();
        EquityIssuer amc = AmcStock();
        DbContext.Set<EquityIssuer>().AddRange(gme, amc);
        var snapshotDate = new DateOnly(2026, 3, 15);
        DbContext
            .Set<ShortInterest>()
            .AddRange(
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            gme,
                            gme.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = gme.Presentation.Listing.Ticker,
                    SettlementDate = snapshotDate,
                    CurrentShortPosition = 50_000_000,
                    ChangeInShortPosition = 1_000_000,
                    AverageDailyVolume = 5_000_000,
                    DaysToCover = 8.0m,
                },
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            amc,
                            amc.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = amc.Presentation.Listing.Ticker,
                    SettlementDate = snapshotDate,
                    CurrentShortPosition = 30_000_000,
                    ChangeInShortPosition = 500_000,
                    AverageDailyVolume = 10_000_000,
                    DaysToCover = 3.0m,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterestSnapshot();

        result.Should().Contain($"settlement date {snapshotDate:yyyy-MM-dd}");
        result.IndexOf("GME").Should().BeLessThan(result.IndexOf("AMC"));
    }

    [Fact]
    public async Task GetShortInterestSnapshot_MinDaysToCoverFiltersResults()
    {
        EquityIssuer gme = GmeStock();
        EquityIssuer amc = AmcStock();
        DbContext.Set<EquityIssuer>().AddRange(gme, amc);
        DbContext
            .Set<ShortInterest>()
            .AddRange(
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            gme,
                            gme.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = gme.Presentation.Listing.Ticker,
                    SettlementDate = new DateOnly(2026, 3, 15),
                    CurrentShortPosition = 1_000,
                    ChangeInShortPosition = 0,
                    AverageDailyVolume = 100_000,
                    DaysToCover = 8.0m,
                },
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            amc,
                            amc.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = amc.Presentation.Listing.Ticker,
                    SettlementDate = new DateOnly(2026, 3, 15),
                    CurrentShortPosition = 1_000,
                    ChangeInShortPosition = 0,
                    AverageDailyVolume = 200_000,
                    DaysToCover = 2.0m,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterestSnapshot(minDaysToCover: 5.0m);

        result.Should().Contain("GME");
        result.Should().NotContain("AMC");
    }

    [Fact]
    public async Task GetShortInterestSnapshot_ExcludesZeroVolumeStocks()
    {
        EquityIssuer gme = GmeStock();
        EquityIssuer pennyStock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BLNC",
            Name: "Penny Corp",
            Cik: "0009999999"
        );
        DbContext.Set<EquityIssuer>().AddRange(gme, pennyStock);
        var snapshotDate = new DateOnly(2026, 3, 15);
        DbContext
            .Set<ShortInterest>()
            .AddRange(
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            gme,
                            gme.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = gme.Presentation.Listing.Ticker,
                    SettlementDate = snapshotDate,
                    CurrentShortPosition = 50_000_000,
                    ChangeInShortPosition = 1_000_000,
                    AverageDailyVolume = 5_000_000,
                    DaysToCover = 8.0m,
                },
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            pennyStock,
                            pennyStock.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = pennyStock.Presentation.Listing.Ticker,
                    SettlementDate = snapshotDate,
                    CurrentShortPosition = 1,
                    ChangeInShortPosition = 0,
                    AverageDailyVolume = 0,
                    DaysToCover = 1000.0m,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterestSnapshot();

        result.Should().Contain("GME");
        result.Should().NotContain("BLNC");
    }

    [Fact]
    public async Task GetShortInterestSnapshot_UsesOnlyLatestSettlementDate()
    {
        EquityIssuer gme = GmeStock();
        DbContext.Set<EquityIssuer>().Add(gme);
        DbContext
            .Set<ShortInterest>()
            .AddRange(
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            gme,
                            gme.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = gme.Presentation.Listing.Ticker,
                    SettlementDate = new DateOnly(2026, 2, 28),
                    CurrentShortPosition = 99_999,
                    ChangeInShortPosition = 0,
                    AverageDailyVolume = 5_000_000,
                    DaysToCover = 7.0m,
                },
                new ShortInterest
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            DbContext,
                            gme,
                            gme.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = gme.Presentation.Listing.Ticker,
                    SettlementDate = new DateOnly(2026, 3, 15),
                    CurrentShortPosition = 100_000,
                    ChangeInShortPosition = 0,
                    AverageDailyVolume = 5_000_000,
                    DaysToCover = 8.0m,
                }
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetShortInterestSnapshot();

        result.Should().Contain("2026-03-15");
        result.Should().Contain("100,000");
        result.Should().NotContain("99,999");
        result.Should().NotContain("2026-02-28");
    }

    // ── GetLargestShortVolume ────────────────────────────────────────────

    private DailyShortVolume ShortVolume(
        EquityIssuer stock,
        DateOnly date,
        long shortVolume,
        long totalVolume,
        long exemptVolume = 0
    ) =>
        new()
        {
            EquityListingId = Equibles
                .TestSupport.NativeListingSeed.ForStock(
                    DbContext,
                    stock,
                    stock.Presentation.Listing.Ticker
                )
                .Id,
            ListedTicker = stock.Presentation.Listing.Ticker,
            Date = date,
            ShortVolume = shortVolume,
            ShortExemptVolume = exemptVolume,
            TotalVolume = totalVolume,
            Market = "ALL",
        };

    [Fact]
    public async Task GetLargestShortVolume_NoData_ReturnsEmptyMessage()
    {
        var result = await Sut().GetLargestShortVolume();

        result.Should().Be("No short volume data available.");
    }

    [Fact]
    public async Task GetLargestShortVolume_RanksByShortVolumeDescending()
    {
        EquityIssuer gme = GmeStock();
        EquityIssuer amc = AmcStock();
        DbContext.Set<EquityIssuer>().AddRange(gme, amc);
        var day = new DateOnly(2026, 4, 2);
        DbContext
            .Set<DailyShortVolume>()
            .AddRange(
                ShortVolume(gme, day, shortVolume: 5_000_000, totalVolume: 8_000_000),
                ShortVolume(amc, day, shortVolume: 9_000_000, totalVolume: 20_000_000)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLargestShortVolume();

        result.Should().Contain($"trading day {day:yyyy-MM-dd}");
        // AMC has the larger short volume so it must rank above GME.
        result.IndexOf("AMC").Should().BeLessThan(result.IndexOf("GME"));
    }

    [Fact]
    public async Task GetLargestShortVolume_DefaultsToLatestTradingDay()
    {
        EquityIssuer gme = GmeStock();
        DbContext.Set<EquityIssuer>().Add(gme);
        DbContext
            .Set<DailyShortVolume>()
            .AddRange(
                ShortVolume(gme, new DateOnly(2026, 4, 1), shortVolume: 1_000, totalVolume: 2_000),
                ShortVolume(gme, new DateOnly(2026, 4, 2), shortVolume: 9_999, totalVolume: 20_000)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLargestShortVolume();

        result.Should().Contain("2026-04-02");
        result.Should().Contain("9,999");
        result.Should().NotContain("2026-04-01");
    }

    [Fact]
    public async Task GetLargestShortVolume_ExplicitDate_OverridesLatest()
    {
        EquityIssuer gme = GmeStock();
        DbContext.Set<EquityIssuer>().Add(gme);
        DbContext
            .Set<DailyShortVolume>()
            .AddRange(
                ShortVolume(gme, new DateOnly(2026, 4, 1), shortVolume: 1_234, totalVolume: 5_000),
                ShortVolume(gme, new DateOnly(2026, 4, 2), shortVolume: 9_999, totalVolume: 20_000)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLargestShortVolume(date: "2026-04-01");

        result.Should().Contain("2026-04-01");
        result.Should().Contain("1,234");
        result.Should().NotContain("9,999");
    }

    [Fact]
    public async Task GetLargestShortVolume_ComputesShortPercentage()
    {
        EquityIssuer gme = GmeStock();
        DbContext.Set<EquityIssuer>().Add(gme);
        DbContext
            .Set<DailyShortVolume>()
            .Add(
                ShortVolume(
                    gme,
                    new DateOnly(2026, 4, 2),
                    shortVolume: 750_000,
                    totalVolume: 1_000_000
                )
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLargestShortVolume();

        result.Should().Contain("75.0%");
    }

    [Fact]
    public async Task GetLargestShortVolume_MinShortVolumeFiltersResults()
    {
        EquityIssuer gme = GmeStock();
        EquityIssuer amc = AmcStock();
        DbContext.Set<EquityIssuer>().AddRange(gme, amc);
        var day = new DateOnly(2026, 4, 2);
        DbContext
            .Set<DailyShortVolume>()
            .AddRange(
                ShortVolume(gme, day, shortVolume: 5_000_000, totalVolume: 8_000_000),
                ShortVolume(amc, day, shortVolume: 100_000, totalVolume: 500_000)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLargestShortVolume(minShortVolume: 1_000_000);

        result.Should().Contain("GME");
        result.Should().NotContain("AMC");
    }

    [Fact]
    public async Task GetLargestShortVolume_ExcludesZeroTotalVolume()
    {
        EquityIssuer gme = GmeStock();
        EquityIssuer amc = AmcStock();
        DbContext.Set<EquityIssuer>().AddRange(gme, amc);
        var day = new DateOnly(2026, 4, 2);
        DbContext
            .Set<DailyShortVolume>()
            .AddRange(
                ShortVolume(gme, day, shortVolume: 5_000_000, totalVolume: 8_000_000),
                ShortVolume(amc, day, shortVolume: 1_000, totalVolume: 0)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLargestShortVolume();

        result.Should().Contain("GME");
        result.Should().NotContain("AMC");
    }

    [Fact]
    public async Task GetLargestShortVolume_MaxResultsLimitsRows()
    {
        EquityIssuer gme = GmeStock();
        EquityIssuer amc = AmcStock();
        DbContext.Set<EquityIssuer>().AddRange(gme, amc);
        var day = new DateOnly(2026, 4, 2);
        DbContext
            .Set<DailyShortVolume>()
            .AddRange(
                ShortVolume(gme, day, shortVolume: 5_000_000, totalVolume: 8_000_000),
                ShortVolume(amc, day, shortVolume: 9_000_000, totalVolume: 20_000_000)
            );
        await DbContext.SaveChangesAsync();

        var result = await Sut().GetLargestShortVolume(maxResults: 1);

        // Only the top-ranked stock (AMC) is retained.
        result.Should().Contain("AMC");
        result.Should().NotContain("GME");
    }
}
