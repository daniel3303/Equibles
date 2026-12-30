using System.Net;
using Equibles.CommonStocks.Data;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Calendars;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Finra.Data;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService;
using Equibles.Finra.HostedService.Configuration;
using Equibles.Finra.HostedService.Services;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;
using Equibles.IntegrationTests.Helpers;
using Equibles.TestSupport;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Finra;

/// <summary>
/// Pins stable whole-universe partition adoption, per-listing coverage reconciliation, coalesced
/// delta backfill, attribution conflict isolation, and evening-poll isolation.
/// </summary>
public class FinraScopeKeyChurnTests : IDisposable
{
    private static readonly DateTimeOffset BaseNow = new(2026, 3, 30, 20, 0, 0, TimeSpan.Zero);

    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly DailyShortVolumeRepository _shortVolumeRepo;
    private readonly OffExchangeVolumeRepository _offExchangeRepo;
    private readonly FinraImportPartitionRepository _partitionRepo;
    private readonly FinraListingCoverageRepository _coverageRepo;
    private readonly EquityIssuerRepository _issuerRepo;
    private readonly EquityListingRepository _listingRepo;
    private readonly IFinraClient _finraClient;
    private readonly ErrorReporter _errorReporter;
    private readonly WorkerOptions _workerOptions;
    private readonly FinraScraperOptions _finraOptions;
    private DateTimeOffset _now = BaseNow;
    private readonly TimeProvider _timeProvider;

    public FinraScopeKeyChurnTests()
    {
        _dbContext = TestDbContextFactory.Create(
            new CommonStocksModuleConfiguration(),
            new FinraModuleConfiguration()
        );
        _shortVolumeRepo = new DailyShortVolumeRepository(_dbContext);
        _offExchangeRepo = new OffExchangeVolumeRepository(_dbContext);
        _partitionRepo = new FinraImportPartitionRepository(_dbContext);
        _coverageRepo = new FinraListingCoverageRepository(_dbContext);
        _issuerRepo = new EquityIssuerRepository(_dbContext);
        _listingRepo = new EquityListingRepository(_dbContext);

        _finraClient = Substitute.For<IFinraClient>();
        _errorReporter = Substitute.For<ErrorReporter>(
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<ErrorReporter>>()
        );
        _workerOptions = new WorkerOptions();
        _finraOptions = new FinraScraperOptions();
        _timeProvider = Substitute.For<TimeProvider>();
        _timeProvider.GetUtcNow().Returns(_ => _now);
    }

    public void Dispose() => _dbContext.Dispose();

    private IServiceScopeFactory CreateScopeFactory() =>
        ServiceScopeSubstitute.Create(
            (typeof(DailyShortVolumeRepository), _shortVolumeRepo),
            (typeof(OffExchangeVolumeRepository), _offExchangeRepo),
            (typeof(ShortInterestRepository), new ShortInterestRepository(_dbContext)),
            (typeof(FinraImportPartitionRepository), _partitionRepo),
            (typeof(FinraListingCoverageRepository), _coverageRepo),
            (typeof(EquityIssuerRepository), _issuerRepo),
            (typeof(EquityListingRepository), _listingRepo),
            OverTheCounterLineSeed.Registration(_dbContext)
        );

    private ShortVolumeImportService CreateShortVolumeService()
    {
        var scopeFactory = CreateScopeFactory();
        return new ShortVolumeImportService(
            scopeFactory,
            Substitute.For<ILogger<ShortVolumeImportService>>(),
            _finraClient,
            new TickerMapService(scopeFactory),
            _errorReporter,
            Options.Create(_workerOptions),
            Options.Create(_finraOptions),
            new FinraImportPartitionTracker(_partitionRepo),
            _timeProvider
        );
    }

    private OffExchangeVolumeImportService CreateOffExchangeService()
    {
        var scopeFactory = CreateScopeFactory();
        return new OffExchangeVolumeImportService(
            scopeFactory,
            Substitute.For<ILogger<OffExchangeVolumeImportService>>(),
            _finraClient,
            new TickerMapService(scopeFactory),
            _errorReporter,
            Options.Create(_workerOptions),
            new FinraImportPartitionTracker(_partitionRepo),
            _timeProvider
        );
    }

    private async Task<(EquityIssuer Issuer, EquityListing Listing)> SeedStock(string ticker)
    {
        var issuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: ticker,
            Name: $"{ticker} Corp.",
            Cik: $"CIK-{ticker}"
        );
        _issuerRepo.Add(issuer);
        var listing = NativeListingSeed.ForStock(_dbContext, issuer, ticker);
        await _issuerRepo.SaveChanges();
        _dbContext.ChangeTracker.Clear();
        return (issuer, listing);
    }

    private static string LegacyScope(params (EquityIssuer Issuer, string Ticker)[] entries) =>
        FinraImportScope.ResolveListingUniverse(
            entries.ToDictionary(
                entry => entry.Ticker,
                entry => new ListedSecurityKey(entry.Issuer.Id, entry.Ticker),
                StringComparer.Ordinal
            )
        );

    private static List<ShortVolumeRecord> DailyRecords(
        params (string Symbol, long ShortVol)[] rows
    ) =>
        rows.Select(row => new ShortVolumeRecord
            {
                Symbol = row.Symbol,
                ShortVolume = row.ShortVol,
                ShortExemptVolume = 0,
                TotalVolume = row.ShortVol * 2,
            })
            .ToList();

    private static List<OffExchangeWeeklyRecord> WeeklyRecords(
        params (string Symbol, long Ats)[] rows
    ) =>
        rows.SelectMany(row =>
                new OffExchangeWeeklyRecord[]
                {
                    new()
                    {
                        Symbol = row.Symbol,
                        TierIdentifier = "T1",
                        SummaryTypeCode = "ATS_W_SMBL",
                        TotalWeeklyShareQuantity = row.Ats,
                        TotalWeeklyTradeCount = 5,
                    },
                    new()
                    {
                        Symbol = row.Symbol,
                        TierIdentifier = "T2",
                        SummaryTypeCode = "OTC_W_SMBL",
                        TotalWeeklyShareQuantity = 10,
                        TotalWeeklyTradeCount = 1,
                    },
                    new()
                    {
                        Symbol = row.Symbol,
                        TierIdentifier = "OTCE",
                        SummaryTypeCode = "OTC_W_SMBL",
                        TotalWeeklyShareQuantity = 0,
                        TotalWeeklyTradeCount = 0,
                    },
                }
            )
            .ToList();

    [Fact]
    public async Task MarkImported_PreservesFirstImportedAtAcrossRefreshes()
    {
        var tracker = new FinraImportPartitionTracker(_partitionRepo);
        var date = new DateOnly(2026, 3, 27);
        var first = new DateTime(2026, 3, 27, 22, 0, 0, DateTimeKind.Utc);
        var refresh = new DateTime(2026, 3, 29, 22, 0, 0, DateTimeKind.Utc);

        await tracker.MarkImported(
            ShortVolumeImportService.Dataset,
            FinraImportScope.WholeUniverseKey,
            date,
            first,
            CancellationToken.None
        );
        await tracker.MarkImported(
            ShortVolumeImportService.Dataset,
            FinraImportScope.WholeUniverseKey,
            date,
            refresh,
            CancellationToken.None
        );

        var row = await _partitionRepo
            .GetPartition(ShortVolumeImportService.Dataset, FinraImportScope.WholeUniverseKey, date)
            .SingleAsync();
        row.FirstImportedAt.Should().Be(first);
        row.ImportedAt.Should().Be(refresh);
    }

    [Fact]
    public async Task FirstRunAdoption_PartialLegacyHash_SeedsListingsUsAndOwesOnlyOlderTail()
    {
        var (apple, appleListing) = await SeedStock("AAPL");
        var floor = new DateOnly(2026, 3, 24);
        var d24 = new DateOnly(2026, 3, 24);
        var d25 = new DateOnly(2026, 3, 25);
        var d26 = new DateOnly(2026, 3, 26);
        var d27 = new DateOnly(2026, 3, 27);
        var d30 = new DateOnly(2026, 3, 30);

        var oldHash = "listings:older-hash";
        var currentHash = LegacyScope((apple, "AAPL"));
        var earlierImport = BaseNow.UtcDateTime.AddHours(-5);
        var newerImport = BaseNow.UtcDateTime.AddHours(-1);

        _partitionRepo.AddRange([
            new FinraImportPartition
            {
                Dataset = ShortVolumeImportService.Dataset,
                PartitionDate = d24,
                ScopeKey = oldHash,
                ImportedAt = earlierImport,
            },
            new FinraImportPartition
            {
                Dataset = ShortVolumeImportService.Dataset,
                PartitionDate = d25,
                ScopeKey = oldHash,
                ImportedAt = earlierImport,
            },
            new FinraImportPartition
            {
                Dataset = ShortVolumeImportService.Dataset,
                PartitionDate = d26,
                ScopeKey = oldHash,
                ImportedAt = earlierImport,
            },
            new FinraImportPartition
            {
                Dataset = ShortVolumeImportService.Dataset,
                PartitionDate = d26,
                ScopeKey = currentHash,
                ImportedAt = newerImport,
            },
            new FinraImportPartition
            {
                Dataset = ShortVolumeImportService.Dataset,
                PartitionDate = d27,
                ScopeKey = currentHash,
                ImportedAt = newerImport,
            },
            new FinraImportPartition
            {
                Dataset = ShortVolumeImportService.Dataset,
                PartitionDate = d30,
                ScopeKey = currentHash,
                ImportedAt = newerImport,
            },
        ]);
        await _partitionRepo.SaveChanges();
        _dbContext.ChangeTracker.Clear();

        _workerOptions.MinSyncDate = floor.ToDateTime(TimeOnly.MinValue);
        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(DailyRecords(("AAPL", 500)));

        await CreateShortVolumeService().Import(CancellationToken.None);

        // Only the missing older tail [24..25] was fetched; [26..30] were already covered.
        await _finraClient.Received(1).GetDailyShortVolume(d24, Arg.Any<CancellationToken>());
        await _finraClient.Received(1).GetDailyShortVolume(d25, Arg.Any<CancellationToken>());
        await _finraClient.DidNotReceive().GetDailyShortVolume(d26, Arg.Any<CancellationToken>());
        await _finraClient.DidNotReceive().GetDailyShortVolume(d27, Arg.Any<CancellationToken>());
        await _finraClient.DidNotReceive().GetDailyShortVolume(d30, Arg.Any<CancellationToken>());

        // Collapsed listings:us marker for d26 preserved earliest FirstImportedAt and latest ImportedAt.
        var adopted26 = await _partitionRepo
            .GetPartition(ShortVolumeImportService.Dataset, FinraImportScope.WholeUniverseKey, d26)
            .SingleAsync();
        adopted26.FirstImportedAt.Should().Be(earlierImport);
        adopted26.ImportedAt.Should().Be(newerImport);

        var coverage = await _coverageRepo
            .GetRow(ShortVolumeImportService.Dataset, appleListing.Id, "AAPL")
            .SingleAsync();
        coverage.OwedFrom.Should().BeNull();
        coverage.OwedThrough.Should().BeNull();
    }

    [Fact]
    public async Task DelistingAndReturn_DelistingMakesZeroDownloadsAndReturnOwesOnlyAbsenceWindow()
    {
        var (_, appleListing) = await SeedStock("AAPL");
        var (_, msftListing) = await SeedStock("MSFT");
        var floor = new DateOnly(2026, 3, 2);
        _workerOptions.MinSyncDate = floor.ToDateTime(TimeOnly.MinValue);
        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(DailyRecords(("AAPL", 100), ("MSFT", 200)));

        await CreateShortVolumeService().Import(CancellationToken.None);
        _finraClient.ClearReceivedCalls();

        // Delist MSFT -> stamps AbsentSince and downloads NOTHING.
        var delisted = await _listingRepo.GetAll().SingleAsync(l => l.Id == msftListing.Id);
        delisted.DelistedOn = new DateOnly(2026, 3, 30);
        delisted.Active = false;
        await _listingRepo.SaveChanges();
        _dbContext.ChangeTracker.Clear();

        _now = BaseNow.AddHours(1);
        await CreateShortVolumeService().Import(CancellationToken.None);

        await _finraClient
            .DidNotReceive()
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
        var absentRow = await _coverageRepo
            .GetRow(ShortVolumeImportService.Dataset, msftListing.Id, "MSFT")
            .SingleAsync();
        absentRow.AbsentSince.Should().Be(_now.UtcDateTime);
        absentRow.OwedFrom.Should().BeNull();

        // Return MSFT -> owes only [AbsentSince.Date - 7 days, today] = [2026-03-23..2026-03-30],
        // NOT back to floor 2026-03-02!
        var relisted = await _listingRepo.GetAll().SingleAsync(l => l.Id == msftListing.Id);
        relisted.DelistedOn = null;
        relisted.Active = true;
        await _listingRepo.SaveChanges();
        _dbContext.ChangeTracker.Clear();

        _now = BaseNow.AddHours(2);
        await CreateShortVolumeService().Import(CancellationToken.None);

        await _finraClient
            .DidNotReceive()
            .GetDailyShortVolume(new DateOnly(2026, 3, 20), Arg.Any<CancellationToken>());
        await _finraClient
            .Received(1)
            .GetDailyShortVolume(new DateOnly(2026, 3, 23), Arg.Any<CancellationToken>());
        var returnedRow = await _coverageRepo
            .GetRow(ShortVolumeImportService.Dataset, msftListing.Id, "MSFT")
            .SingleAsync();
        returnedRow.AbsentSince.Should().BeNull();
        returnedRow.OwedFrom.Should().BeNull();
        returnedRow.OwedThrough.Should().BeNull();
    }

    [Fact]
    public async Task BadDirectoryGuard_DoesNotMarkMarketAbsentWhenOverHalfDisappears()
    {
        var (_, l1) = await SeedStock("AAA");
        var (_, l2) = await SeedStock("BBB");
        var (_, l3) = await SeedStock("CCC");
        var today = new DateOnly(2026, 3, 30);
        _workerOptions.MinSyncDate = today.ToDateTime(TimeOnly.MinValue);
        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(DailyRecords(("AAA", 10), ("BBB", 20), ("CCC", 30)));

        await CreateShortVolumeService().Import(CancellationToken.None);

        // Simulate transient bad directory read dropping 2 of 3 listings (1 < 3/2).
        var dropped = await _listingRepo
            .GetAll()
            .Where(l => l.Id == l2.Id || l.Id == l3.Id)
            .ToListAsync();
        foreach (var listing in dropped)
        {
            listing.Active = false;
            listing.DelistedOn = today;
        }
        await _listingRepo.SaveChanges();
        _dbContext.ChangeTracker.Clear();

        await CreateShortVolumeService().Import(CancellationToken.None);

        var rows = await _coverageRepo.GetByDataset(ShortVolumeImportService.Dataset).ToListAsync();
        rows.Should().OnlyContain(r => r.AbsentSince == null);
    }

    [Fact]
    public async Task IssuerReparenting_SameListingAndTicker_MakesZeroDownloads()
    {
        var (oldIssuer, appleListing) = await SeedStock("AAPL");
        var newIssuer = EquityIssuerSeed.Create(
            Id: Guid.NewGuid(),
            Ticker: "AAPL",
            Name: "New Parent Corp.",
            Cik: "CIK-NEW"
        );
        _issuerRepo.Add(newIssuer);
        await _issuerRepo.SaveChanges();
        _dbContext.ChangeTracker.Clear();

        var today = new DateOnly(2026, 3, 30);
        _workerOptions.MinSyncDate = today.ToDateTime(TimeOnly.MinValue);
        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(DailyRecords(("AAPL", 500)));

        // First deactivate newIssuer's auto-seeded listing so only appleListing is active.
        var extraListing = await _listingRepo
            .GetAll()
            .SingleAsync(l => l.Security.EquityIssuerId == newIssuer.Id);
        extraListing.Active = false;
        extraListing.DelistedOn = today;
        await _listingRepo.SaveChanges();
        _dbContext.ChangeTracker.Clear();

        await CreateShortVolumeService().Import(CancellationToken.None);
        _finraClient.ClearReceivedCalls();

        // Reparent appleListing's security to newIssuer (same EquityListingId + SourceTicker).
        var security = await _dbContext
            .Set<EquitySecurity>()
            .SingleAsync(s => s.Id == appleListing.EquitySecurityId);
        security.EquityIssuerId = newIssuer.Id;
        var presentation = await _dbContext
            .Set<EquityIssuerPresentation>()
            .SingleAsync(p => p.EquityIssuerId == newIssuer.Id);
        presentation.EquityListingId = appleListing.Id;
        var oldPres = await _dbContext
            .Set<EquityIssuerPresentation>()
            .SingleAsync(p => p.EquityIssuerId == oldIssuer.Id);
        oldPres.EquityListingId = extraListing.Id;
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        await CreateShortVolumeService().Import(CancellationToken.None);

        await _finraClient
            .DidNotReceive()
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CoalescedDeepBackfill_DrainsRecentImmediatelyHoldsDeepFor7DaysAndWritesDeltaOnly()
    {
        var (_, appleListing) = await SeedStock("AAPL");
        var deepDate = new DateOnly(2026, 3, 16); // outside recent=3 sessions AND outside 7d correction window
        var recentDate = new DateOnly(2026, 3, 30);
        _workerOptions.MinSyncDate = deepDate.ToDateTime(TimeOnly.MinValue);
        _finraOptions.OwedRecentSessions = 3;
        _finraOptions.OwedHistoryCoalesceDays = 7;

        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(DailyRecords(("AAPL", 100)));

        await CreateShortVolumeService().Import(CancellationToken.None);
        _finraClient.ClearReceivedCalls();

        var deepPartitionBefore = await _partitionRepo
            .GetPartition(
                ShortVolumeImportService.Dataset,
                FinraImportScope.WholeUniverseKey,
                deepDate
            )
            .AsNoTracking()
            .SingleAsync();

        // Add MSFT; return different AAPL volume on deepDate to prove delta backfill NEVER touches AAPL!
        var (_, msftListing) = await SeedStock("MSFT");
        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(DailyRecords(("AAPL", 999_999), ("MSFT", 300)));

        await CreateShortVolumeService().Import(CancellationToken.None);

        // Recent 3 sessions (Mar 30, 27, 26) drained immediately; deepDate (Mar 16) held back!
        await _finraClient
            .Received(1)
            .GetDailyShortVolume(recentDate, Arg.Any<CancellationToken>());
        await _finraClient
            .DidNotReceive()
            .GetDailyShortVolume(deepDate, Arg.Any<CancellationToken>());
        var msftCoverage = await _coverageRepo
            .GetRow(ShortVolumeImportService.Dataset, msftListing.Id, "MSFT")
            .AsNoTracking()
            .SingleAsync();
        msftCoverage.OwedFrom.Should().Be(deepDate);
        msftCoverage.OwedThrough.Should().Be(new DateOnly(2026, 3, 25));

        // Advance 7 days -> deep sweep becomes eligible and drains deepDate as delta-only!
        _now = BaseNow.AddDays(7);
        _finraClient.ClearReceivedCalls();
        await CreateShortVolumeService().DrainOwed(CancellationToken.None);

        await _finraClient.Received(1).GetDailyShortVolume(deepDate, Arg.Any<CancellationToken>());

        // MSFT got its row on deepDate, AAPL's existing row was NOT overwritten, and partition ImportedAt did NOT move!
        var deepRows = await _shortVolumeRepo.GetByDate(deepDate).AsNoTracking().ToListAsync();
        deepRows.Single(r => r.EquityListingId == msftListing.Id).ShortVolume.Should().Be(300);
        deepRows
            .Single(r => r.EquityListingId == appleListing.Id)
            .ShortVolume.Should()
            .Be(
                100,
                "delta backfill outside the correction window never touches non-owed listings"
            );

        var deepPartitionAfter = await _partitionRepo
            .GetPartition(
                ShortVolumeImportService.Dataset,
                FinraImportScope.WholeUniverseKey,
                deepDate
            )
            .AsNoTracking()
            .SingleAsync();
        deepPartitionAfter.ImportedAt.Should().Be(deepPartitionBefore.ImportedAt);

        var resolvedCoverage = await _coverageRepo
            .GetRow(ShortVolumeImportService.Dataset, msftListing.Id, "MSFT")
            .AsNoTracking()
            .SingleAsync();
        resolvedCoverage.OwedFrom.Should().BeNull();
        resolvedCoverage.OwedThrough.Should().BeNull();
        resolvedCoverage.OwedSince.Should().BeNull();
    }

    [Fact]
    public async Task DeltaBackfill_AttributionConflict_IsolatesConflictingListingReportsOnceAndAdvances()
    {
        var (_, appleListing) = await SeedStock("AAPL");
        var deepDate = new DateOnly(2026, 3, 16);
        _workerOptions.MinSyncDate = deepDate.ToDateTime(TimeOnly.MinValue);
        _finraOptions.OwedHistoryCoalesceDays = 0;

        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(DailyRecords(("AAPL", 100)));
        await CreateShortVolumeService().Import(CancellationToken.None);

        var (_, conflictListing) = await SeedStock("CONF");
        var (_, cleanListing) = await SeedStock("CLEN");
        // Seed a conflicting historical row under another ticker on deepDate.
        _shortVolumeRepo.Add(
            new DailyShortVolume
            {
                EquityListingId = conflictListing.Id,
                ListedTicker = "OLDCONF",
                Date = deepDate,
                ShortVolume = 42,
                TotalVolume = 84,
            }
        );
        await _shortVolumeRepo.SaveChanges();
        _dbContext.ChangeTracker.Clear();

        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(DailyRecords(("CONF", 999), ("CLEN", 777)));

        await CreateShortVolumeService().Import(CancellationToken.None);

        // Stored row under OLDCONF kept untouched; cleanListing committed normally!
        var storedConflict = await _shortVolumeRepo
            .GetByDate(deepDate)
            .SingleAsync(r => r.EquityListingId == conflictListing.Id);
        storedConflict.ListedTicker.Should().Be("OLDCONF");
        storedConflict.ShortVolume.Should().Be(42);

        var storedClean = await _shortVolumeRepo
            .GetByDate(deepDate)
            .SingleAsync(r => r.EquityListingId == cleanListing.Id);
        storedClean.ShortVolume.Should().Be(777);

        // Conflict recorded on FinraListingCoverage and cursor advanced past deepDate!
        var conflictCoverage = await _coverageRepo
            .GetRow(ShortVolumeImportService.Dataset, conflictListing.Id, "CONF")
            .SingleAsync();
        conflictCoverage.LastConflictDate.Should().Be(deepDate);
        conflictCoverage.OwedFrom.Should().BeNull();
        conflictCoverage.OwedThrough.Should().BeNull();

        await _errorReporter
            .Received(1)
            .Report(
                ErrorSource.FinraScraper,
                "ShortVolume.AttributionConflict",
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<string>()
            );
    }

    [Fact]
    public async Task DrainOwed_HttpTransportError_StopsImmediatelyAndLeavesCursorUnadvanced()
    {
        var (_, _) = await SeedStock("AAPL");
        var d16 = new DateOnly(2026, 3, 16);
        var d17 = new DateOnly(2026, 3, 17);
        _workerOptions.MinSyncDate = d16.ToDateTime(TimeOnly.MinValue);
        _finraOptions.OwedHistoryCoalesceDays = 0;

        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(DailyRecords(("AAPL", 100)));
        await CreateShortVolumeService().Import(CancellationToken.None);

        var (_, msftListing) = await SeedStock("MSFT");
        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(DailyRecords(("MSFT", 200)));
        // 403 on a historical date in DrainOwed is a transport failure and must stop the drain!
        _finraClient
            .GetDailyShortVolume(d17, Arg.Any<CancellationToken>())
            .Returns<List<ShortVolumeRecord>>(_ =>
                throw new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden)
            );

        _finraClient.ClearReceivedCalls();
        await CreateShortVolumeService().DrainOwed(CancellationToken.None);

        await _finraClient.DidNotReceive().GetDailyShortVolume(d16, Arg.Any<CancellationToken>());
        var coverage = await _coverageRepo
            .GetRow(ShortVolumeImportService.Dataset, msftListing.Id, "MSFT")
            .SingleAsync();
        coverage.OwedThrough.Should().Be(d17);
    }

    [Fact]
    public async Task ImportToday_Treats403AsUnpublishedAndSkipsListingMapQuery()
    {
        var today = new DateOnly(2026, 3, 30);
        _workerOptions.MinSyncDate = today.ToDateTime(TimeOnly.MinValue);

        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        _finraClient
            .GetDailyShortVolume(today, Arg.Any<CancellationToken>())
            .Returns<List<ShortVolumeRecord>>(_ =>
                throw new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden)
            );

        var service = new ShortVolumeImportService(
            scopeFactory,
            Substitute.For<ILogger<ShortVolumeImportService>>(),
            _finraClient,
            new TickerMapService(scopeFactory),
            _errorReporter,
            Options.Create(_workerOptions),
            Options.Create(_finraOptions),
            new FinraImportPartitionTracker(_partitionRepo),
            _timeProvider
        );

        await service.ImportToday(CancellationToken.None);

        // Fetched today before ever touching the DB ticker map!
        await _finraClient.Received(1).GetDailyShortVolume(today, Arg.Any<CancellationToken>());
        scopeFactory.DidNotReceive().CreateScope();
        _partitionRepo.GetAll().Should().BeEmpty();
    }

    [Fact]
    public async Task EveningPoll_DoesZeroHistoricalBackfillWhenTodayIsMissing()
    {
        await SeedStock("AAPL");
        // Wednesday 2026-03-25 16:30 ET, with historical dates back to 2026-03-16 unmarked!
        var pollNow = new DateTimeOffset(
            TimeZoneInfo.ConvertTimeToUtc(
                new DateTime(2026, 3, 25, 16, 30, 0, DateTimeKind.Unspecified),
                UsMarketCalendar.EasternTimeZone
            ),
            TimeSpan.Zero
        );
        _now = pollNow;
        _workerOptions.MinSyncDate = new DateTime(2026, 3, 16);

        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns<List<ShortVolumeRecord>>(_ =>
                throw new HttpRequestException("Not Found", null, HttpStatusCode.NotFound)
            );
        _finraClient.GetShortInterestSettlementDates().Returns(new List<DateOnly>());
        _finraClient
            .GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>())
            .Returns(new List<OffExchangeWeeklyRecord>());

        var shortVolume = CreateShortVolumeService();
        var scopeFactory = CreateScopeFactory();
        var shortInterest = new ShortInterestImportService(
            scopeFactory,
            Substitute.For<ILogger<ShortInterestImportService>>(),
            _finraClient,
            new TickerMapService(scopeFactory),
            _errorReporter,
            Options.Create(_workerOptions),
            new OverTheCounterUnlistedLines()
        );
        var offExchange = CreateOffExchangeService();
        var workerScopeFactory = ServiceScopeSubstitute.Create(
            (typeof(ShortVolumeImportService), shortVolume),
            (typeof(ShortInterestImportService), shortInterest),
            (typeof(OffExchangeVolumeImportService), offExchange),
            (typeof(ShortInterestRepository), new ShortInterestRepository(_dbContext))
        );
        var worker = new TestableWorker(
            workerScopeFactory,
            _errorReporter,
            Options.Create(_finraOptions),
            pollNow
        );

        await worker.RunCycle(CancellationToken.None);

        // Only today (2026-03-25) was fetched — ZERO historical dates!
        await _finraClient
            .Received(1)
            .GetDailyShortVolume(new DateOnly(2026, 3, 25), Arg.Any<CancellationToken>());
        await _finraClient
            .DidNotReceive()
            .GetDailyShortVolume(
                Arg.Is<DateOnly>(d => d != new DateOnly(2026, 3, 25)),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task DrainOwed_StopsBeforeDeadline()
    {
        await SeedStock("AAPL");
        _workerOptions.MinSyncDate = new DateTime(2026, 3, 10);
        // Stop deadline already passed -> 0 downloads!
        await CreateShortVolumeService()
            .DrainOwed(CancellationToken.None, stopBeforeUtc: BaseNow.AddMinutes(-1));

        await _finraClient
            .DidNotReceive()
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OffExchangeImport_EmptyUniverse_WritesNoMarkersAndCallsNoApi()
    {
        _workerOptions.MinSyncDate = new DateTime(2026, 3, 1);

        await CreateOffExchangeService().Import(CancellationToken.None);

        await _finraClient.DidNotReceive().GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>());
        _partitionRepo.GetAll().Should().BeEmpty();
    }

    [Fact]
    public async Task OffExchangeImport_AddedListing_DrainsOwedOldWeeksImmediatelyAsDelta()
    {
        var (_, appleListing) = await SeedStock("AAPL");
        // 2026-03-30 is a Monday; 12 weeks back is outside the 8-week correction lookback window.
        var oldWeek = new DateOnly(2026, 3, 30).AddDays(-7 * 12);
        _workerOptions.MinSyncDate = oldWeek.ToDateTime(TimeOnly.MinValue);

        _finraClient
            .GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>())
            .Returns(WeeklyRecords(("AAPL", 1_000)));
        await CreateOffExchangeService().Import(CancellationToken.None);
        _finraClient.ClearReceivedCalls();

        var (_, msftListing) = await SeedStock("MSFT");
        _finraClient
            .GetWeeklyOffExchangeVolume(Arg.Any<DateOnly>())
            .Returns(WeeklyRecords(("AAPL", 999_999), ("MSFT", 500)));

        // Drains immediately (no 7-day wait on weekly!) and writes delta-only for oldWeek!
        await CreateOffExchangeService().Import(CancellationToken.None);

        await _finraClient.Received(1).GetWeeklyOffExchangeVolume(oldWeek);
        var oldRows = await _offExchangeRepo.GetByWeek(oldWeek).AsNoTracking().ToListAsync();
        oldRows.Single(r => r.EquityListingId == msftListing.Id).AtsVolume.Should().Be(500);
        oldRows.Single(r => r.EquityListingId == appleListing.Id).AtsVolume.Should().Be(1_000);
    }

    private sealed class TestableWorker(
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<FinraScraperOptions> options,
        DateTimeOffset now
    )
        : FinraScraperWorker(
            Substitute.For<ILogger<FinraScraperWorker>>(),
            scopeFactory,
            errorReporter,
            options
        )
    {
        protected override DateTimeOffset UtcNow() => now;

        public Task RunCycle(CancellationToken ct) => DoWork(ct);
    }
}
