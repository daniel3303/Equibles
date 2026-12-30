using System.Net;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Calendars;
using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Finra.Data.Models;
using Equibles.Finra.HostedService.Configuration;
using Equibles.Finra.HostedService.Models;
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

[Collection(ParadeDbCollection.Name)]
public class RetiredShortVolumeImportServiceTests : ParadeDbMcpTestBase
{
    // Eight trading days, Monday 21 June through Wednesday 30 June 2021.
    private static readonly DateOnly Floor = new(2021, 6, 21);
    private static readonly DateOnly Delisted = new(2021, 6, 30);

    private readonly IFinraClient _finraClient = Substitute.For<IFinraClient>();
    private readonly FinraScraperOptions _options = new();
    private readonly WorkerOptions _workerOptions = new()
    {
        MinSyncDate = Floor.ToDateTime(TimeOnly.MinValue),
    };
    private int _nextCik = 990100;

    public RetiredShortVolumeImportServiceTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private RetiredShortVolumeImportService Service()
    {
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(DbContext)),
            (typeof(EquityListingRepository), new EquityListingRepository(DbContext)),
            (
                typeof(EquityIssuerTickerEvidenceRepository),
                new EquityIssuerTickerEvidenceRepository(DbContext)
            ),
            (typeof(DailyShortVolumeRepository), new DailyShortVolumeRepository(DbContext))
        );
        return new RetiredShortVolumeImportService(
            scopeFactory,
            NullLogger<RetiredShortVolumeImportService>(),
            _finraClient,
            new TickerMapService(scopeFactory),
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(_workerOptions),
            Options.Create(_options),
            new FinraImportPartitionTracker(new FinraImportPartitionRepository(DbContext)),
            TimeProvider.System
        );
    }

    private async Task Import()
    {
        DbContext.ChangeTracker.Clear();
        await Service().Import(CancellationToken.None);
        DbContext.ChangeTracker.Clear();
    }

    private async Task<EquityListing> Seed(string ticker, DateOnly? delistedOn, bool active = false)
    {
        var issuer = Equibles.TestSupport.EquityIssuerSeed.Create(
            Cik: $"{_nextCik++:D10}",
            Ticker: ticker,
            Name: $"{ticker} {_nextCik}",
            Active: active,
            DelistedOn: delistedOn
        );
        DbContext.Add(issuer);
        await DbContext.SaveChangesAsync();
        return issuer.Presentation.Listing;
    }

    private async Task Store(EquityListing listing, string ticker, DateOnly date)
    {
        DbContext.Add(
            new DailyShortVolume
            {
                EquityListingId = listing.Id,
                ListedTicker = ticker,
                Date = date,
                ShortVolume = 5,
                TotalVolume = 6,
                Market = "S",
            }
        );
        await DbContext.SaveChangesAsync();
    }

    private void FilesCarry(params ShortVolumeRecord[] records) =>
        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(records.ToList());

    private static ShortVolumeRecord Record(string symbol, decimal shortVolume, string market) =>
        new()
        {
            Symbol = symbol,
            ShortVolume = shortVolume,
            ShortExemptVolume = 1,
            TotalVolume = shortVolume * 2,
            MarketCode = market,
        };

    private static List<DateOnly> TradingDays(DateOnly from, DateOnly through) =>
        Enumerable
            .Range(0, through.DayNumber - from.DayNumber + 1)
            .Select(from.AddDays)
            .Where(UsMarketCalendar.IsTradingDay)
            .ToList();

    private Task<List<DailyShortVolume>> Rows(EquityListing listing) =>
        DbContext
            .Set<DailyShortVolume>()
            .AsNoTracking()
            .Where(row => row.EquityListingId == listing.Id)
            .OrderBy(row => row.Date)
            .ToListAsync();

    private Task<List<FinraImportPartition>> Partitions() =>
        DbContext
            .Set<FinraImportPartition>()
            .AsNoTracking()
            .OrderBy(row => row.PartitionDate)
            .ToListAsync();

    // The dates asked of FINRA since the last call, in order.
    private List<DateOnly> TakeRequestedDates()
    {
        var dates = _finraClient
            .ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IFinraClient.GetDailyShortVolume))
            .Select(call => (DateOnly)call.GetArguments()[0])
            .ToList();
        _finraClient.ClearReceivedCalls();
        return dates;
    }

    [Fact]
    public async Task Import_RetiredListing_FilesItsHistoryUnderItsOwnDataset()
    {
        var retired = await Seed("GONE", Delisted);
        var active = await Seed("LIVE", null, active: true);
        FilesCarry(
            Record("GONE", 100.25m, "Q"),
            Record("GONE", 50.5m, "N"),
            // A preferred line of another security, and a symbol the live import owns.
            Record("GoNE", 900, "Q"),
            Record("LIVE", 800, "Q")
        );

        await Import();

        var rows = await Rows(retired);
        rows.Select(row => row.Date).Should().Equal(TradingDays(Floor, Delisted));
        rows.Should()
            .OnlyContain(row =>
                row.ListedTicker == "GONE"
                && row.ShortVolume == 150.75m
                && row.ShortExemptVolume == 2
                && row.TotalVolume == 301.5m
                && row.Market == "N,Q"
            );
        (await Rows(active)).Should().BeEmpty();
        var partitions = await Partitions();
        partitions.Select(row => row.PartitionDate).Should().Equal(TradingDays(Floor, Delisted));
        // The live dataset's markers prove the live universe complete, so none may appear.
        partitions
            .Should()
            .OnlyContain(row =>
                row.Dataset == RetiredShortVolumeImportService.Dataset
                && row.ScopeKey.StartsWith("retired:")
            );
    }

    [Fact]
    public async Task Import_StoredRows_AreNeverChangedOrDeleted()
    {
        var retired = await Seed("GONE", Delisted);
        var onlyCaseVariant = await Seed("PREF", Delisted);
        await Store(retired, "GONE", new DateOnly(2021, 6, 21));
        await Store(retired, "PRIOR", new DateOnly(2021, 6, 22));
        // The files carry only PReF: the live import deletes such a row as a case-fold leftover.
        await Store(onlyCaseVariant, "PREF", new DateOnly(2021, 6, 23));
        FilesCarry(Record("GONE", 100, "Q"), Record("PReF", 900, "Q"));

        await Import();

        var rows = await Rows(retired);
        rows.Select(row => row.Date).Should().Equal(TradingDays(Floor, Delisted));
        rows.Take(2)
            .Select(row => (row.ListedTicker, row.ShortVolume, row.Market))
            .Should()
            .Equal(("GONE", 5m, "S"), ("PRIOR", 5m, "S"));
        rows.Skip(2).Should().OnlyContain(row => row.ShortVolume == 100);
        (await Rows(onlyCaseVariant)).Should().ContainSingle().Which.ShortVolume.Should().Be(5);
    }

    [Fact]
    public async Task Import_CompletedDates_AreReadAgainOnlyWhenTheirListingsChange()
    {
        await Seed("GONE", Delisted);
        FilesCarry(Record("GONE", 100, "Q"), Record("ALSO", 70, "Q"));
        await Import();
        TakeRequestedDates().Should().HaveCount(8);

        await Import();
        TakeRequestedDates().Should().BeEmpty();

        var second = await Seed("ALSO", new DateOnly(2021, 6, 23));
        await Import();

        var changed = TradingDays(Floor, new DateOnly(2021, 6, 23));
        TakeRequestedDates().Should().BeEquivalentTo(changed);
        (await Rows(second)).Select(row => row.Date).Should().Equal(changed);
    }

    [Fact]
    public async Task Import_CycleCap_ReadsTheNewestDatesFirst()
    {
        await Seed("GONE", Delisted);
        FilesCarry(Record("GONE", 100, "Q"));
        _options.RetiredShortVolumeBackfillDatesPerCycle = 3;
        var newestFirst = TradingDays(Floor, Delisted).AsEnumerable().Reverse().ToList();

        await Import();
        TakeRequestedDates().Should().Equal(newestFirst.Take(3));

        await Import();
        TakeRequestedDates().Should().Equal(newestFirst.Skip(3).Take(3));
    }

    [Fact]
    public async Task Import_FailedDates_StayRetryableWithoutStoppingTheRest()
    {
        var retired = await Seed("GONE", Delisted);
        var unpublished = new DateOnly(2021, 6, 30);
        var unavailable = new DateOnly(2021, 6, 29);
        var malformed = new DateOnly(2021, 6, 28);
        FilesCarry(Record("GONE", 100, "Q"));
        _finraClient
            .GetDailyShortVolume(unpublished, Arg.Any<CancellationToken>())
            .Returns<List<ShortVolumeRecord>>(_ =>
                throw new HttpRequestException("missing", null, HttpStatusCode.NotFound)
            );
        _finraClient
            .GetDailyShortVolume(unavailable, Arg.Any<CancellationToken>())
            .Returns<List<ShortVolumeRecord>>(_ => throw new HttpRequestException("down"));
        _finraClient
            .GetDailyShortVolume(malformed, Arg.Any<CancellationToken>())
            .Returns<List<ShortVolumeRecord>>(_ => throw new InvalidDataException("bad file"));

        await Import();

        var imported = TradingDays(Floor, malformed.AddDays(-1));
        (await Partitions()).Select(row => row.PartitionDate).Should().Equal(imported);
        (await Rows(retired)).Select(row => row.Date).Should().Equal(imported);
        TakeRequestedDates();
        await Import();
        TakeRequestedDates().Should().Equal(unpublished, unavailable, malformed);
    }

    [Fact]
    public async Task Import_ListingTradingAgain_GetsNoRows()
    {
        var retired = await Seed("BACK", Delisted);
        // It returns while the pass fetches its first file, after the plan admitted it.
        _finraClient
            .GetDailyShortVolume(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await using var other = Fixture.CreateDbContext();
                await other
                    .Set<EquityListing>()
                    .Where(row => row.Id == retired.Id)
                    .ExecuteUpdateAsync(set =>
                        set.SetProperty(row => row.Active, true)
                            .SetProperty(row => row.DelistedOn, (DateOnly?)null)
                    );
                return new List<ShortVolumeRecord> { Record("BACK", 100, "Q") };
            });

        await Import();

        (await Rows(retired)).Should().BeEmpty();
        (await Partitions()).Should().HaveCount(8, "the files were read, only the listing left");
        TakeRequestedDates();
        await Import();
        TakeRequestedDates().Should().BeEmpty();
    }

    [Fact]
    public async Task Import_TickerFilter_ReadsOnlyThoseListingsUnderItsOwnScope()
    {
        var wanted = await Seed("GONE", Delisted);
        var other = await Seed("ALSO", Delisted);
        _workerOptions.TickersToSync = ["GONE"];
        FilesCarry(Record("GONE", 100, "Q"), Record("ALSO", 70, "Q"));

        await Import();

        (await Rows(wanted)).Should().HaveCount(8);
        (await Rows(other)).Should().BeEmpty();
        (await Partitions())
            .Should()
            .OnlyContain(row => row.ScopeKey.StartsWith("retired-filter:"));
    }

    [Fact]
    public async Task BuildPlan_ReadsEveryStoredClaimWithoutFetchingOrWriting()
    {
        var started = await Seed("START", Delisted);
        var tightened = await Seed("CLAIM", Delisted);
        var former = await Seed("OLDV", Delisted);
        var undated = await Seed("ROCC", Delisted);
        await Seed("ROCC", null);
        var held = await Seed("HELD", Delisted);
        var holder = await Seed("HELD", null, active: true);
        var late = await Seed("LATE", _options.RetiredShortVolumeDelistedBefore);
        var startsOn = new DateOnly(2021, 6, 24);
        DbContext.Add(
            new EquityListingSymbolStart
            {
                EquityListingId = started.Id,
                Ticker = "START",
                StartsOn = startsOn,
                EvidenceSource = "test",
            }
        );
        DbContext.Add(
            new EquityListingFormerSymbol
            {
                EquityListingId = holder.Id,
                Ticker = "OLDV",
                HeldFrom = Floor,
                HeldThrough = startsOn,
                EvidenceSource = "test",
            }
        );
        var claimant = await DbContext
            .Set<EquityListing>()
            .Where(row => row.Id == late.Id)
            .Select(row => row.Security.EquityIssuerId)
            .SingleAsync();
        foreach (var filed in new[] { new DateOnly(2020, 2, 3), new DateOnly(2021, 5, 26) })
            DbContext.Add(
                new EquityIssuerTickerEvidence
                {
                    EquityIssuerId = claimant,
                    Ticker = "CLAIM",
                    FiledDate = filed,
                    SourceDocumentId = Guid.NewGuid(),
                    AccessionNumber = "0000990100-21-000001",
                }
            );
        await DbContext.SaveChangesAsync();
        DbContext.ChangeTracker.Clear();

        var plan = await Service().BuildPlan(CancellationToken.None);

        plan.Admitted.Select(row => (row.Listing.EquityListingId, row.From, row.Through))
            .Should()
            .BeEquivalentTo([
                (started.Id, startsOn, Delisted),
                (tightened.Id, new DateOnly(2021, 6, 26), Delisted),
                (former.Id, Floor, Delisted),
            ]);
        plan.Refused.Select(row => (row.Listing.EquityListingId, row.Reason))
            .Should()
            .BeEquivalentTo([
                (undated.Id, RetiredShortVolumeRefusalReason.UndatedInactiveSibling),
                (held.Id, RetiredShortVolumeRefusalReason.SymbolHeldByAnotherListing),
            ]);
        plan.AdmittedOn(startsOn).Keys.Should().Equal("START");
        plan.AdmittedOn(startsOn.AddDays(1)).Keys.Should().BeEquivalentTo("START", "OLDV");
        _finraClient.ReceivedCalls().Should().BeEmpty();
        (await Partitions()).Should().BeEmpty();
        (await DbContext.Set<DailyShortVolume>().AnyAsync()).Should().BeFalse();
    }
}
