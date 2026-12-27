using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Calendars;
using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Configuration;
using Equibles.Finra.HostedService.Services;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// <see cref="ShortVolumeImportService.Import"/> was almost entirely uncovered —
/// only the up-to-date early return. These drive the real day-by-day import
/// loop end-to-end: a seeded "latest" row makes the window the last few days,
/// a stubbed FINRA client returns records that exercise the per-stock
/// aggregation (new + merge), the unknown/empty-symbol skips, and the batch
/// persister; a second test drives the HttpRequestException catch arm.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class ShortVolumeImportServicePipelineTests : ParadeDbMcpTestBase
{
    public ShortVolumeImportServicePipelineTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private EquityIssuer _stock;

    private async Task SeedStockAndLatestRow()
    {
        _stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000777",
            Ticker: "TESTV",
            Name: "Short Volume Test Inc."
        );
        DbContext.Add(_stock);
        // A "latest" row 3 days back bounds the loop to the last 3 days.
        DbContext.Add(
            new DailyShortVolume
            {
                EquityListingId = Equibles
                    .TestSupport.NativeListingSeed.ForStock(
                        DbContext,
                        _stock,
                        _stock.Presentation.Listing.Ticker
                    )
                    .Id,
                ListedTicker = _stock.Presentation.Listing.Ticker,
                Date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-3),
                ShortVolume = 1,
                TotalVolume = 1,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private ShortVolumeImportService BuildService(
        IFinraClient finraClient,
        List<string> tickersToSync = null
    )
    {
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(DbContext)),
            (typeof(EquityListingRepository), new EquityListingRepository(DbContext)),
            (typeof(DailyShortVolumeRepository), new DailyShortVolumeRepository(DbContext))
        );
        return new ShortVolumeImportService(
            scopeFactory,
            Substitute.For<ILogger<ShortVolumeImportService>>(),
            finraClient,
            new TickerMapService(scopeFactory),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            // Floor a week back so the backfill window stays tiny: the seeded "latest" row
            // is 3 days old, so the loop only fills the few days around it rather than every
            // weekday since the default 2020 floor.
            Options.Create(
                new WorkerOptions
                {
                    TickersToSync = tickersToSync ?? [],
                    MinSyncDate = DateTime.UtcNow.AddDays(-7),
                }
            ),
            Options.Create(new FinraScraperOptions()),
            new FinraImportPartitionTracker(new FinraImportPartitionRepository(DbContext)),
            TimeProvider.System
        );
    }

    [Fact]
    public async Task Import_RecordsAcrossMarkets_AggregatesPerStockAndPersists()
    {
        await SeedStockAndLatestRow();

        var finraClient = Substitute.For<IFinraClient>();
        finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>())
            .Returns(
                new List<ShortVolumeRecord>
                {
                    // Two rows for the tracked symbol (different markets) must
                    // aggregate into one row: 100+50 short, 200+60 total.
                    new()
                    {
                        Symbol = "TESTV",
                        ShortVolume = 100,
                        TotalVolume = 200,
                    },
                    new()
                    {
                        Symbol = "TESTV",
                        ShortVolume = 50,
                        TotalVolume = 60,
                    },
                    // Unknown symbol → skipped (not in ticker map).
                    new()
                    {
                        Symbol = "NOPE",
                        ShortVolume = 9,
                        TotalVolume = 9,
                    },
                    // Empty symbol → skipped.
                    new() { Symbol = "", ShortVolume = 7 },
                }
            );

        await BuildService(finraClient).Import(CancellationToken.None);

        await using var verify = Fixture.CreateDbContext();
        var aggregated = await verify
            .Set<DailyShortVolume>()
            .AsNoTracking()
            .Where(v => v.Listing.Security.EquityIssuerId == _stock.Id && v.ShortVolume == 150)
            .ToListAsync();
        aggregated.Should().NotBeEmpty("the two per-market rows must aggregate to ShortVolume 150");
        aggregated.Should().OnlyContain(v => v.TotalVolume == 260);
    }

    [Fact]
    public async Task Import_OneFilerListedTwiceUnderItsTicker_CostsOnlyItsOwnRowsUntilItIsListedOnce()
    {
        await SeedStockAndLatestRow();
        var twice = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000778",
            Ticker: "TWICE",
            Name: "Listed Twice Inc."
        );
        twice.Presentation.Listing.Security.Listings.Add(
            new EquityListing
            {
                Ticker = "TWICE",
                MarketCountryCode = "US",
                MarketIdentifierCode = "XNAS",
                Active = false,
            }
        );
        DbContext.Add(twice);
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var finraClient = Substitute.For<IFinraClient>();
        finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>())
            .Returns(
                new List<ShortVolumeRecord>
                {
                    new()
                    {
                        Symbol = "TESTV",
                        ShortVolume = 150,
                        TotalVolume = 260,
                    },
                    new()
                    {
                        Symbol = "TWICE",
                        ShortVolume = 150,
                        TotalVolume = 260,
                    },
                }
            );

        await BuildService(finraClient).Import(CancellationToken.None);

        (await ImportedIssuers()).Should().Equal(_stock.Id);

        await DbContext.Set<EquityListing>().Where(row => !row.Active).ExecuteDeleteAsync();
        DbContext.ChangeTracker.Clear();
        await BuildService(finraClient).Import(CancellationToken.None);

        (await ImportedIssuers()).Should().BeEquivalentTo([_stock.Id, twice.Id]);
    }

    private async Task<List<Guid>> ImportedIssuers()
    {
        await using var verify = Fixture.CreateDbContext();
        return await verify
            .Set<DailyShortVolume>()
            .AsNoTracking()
            .Where(v => v.ShortVolume == 150)
            .Select(v => v.Listing.Security.EquityIssuerId)
            .Distinct()
            .ToListAsync();
    }

    [Fact]
    public async Task Import_DatesBeforeTheListingsSymbolStart_FileNothingUnderTheListing()
    {
        // The symbol named an earlier security before the recorded start, so the files of those
        // dates must not be filed under the listing that holds the symbol now.
        await SeedStockAndLatestRow();
        var startsOn = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-3);
        DbContext.Add(
            new EquityListingSymbolStart
            {
                EquityListingId = _stock.Presentation.Listing.Id,
                Ticker = "TESTV",
                StartsOn = startsOn,
                EvidenceSource = "test",
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var finraClient = Substitute.For<IFinraClient>();
        finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>())
            .Returns(
                new List<ShortVolumeRecord>
                {
                    new()
                    {
                        Symbol = "TESTV",
                        ShortVolume = 150,
                        TotalVolume = 260,
                    },
                }
            );

        await BuildService(finraClient).Import(CancellationToken.None);

        await using var verify = Fixture.CreateDbContext();
        var imported = await verify
            .Set<DailyShortVolume>()
            .AsNoTracking()
            .Where(v => v.Listing.Security.EquityIssuerId == _stock.Id && v.ShortVolume == 150)
            .Select(v => v.Date)
            .ToListAsync();
        imported.Should().NotBeEmpty("dates from the start on belong to the listing");
        imported.Should().OnlyContain(date => date >= startsOn);
    }

    [Fact]
    public async Task Import_AfterAWithdrawnStartLifts_FilesTheReopenedDatesUnderTheListing()
    {
        // A withdrawn start whose evidence went: its dates sit under complete markers, so only the
        // reopen lets the next import file them under the listing again.
        await SeedStockAndLatestRow();
        var startsOn = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-3);
        DbContext.Add(
            new EquityListingSymbolStart
            {
                EquityListingId = _stock.Presentation.Listing.Id,
                Ticker = "TESTV",
                StartsOn = startsOn,
                EarlierHolderFrom = startsOn.AddDays(-400),
                EarlierHolderThrough = startsOn.AddDays(-300),
                WithdrawnFrom = startsOn.AddDays(-30),
                EvidenceSource = ListingSymbolStartService.EvidenceSource,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var finraClient = Substitute.For<IFinraClient>();
        finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>())
            .Returns(
                new List<ShortVolumeRecord>
                {
                    new()
                    {
                        Symbol = "TESTV",
                        ShortVolume = 150,
                        TotalVolume = 260,
                    },
                }
            );
        await BuildService(finraClient).Import(CancellationToken.None);
        DbContext.ChangeTracker.Clear();

        await new ListingSymbolStartService(
            new EquityListingRepository(DbContext),
            new EquityIssuerTickerEvidenceRepository(DbContext),
            new EquityListingSymbolStartRepository(DbContext),
            new DailyShortVolumeRepository(DbContext),
            new ShortInterestRepository(DbContext),
            new OffExchangeVolumeRepository(DbContext),
            new FinraImportPartitionRepository(DbContext),
            FundSymbolSeed.Service(DbContext, acts: false),
            TimeProvider.System,
            Substitute.For<ILogger<ListingSymbolStartService>>()
        ).Refresh(CancellationToken.None);
        DbContext.ChangeTracker.Clear();
        await BuildService(finraClient).Import(CancellationToken.None);

        await using var verify = Fixture.CreateDbContext();
        var imported = await verify
            .Set<DailyShortVolume>()
            .AsNoTracking()
            .Where(v => v.Listing.Security.EquityIssuerId == _stock.Id && v.ShortVolume == 150)
            .Select(v => v.Date)
            .ToListAsync();
        imported.Should().Contain(date => date < startsOn);
    }

    // The trading days the import window reads, oldest first.
    private static List<DateOnly> WindowTradingDays()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        return Enumerable
            .Range(0, 8)
            .Select(offset => today.AddDays(offset - 7))
            .Where(UsMarketCalendar.IsTradingDay)
            .ToList();
    }

    private async Task RecordFormerSymbol(string ticker, DateOnly from, DateOnly through)
    {
        DbContext.Add(
            new EquityListingFormerSymbol
            {
                EquityListingId = _stock.Presentation.Listing.Id,
                Ticker = ticker,
                HeldFrom = from,
                HeldThrough = through,
                EvidenceSource = ListingFormerSymbolService.EvidenceSource,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
    }

    private async Task<Dictionary<DateOnly, (string Ticker, decimal ShortVolume)>> StoredRows()
    {
        await using var verify = Fixture.CreateDbContext();
        return (
            await verify
                .Set<DailyShortVolume>()
                .AsNoTracking()
                .Where(v => v.EquityListingId == _stock.Presentation.Listing.Id)
                .Select(v => new
                {
                    v.Date,
                    v.ListedTicker,
                    v.ShortVolume,
                })
                .ToListAsync()
        ).ToDictionary(row => row.Date, row => (row.ListedTicker, row.ShortVolume));
    }

    [Fact]
    public async Task Import_FormerSymbolsRecordWithinItsSpan_FilesItUnderTheRenamedListing()
    {
        // The listing traded under OLDV until it renamed to TESTV: the file names only OLDV on the
        // span's first day, both symbols on its last, and only the current symbol afterwards.
        await SeedStockAndLatestRow();
        var days = WindowTradingDays();
        await RecordFormerSymbol("OLDV", days[0].AddDays(-30), days[1]);
        var finraClient = Substitute.For<IFinraClient>();
        finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                List<ShortVolumeRecord> records =
                [
                    new()
                    {
                        Symbol = "OLDV",
                        ShortVolume = 70,
                        TotalVolume = 90,
                    },
                ];
                if (call.Arg<DateOnly>() >= days[1])
                    records.Add(
                        new()
                        {
                            Symbol = "TESTV",
                            ShortVolume = 150,
                            TotalVolume = 260,
                        }
                    );
                return records;
            });

        await BuildService(finraClient).Import(CancellationToken.None);

        var rows = await StoredRows();
        rows[days[0]].Should().Be(("OLDV", 70m), "the former symbol named the listing that day");
        rows[days[1]]
            .Should()
            .Be(("TESTV", 150m), "a current-symbol record wins and is never summed with it");
        // Only the window's trading days: the seeded "latest" row sits three days back, which is a
        // weekend day on a Tuesday or Wednesday, and the import never reads a non-trading day.
        rows.Where(row => row.Key > days[1] && days.Contains(row.Key))
            .Should()
            .NotBeEmpty()
            .And.OnlyContain(
                row => row.Value.Ticker == "TESTV" && row.Value.ShortVolume == 150m,
                "the former symbol names nothing after its span"
            );
    }

    [Fact]
    public async Task Import_FormerSymbolAdmittedForAnotherListing_FilesItThereOnly()
    {
        await SeedStockAndLatestRow();
        var holder = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000778",
            Ticker: "OLDV",
            Name: "Current Holder Inc."
        );
        DbContext.Add(holder);
        var holderListing = Equibles.TestSupport.NativeListingSeed.ForStock(
            DbContext,
            holder,
            "OLDV"
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var days = WindowTradingDays();
        await RecordFormerSymbol("OLDV", days[0].AddDays(-30), days[^1]);
        var finraClient = Substitute.For<IFinraClient>();
        finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(
                new List<ShortVolumeRecord>
                {
                    new()
                    {
                        Symbol = "OLDV",
                        ShortVolume = 70,
                        TotalVolume = 90,
                    },
                }
            );

        await BuildService(finraClient).Import(CancellationToken.None);

        (await StoredRows()).Should().NotContain(row => row.Value.Ticker == "OLDV");
        await using var verify = Fixture.CreateDbContext();
        (
            await verify
                .Set<DailyShortVolume>()
                .AnyAsync(v => v.EquityListingId == holderListing.Id && v.ShortVolume == 70)
        )
            .Should()
            .BeTrue("a listing admitted for the symbol today always keeps it");
    }

    [Fact]
    public async Task Import_FilteredToTheRenamedListing_LeavesAFormerSymbolToItsHolderOutsideTheFilter()
    {
        await SeedStockAndLatestRow();
        var holder = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: "0000000778",
            Ticker: "OLDV",
            Name: "Current Holder Inc."
        );
        DbContext.Add(holder);
        Equibles.TestSupport.NativeListingSeed.ForStock(DbContext, holder, "OLDV");
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        var days = WindowTradingDays();
        await RecordFormerSymbol("OLDV", days[0].AddDays(-30), days[^1]);
        var finraClient = Substitute.For<IFinraClient>();
        finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(
                new List<ShortVolumeRecord>
                {
                    new()
                    {
                        Symbol = "OLDV",
                        ShortVolume = 70,
                        TotalVolume = 90,
                    },
                }
            );

        await BuildService(finraClient, ["TESTV"]).Import(CancellationToken.None);

        (await StoredRows())
            .Should()
            .NotContain(
                row => row.Value.Ticker == "OLDV",
                "the listing that holds the symbol today keeps it, though the import skips it"
            );
        (
            await DbContext
                .Set<FinraImportPartition>()
                .AnyAsync(row => row.Dataset == ShortVolumeImportService.Dataset)
        )
            .Should()
            .BeTrue("the dates still complete");
    }

    [Fact]
    public async Task Import_StoredRowUnderAnotherSymbol_IsNeverOverwrittenByAFormerSymbolsRecord()
    {
        await SeedStockAndLatestRow();
        var days = WindowTradingDays();
        DbContext.Add(
            new DailyShortVolume
            {
                EquityListingId = _stock.Presentation.Listing.Id,
                ListedTicker = "TESTV",
                Date = days[0],
                ShortVolume = 5,
                TotalVolume = 5,
            }
        );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();
        await RecordFormerSymbol("OLDV", days[0].AddDays(-30), days[0]);
        var finraClient = Substitute.For<IFinraClient>();
        finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(
                new List<ShortVolumeRecord>
                {
                    new()
                    {
                        Symbol = "OLDV",
                        ShortVolume = 70,
                        TotalVolume = 90,
                    },
                }
            );

        await BuildService(finraClient).Import(CancellationToken.None);

        (await StoredRows())[days[0]].Should().Be(("TESTV", 5m));
        (
            await DbContext
                .Set<FinraImportPartition>()
                .AnyAsync(row =>
                    row.Dataset == ShortVolumeImportService.Dataset && row.PartitionDate == days[0]
                )
        )
            .Should()
            .BeTrue("the stored row stands without failing the date");
    }

    [Fact]
    public async Task Import_FinraClientThrowsHttpRequestException_SkipsDateWithoutThrowing()
    {
        await SeedStockAndLatestRow();

        var finraClient = Substitute.For<IFinraClient>();
        finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>())
            .Returns<List<ShortVolumeRecord>>(_ => throw new HttpRequestException("FINRA down"));

        await BuildService(finraClient).Import(CancellationToken.None);

        await using var verify = Fixture.CreateDbContext();
        var hasAggregate = await verify
            .Set<DailyShortVolume>()
            .AsNoTracking()
            .AnyAsync(v => v.Listing.Security.EquityIssuerId == _stock.Id && v.ShortVolume == 150);
        hasAggregate.Should().BeFalse("every fetch failed, so nothing new was persisted");
    }
}
