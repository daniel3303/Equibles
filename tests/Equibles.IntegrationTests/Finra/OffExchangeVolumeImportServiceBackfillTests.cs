using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Finra.Data;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Services;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// Pins partition-based reconciliation for FINRA's staggered weekly publication.
/// </summary>
public class OffExchangeVolumeImportServiceBackfillTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 3, 30, 20, 0, 0, TimeSpan.Zero);

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly OffExchangeVolumeRepository _volumeRepo;
    private readonly FinraImportPartitionRepository _partitionRepo;
    private readonly EquityIssuerRepository _stockRepo;
    private readonly IFinraClient _finraClient;
    private readonly WorkerOptions _workerOptions;
    private readonly TimeProvider _timeProvider;
    private readonly OffExchangeVolumeImportService _service;

    public OffExchangeVolumeImportServiceBackfillTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new FinraModuleConfiguration()
        );
        _volumeRepo = new OffExchangeVolumeRepository(_dbContext);
        _partitionRepo = new FinraImportPartitionRepository(_dbContext);
        _stockRepo = new EquityIssuerRepository(_dbContext);
        _finraClient = Substitute.For<IFinraClient>();
        _workerOptions = new WorkerOptions();
        _timeProvider = Substitute.For<TimeProvider>();
        _timeProvider.GetUtcNow().Returns(Now);

        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(OffExchangeVolumeRepository), _volumeRepo),
            (typeof(FinraImportPartitionRepository), _partitionRepo),
            (
                typeof(FinraListingCoverageRepository),
                new FinraListingCoverageRepository(_dbContext)
            ),
            (typeof(EquityIssuerRepository), _stockRepo),
            (typeof(EquityListingRepository), new EquityListingRepository(_dbContext))
        );

        _service = new OffExchangeVolumeImportService(
            scopeFactory,
            Substitute.For<ILogger<OffExchangeVolumeImportService>>(),
            _finraClient,
            new TickerMapService(scopeFactory),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(_workerOptions),
            new FinraImportPartitionTracker(_partitionRepo),
            _timeProvider
        );
    }

    public void Dispose()
    {
        _dbContext.Dispose();
    }

    // Monday that starts the FINRA reporting week containing the given date — mirrors the
    // private ToWeekStart in the service.
    private static DateOnly WeekStart(DateOnly date) =>
        date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    [Fact]
    public async Task Import_CurrentSymbolCannotOverwriteFormerSymbol_LeavesPartitionUnmarked()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Fixture issuer",
            Cik: "0000000001"
        );
        var listing = Equibles.TestSupport.NativeListingSeed.ForStock(_dbContext, stock);
        var week = WeekStart(DateOnly.FromDateTime(Now.UtcDateTime)).AddDays(-14);
        var original = new OffExchangeVolume
        {
            EquityListingId = listing.Id,
            ListedTicker = "FORMER",
            WeekStartDate = week,
            AtsVolume = 123,
            AtsTradeCount = 456,
            NonAtsOtcVolume = 789,
            NonAtsOtcTradeCount = 987,
        };
        _dbContext.Add(original);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        _workerOptions.MinSyncDate = week.ToDateTime(TimeOnly.MinValue);
        _finraClient
            .GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>())
            .Returns(new List<OffExchangeWeeklyRecord>());
        _finraClient.GetWeeklyOffExchangeVolume(week).Returns(MakeRecords(ats: 5000, otc: 3000));

        await _service.Import(CancellationToken.None);

        var retained = _volumeRepo.GetAll().Single();
        retained.Id.Should().Be(original.Id);
        retained.EquityListingId.Should().Be(listing.Id);
        retained.ListedTicker.Should().Be("FORMER");
        retained.AtsVolume.Should().Be(123);
        retained.AtsTradeCount.Should().Be(456);
        retained.NonAtsOtcVolume.Should().Be(789);
        retained.NonAtsOtcTradeCount.Should().Be(987);
        retained.CreationTime.Should().Be(original.CreationTime);
        _partitionRepo.GetAll().Should().BeEmpty();
    }

    [Fact]
    public async Task Import_WeekWholeWithinAFormerSymbolsSpan_FilesItsRecordUnderTheRenamedListing()
    {
        EquityIssuer stock = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "AAPL",
            Name: "Fixture issuer",
            Cik: "0000000001"
        );
        var listing = Equibles.TestSupport.NativeListingSeed.ForStock(_dbContext, stock);
        var covered = WeekStart(DateOnly.FromDateTime(Now.UtcDateTime)).AddDays(-14);
        var straddling = covered.AddDays(7);
        // The span ends mid-week, so the following week mixes the listing's days with the next
        // holder's and stays unfiled.
        _dbContext.Add(
            new EquityListingFormerSymbol
            {
                EquityListingId = listing.Id,
                Ticker = "OLDA",
                HeldFrom = covered.AddDays(-30),
                HeldThrough = straddling.AddDays(2),
                EvidenceSource = ListingFormerSymbolService.EvidenceSource,
            }
        );
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        _workerOptions.MinSyncDate = covered.ToDateTime(TimeOnly.MinValue);
        _finraClient
            .GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>())
            .Returns(new List<OffExchangeWeeklyRecord>());
        _finraClient
            .GetWeeklyOffExchangeVolume(covered)
            .Returns(MakeRecords(ats: 5000, otc: 3000, symbol: "OLDA"));
        _finraClient
            .GetWeeklyOffExchangeVolume(straddling)
            .Returns(MakeRecords(ats: 7000, otc: 1000, symbol: "OLDA"));

        await _service.Import(CancellationToken.None);

        var row = _volumeRepo.GetAll().Single();
        row.EquityListingId.Should().Be(listing.Id);
        row.WeekStartDate.Should().Be(covered);
        row.ListedTicker.Should().Be("OLDA");
        row.AtsVolume.Should().Be(5000);
    }

    // Seeds the other issuers, then a listing NEWW whose former symbol spans the one week FINRA
    // returns a record for, spelled as that symbol.
    private async Task<DateOnly> SeedRenamedListing(
        string formerSymbol,
        params EquityIssuer[] others
    )
    {
        foreach (var other in others)
            Equibles.TestSupport.NativeListingSeed.ForStock(_dbContext, other);
        var renamed = Equibles.TestSupport.NativeListingSeed.ForStock(
            _dbContext,
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "NEWW",
                Name: "Renamed issuer",
                Cik: "0000000002"
            )
        );
        var week = WeekStart(DateOnly.FromDateTime(Now.UtcDateTime)).AddDays(-14);
        _dbContext.Add(
            new EquityListingFormerSymbol
            {
                EquityListingId = renamed.Id,
                Ticker = formerSymbol,
                HeldFrom = week.AddDays(-30),
                HeldThrough = week.AddDays(30),
                EvidenceSource = ListingFormerSymbolService.EvidenceSource,
            }
        );
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        _workerOptions.MinSyncDate = week.ToDateTime(TimeOnly.MinValue);
        _finraClient
            .GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>())
            .Returns(new List<OffExchangeWeeklyRecord>());
        _finraClient
            .GetWeeklyOffExchangeVolume(week)
            .Returns(MakeRecords(ats: 5000, otc: 3000, symbol: formerSymbol));
        return week;
    }

    [Fact]
    public async Task Import_RecordACurrentClassShareResolves_IsNeverAlsoFiledUnderAFormerSymbol()
    {
        // BFB is the compressed spelling of the current BF-B and, that week, another listing's
        // former symbol: the record is BF-B's alone.
        var week = await SeedRenamedListing(
            "BFB",
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: "BF-B",
                Name: "Class share issuer",
                Cik: "0000000001"
            )
        );

        await _service.Import(CancellationToken.None);

        var row = _volumeRepo.GetAll().Single();
        row.ListedTicker.Should().Be("BF-B");
        row.WeekStartDate.Should().Be(week);
        row.AtsVolume.Should().Be(5000);
    }

    [Theory]
    [InlineData("OLDW", "OLDW")]
    [InlineData("BF-B", "BFB")]
    public async Task Import_FilteredToTheRenamedListing_LeavesTheFormerSymbolToItsHolderOutsideTheFilter(
        string holderTicker,
        string formerSymbol
    )
    {
        var week = await SeedRenamedListing(
            formerSymbol,
            Equibles.TestSupport.EquityIssuerSeed.Create(
                Ticker: holderTicker,
                Name: "Current holder",
                Cik: "0000000001"
            )
        );
        _workerOptions.TickersToSync = ["NEWW"];

        await _service.Import(CancellationToken.None);

        _volumeRepo
            .GetAll()
            .Should()
            .BeEmpty("the line that holds the symbol today keeps it, though the import skips it");
        _partitionRepo.GetAll().Select(row => row.PartitionDate).Should().Contain(week);
    }

    [Fact]
    public async Task Import_StoredWeekBetweenFloorAndToday_BackfillsEarlierSkipsStoredAndFetchesForward()
    {
        EquityIssuer apple = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "CIK-AAPL"
        );
        _stockRepo.AddRange([apple]);
        foreach (EquityIssuer owner in _dbContext.Set<EquityIssuer>().Local.ToList())
        foreach (
            var ticker in new[] { owner.Presentation.Listing.Ticker }
                .Concat(
                    owner
                        .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                        .Where(nativeListing =>
                            nativeListing.MarketCountryCode == "US"
                            && (nativeListing.IsReferenceListed)
                        )
                        .Select(nativeListing => nativeListing.Ticker)
                        .ToList()
                )
                .Concat(
                    owner
                        .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                        .Where(nativeListing =>
                            nativeListing.MarketCountryCode == "US"
                            && (
                                nativeListing.IsDirectoryListed
                                && nativeListing.Id != owner.Presentation.EquityListingId
                            )
                        )
                        .Select(nativeListing => nativeListing.Ticker)
                        .ToList()
                )
        )
            Equibles.TestSupport.NativeListingSeed.ForStock(_dbContext, owner, ticker);
        await _stockRepo.SaveChanges();

        var currentWeek = WeekStart(DateOnly.FromDateTime(Now.UtcDateTime));
        var storedWeek = currentWeek.AddDays(-14); // two weeks back
        var backfillWeek = currentWeek.AddDays(-21); // below the stored week
        var forwardWeek = currentWeek.AddDays(-7); // above the stored week

        _dbContext
            .Set<OffExchangeVolume>()
            .Add(
                new OffExchangeVolume
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            apple,
                            apple.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = apple.Presentation.Listing.Ticker,
                    WeekStartDate = storedWeek,
                    AtsVolume = 1,
                    NonAtsOtcVolume = 1,
                }
            );
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        await SeedCompletedPartition(apple, storedWeek);

        _workerOptions.MinSyncDate = backfillWeek.ToDateTime(TimeOnly.MinValue);

        _finraClient
            .GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>())
            .Returns(new List<OffExchangeWeeklyRecord>());
        _finraClient
            .GetWeeklyOffExchangeVolume(backfillWeek)
            .Returns(MakeRecords(ats: 5_000, otc: 3_000));
        _finraClient
            .GetWeeklyOffExchangeVolume(forwardWeek)
            .Returns(MakeRecords(ats: 7_000, otc: 2_000));

        await _service.Import(CancellationToken.None);

        await _finraClient.DidNotReceive().GetWeeklyOffExchangeVolume(storedWeek);
        await _finraClient.Received().GetWeeklyOffExchangeVolume(backfillWeek);
        await _finraClient.Received().GetWeeklyOffExchangeVolume(forwardWeek);

        var rows = _volumeRepo
            .GetAll()
            .Where(v => v.Listing.Security.EquityIssuerId == apple.Id)
            .ToList();
        rows.Should().Contain(v => v.WeekStartDate == backfillWeek && v.AtsVolume == 5_000);
        rows.Should().Contain(v => v.WeekStartDate == forwardWeek && v.AtsVolume == 7_000);
    }

    [Fact]
    public async Task Import_TierOneOnly_RetriesUntilAllDelayedTiersArePublished()
    {
        EquityIssuer apple = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "CIK-AAPL"
        );
        _stockRepo.AddRange([apple]);
        foreach (EquityIssuer owner in _dbContext.Set<EquityIssuer>().Local.ToList())
        foreach (
            var ticker in new[] { owner.Presentation.Listing.Ticker }
                .Concat(
                    owner
                        .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                        .Where(nativeListing =>
                            nativeListing.MarketCountryCode == "US"
                            && (nativeListing.IsReferenceListed)
                        )
                        .Select(nativeListing => nativeListing.Ticker)
                        .ToList()
                )
                .Concat(
                    owner
                        .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                        .Where(nativeListing =>
                            nativeListing.MarketCountryCode == "US"
                            && (
                                nativeListing.IsDirectoryListed
                                && nativeListing.Id != owner.Presentation.EquityListingId
                            )
                        )
                        .Select(nativeListing => nativeListing.Ticker)
                        .ToList()
                )
        )
            Equibles.TestSupport.NativeListingSeed.ForStock(_dbContext, owner, ticker);
        await _stockRepo.SaveChanges();

        var week = WeekStart(DateOnly.FromDateTime(Now.UtcDateTime)).AddDays(-28);
        _workerOptions.MinSyncDate = week.ToDateTime(TimeOnly.MinValue);
        _finraClient
            .GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>())
            .Returns(new List<OffExchangeWeeklyRecord>());
        _finraClient
            .GetWeeklyOffExchangeVolume(week)
            .Returns(MakeTierOneRecords(ats: 1_000, otc: 500), MakeRecords(ats: 5_000, otc: 3_000));

        await _service.Import(CancellationToken.None);

        _partitionRepo
            .GetPartition("off-exchange-weekly-v4", FinraImportScope.WholeUniverseKey, week)
            .Should()
            .BeEmpty();
        _volumeRepo.GetByWeek(week).Should().BeEmpty();

        await _service.Import(CancellationToken.None);

        var row = _volumeRepo
            .GetByWeek(week)
            .Single(v => v.Listing.Security.EquityIssuerId == apple.Id);
        row.AtsVolume.Should().Be(5_000);
        row.NonAtsOtcVolume.Should().Be(3_000);
        _partitionRepo
            .GetPartition("off-exchange-weekly-v4", FinraImportScope.WholeUniverseKey, week)
            .Should()
            .ContainSingle();

        _finraClient.ClearReceivedCalls();
        await _service.Import(CancellationToken.None);
        await _finraClient.DidNotReceive().GetWeeklyOffExchangeVolume(week);
    }

    [Fact]
    public async Task Import_PartialTierRefresh_PreservesExistingCompleteWeek()
    {
        EquityIssuer apple = Equibles.TestSupport.EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "Apple Inc.",
            Cik: "CIK-AAPL"
        );
        _stockRepo.AddRange([apple]);
        foreach (EquityIssuer owner in _dbContext.Set<EquityIssuer>().Local.ToList())
        foreach (
            var ticker in new[] { owner.Presentation.Listing.Ticker }
                .Concat(
                    owner
                        .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                        .Where(nativeListing =>
                            nativeListing.MarketCountryCode == "US"
                            && (nativeListing.IsReferenceListed)
                        )
                        .Select(nativeListing => nativeListing.Ticker)
                        .ToList()
                )
                .Concat(
                    owner
                        .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                        .Where(nativeListing =>
                            nativeListing.MarketCountryCode == "US"
                            && (
                                nativeListing.IsDirectoryListed
                                && nativeListing.Id != owner.Presentation.EquityListingId
                            )
                        )
                        .Select(nativeListing => nativeListing.Ticker)
                        .ToList()
                )
        )
            Equibles.TestSupport.NativeListingSeed.ForStock(_dbContext, owner, ticker);
        await _stockRepo.SaveChanges();

        var week = WeekStart(DateOnly.FromDateTime(Now.UtcDateTime)).AddDays(-28);
        var previousImport = Now.UtcDateTime.AddDays(-2);
        _workerOptions.MinSyncDate = week.ToDateTime(TimeOnly.MinValue);
        _dbContext
            .Set<OffExchangeVolume>()
            .Add(
                new OffExchangeVolume
                {
                    EquityListingId = Equibles
                        .TestSupport.NativeListingSeed.ForStock(
                            _dbContext,
                            apple,
                            apple.Presentation.Listing.Ticker
                        )
                        .Id,
                    ListedTicker = apple.Presentation.Listing.Ticker,
                    WeekStartDate = week,
                    AtsVolume = 9_000,
                    AtsTradeCount = 90,
                    NonAtsOtcVolume = 4_000,
                    NonAtsOtcTradeCount = 40,
                }
            );
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        await SeedCompletedPartition(apple, week, previousImport);

        _finraClient
            .GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>())
            .Returns(new List<OffExchangeWeeklyRecord>());
        _finraClient
            .GetWeeklyOffExchangeVolume(week)
            .Returns(MakeTierOneRecords(ats: 1_000, otc: 500));

        await _service.Import(CancellationToken.None);

        var row = _volumeRepo
            .GetByWeek(week)
            .Single(v => v.Listing.Security.EquityIssuerId == apple.Id);
        row.AtsVolume.Should().Be(9_000);
        row.AtsTradeCount.Should().Be(90);
        row.NonAtsOtcVolume.Should().Be(4_000);
        row.NonAtsOtcTradeCount.Should().Be(40);
        _partitionRepo
            .GetPartition("off-exchange-weekly-v4", FinraImportScope.WholeUniverseKey, week)
            .Single()
            .ImportedAt.Should()
            .Be(previousImport);
    }

    private async Task SeedCompletedPartition(
        EquityIssuer stock,
        DateOnly week,
        DateTime? importedAt = null
    )
    {
        _partitionRepo.Add(
            new FinraImportPartition
            {
                Dataset = "off-exchange-weekly-v4",
                PartitionDate = week,
                ScopeKey = ResolveListingUniverse(stock),
                ImportedAt = importedAt ?? Now.UtcDateTime,
            }
        );
        await _partitionRepo.SaveChanges();
        _dbContext.ChangeTracker.Clear();
    }

    private static string ResolveListingUniverse(EquityIssuer stock) =>
        FinraImportScope.ResolveListingUniverse(
            new Dictionary<string, ListedSecurityKey>(StringComparer.Ordinal)
            {
                [stock.Presentation.Listing.Ticker] = new(
                    stock.Id,
                    stock.Presentation.Listing.Ticker
                ),
            }
        );

    private static List<OffExchangeWeeklyRecord> MakeRecords(
        long ats,
        long otc,
        string symbol = "AAPL"
    ) =>
        [
            new()
            {
                Symbol = symbol,
                TierIdentifier = "T1",
                SummaryTypeCode = "ATS_W_SMBL",
                TotalWeeklyShareQuantity = ats,
                TotalWeeklyTradeCount = 10,
            },
            new()
            {
                Symbol = symbol,
                TierIdentifier = "T2",
                SummaryTypeCode = "OTC_W_SMBL",
                TotalWeeklyShareQuantity = otc,
                TotalWeeklyTradeCount = 5,
            },
            new()
            {
                Symbol = symbol,
                TierIdentifier = "OTCE",
                SummaryTypeCode = "OTC_W_SMBL",
                TotalWeeklyShareQuantity = 0,
                TotalWeeklyTradeCount = 0,
            },
        ];

    private static List<OffExchangeWeeklyRecord> MakeTierOneRecords(long ats, long otc) =>
        [
            new()
            {
                Symbol = "AAPL",
                TierIdentifier = "T1",
                SummaryTypeCode = "ATS_W_SMBL",
                TotalWeeklyShareQuantity = ats,
                TotalWeeklyTradeCount = 10,
            },
            new()
            {
                Symbol = "AAPL",
                TierIdentifier = "T1",
                SummaryTypeCode = "OTC_W_SMBL",
                TotalWeeklyShareQuantity = otc,
                TotalWeeklyTradeCount = 5,
            },
        ];

    [Fact]
    public async Task Import_FloorWeekInFuture_DoesNothing()
    {
        _workerOptions.MinSyncDate = new DateTime(2099, 1, 1);

        await _service.Import(CancellationToken.None);

        await _finraClient.DidNotReceive().GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>());
        _volumeRepo.GetAll().Should().BeEmpty();
    }
}
