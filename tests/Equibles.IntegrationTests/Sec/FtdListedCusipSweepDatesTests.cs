using System.IO.Compression;
using System.Net;
using System.Text;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Messaging.Contracts.CommonStocks;
using Equibles.Prices.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Sec;

/// <summary>
/// Pins the settlement dates the listed-CUSIP sweep gives claims, on BITQ's recorded archive rows:
/// the fund traded under 301505624 until 2025-10-27 and under 09175C103 from 2025-10-28, and both
/// claims sit on the trust the archive first recorded them on while another trust presents the
/// symbol. The dates reach the claims only once the archive is read through, and never move them.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class FtdListedCusipSweepDatesTests : IAsyncLifetime
{
    private const string Header = "SETTLEMENT DATE|CUSIP|SYMBOL|QUANTITY (FAILS)|DESCRIPTION|PRICE";

    // Recorded rows: the first and last the archive pairs each CUSIP with BITQ.
    private static readonly string[] BitqRows =
    [
        "20210514|301505624|BITQ|52490|EXCHANGE TRADED CONCEPTS TR BI|21.49",
        "20251027|301505624|BITQ|598|EXCHANGE TRADED CONCEPTS TR BI|28.72",
        "20251028|09175C103|BITQ|16442|BITWISE CRYPTO IND INNOVATORS |29.45",
        "20261112|09175C103|BITQ|1|BITWISE CRYPTO IND INNOVATORS |19.20",
    ];

    private readonly ParadeDbFixture _fixture;
    private readonly List<EquiblesFinancialDbContext> _contexts = [];
    private Guid _earlierTrustId;
    private Guid _earlierClaimId;
    private Guid _laterClaimId;

    public FtdListedCusipSweepDatesTests(ParadeDbFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => _fixture.ResetAsync();

    public Task DisposeAsync()
    {
        foreach (var context in _contexts)
            context.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task BackfillListedCusipSettlementDates_ArchiveReadThrough_DatesEachClaimAndLeavesItsOwner()
    {
        await Seed();
        var unread = await PlaceFrontierBefore(olderFiles: 1);
        var logger = new CapturingLogger();
        var archive = Archive(unread[0], BitqRows);

        await CreateSweep(archive, logger)
            .BackfillListedCusipSettlementDates(CancellationToken.None);

        var claims = await Claims();
        claims[_earlierClaimId]
            .Should()
            .Be((_earlierTrustId, new DateOnly(2021, 5, 14), new DateOnly(2025, 10, 27)));
        claims[_laterClaimId]
            .Should()
            .Be((_earlierTrustId, new DateOnly(2025, 10, 28), new DateOnly(2026, 11, 12)));
        // A file SEC has not published yet is the archive's edge: no warning, no stack.
        logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
        logger
            .Entries.Should()
            .Contain(entry =>
                entry.Level == LogLevel.Information
                && entry.Exception == null
                && entry.Message.Contains(unread[1])
            );
    }

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public async Task BackfillListedCusipSettlementDates_FileTemporarilyUnreadable_KeepsTheSpanButLeavesClaimsUndated(
        int olderFiles
    )
    {
        await Seed();
        var unread = await PlaceFrontierBefore(olderFiles);
        var archive = Archive(unread[0], BitqRows, failing: unread[1]);

        await CreateSweep(archive, new CapturingLogger())
            .BackfillListedCusipSettlementDates(CancellationToken.None);

        // Half a read could show a claim starting after a stretch that in fact overlaps it.
        var claims = await Claims();
        claims[_earlierClaimId].Should().Be((_earlierTrustId, null, null));
        claims[_laterClaimId].Should().Be((_earlierTrustId, null, null));
        await using var read = FreshContext();
        (await read.Set<FailToDeliverCusipSpan>().SingleAsync(span => span.Cusip == "09175C103"))
            .Should()
            .BeEquivalentTo(
                new FailToDeliverCusipSpan
                {
                    Cusip = "09175C103",
                    Symbol = "BITQ",
                    FirstSettledOn = new DateOnly(2025, 10, 28),
                    LastSettledOn = new DateOnly(2026, 11, 12),
                }
            );
    }

    [Fact]
    public async Task SettlementReplay_RecycledReferenceSymbol_OnlyForwardCaptureRecordsAClaim()
    {
        const string earlierCusip = "26441C303";
        const string currentCusip = "66538J290";
        const string existingClaimCursor = "Ftd.ListedCusipSweepV3";
        var bus = Substitute.For<IBus>();
        var unread = await PlaceFrontierBefore(olderFiles: 1);
        var claimFloor = FtdImportService.FrontierOf(unread[0]);
        await using (var seed = FreshContext())
        {
            seed.Add(
                Equibles.TestSupport.EquityIssuerSeed.Create(
                    Ticker: "NLFT",
                    Name: "Northern Lights Fund Trust",
                    Cik: "1314414",
                    SecondaryTickers: ["DUKH"],
                    ReferenceTickers: ["DUKH"]
                )
            );
            seed.Add(new BackfillState { Name = existingClaimCursor, Floor = claimFloor });
            await seed.SaveChangesAsync();
        }

        // DUKH was reused after Duke Energy's former security. Fail once at the next file.
        var archive = Archive(
            unread[0],
            ["20211008|26441C303|DUKH|1923|DUKE ENERGY CORP NEW 5.125% JR|25.28"],
            failing: unread[1]
        );
        await CreateSweep(archive, new CapturingLogger(), bus)
            .BackfillListedCusipSettlementDates(CancellationToken.None);
        var forwardArchive = Archive(
            unread[1],
            ["20240712|66538J290|DUKH|795|NORTHERN LTS FD TR|25.18"]
        );
        await CreateSweep(forwardArchive, new CapturingLogger(), bus)
            .BackfillListedCusipSettlementDates(CancellationToken.None);

        await using var verify = FreshContext();
        var earlier = await verify
            .Set<FailToDeliverCusipSpan>()
            .SingleAsync(span => span.Cusip == earlierCusip);
        earlier.LastSettledOn.Should().Be(new DateOnly(2021, 10, 8));
        (await verify.Set<EquityListingCusipEvidence>().CountAsync()).Should().Be(0);
        (await verify.Set<BackfillState>().SingleAsync(state => state.Name == existingClaimCursor))
            .Floor.Should()
            .Be(claimFloor);
        await bus.DidNotReceive()
            .Publish(Arg.Any<StockCusipChanged>(), Arg.Any<CancellationToken>());

        await CreateSweep(forwardArchive, new CapturingLogger(), bus)
            .BackfillListedTickerCusips(CancellationToken.None);

        var claim = await verify.Set<EquityListingCusipEvidence>().SingleAsync();
        claim.Cusip.Should().Be(currentCusip);
        await bus.Received(1)
            .Publish(
                Arg.Is<StockCusipChanged>(change => change.ChangedCusips.Contains(currentCusip)),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task ListedSweep_FileShowsTheNumberStillTrading_JudgesItByThatFile()
    {
        // The stored span stops well before the fund's first price; the file being read does not.
        var unread = await PlaceFrontierBefore(olderFiles: 1);
        var trust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "PAAA",
            Name: "PGIM ETF Trust",
            Cik: "1727074",
            EntityType: "investment",
            SecondaryTickers: ["PINC"],
            ReferenceTickers: ["PINC"],
            PriceHistoryBackfilledTickers: ["PINC"]
        );
        await using (var seed = FreshContext())
        {
            seed.Add(trust);
            seed.Add(
                new BackfillState
                {
                    Name = FtdImportService.ListedCusipSweepCursorName,
                    Floor = FtdImportService.FrontierOf(unread[0]).AddMonths(-1),
                }
            );
            seed.Add(
                new FailToDeliverCusipSpan
                {
                    Cusip = "69344A719",
                    Symbol = "PINC",
                    FirstSettledOn = new DateOnly(2026, 4, 1),
                    LastSettledOn = new DateOnly(2026, 4, 2),
                }
            );
            seed.Add(
                new EquityDailyStockPrice
                {
                    EquityListingId = trust
                        .Securities.SelectMany(security => security.Listings)
                        .Single(listing => listing.Ticker == "PINC")
                        .Id,
                    SourceTicker = "PINC",
                    Date = new DateOnly(2026, 6, 11),
                    Open = 25,
                    High = 25,
                    Low = 25,
                    Close = 25,
                    AdjustedClose = 25,
                }
            );
            await seed.SaveChangesAsync();
        }

        await CreateSweep(
                Archive(unread[0], ["20260901|69344A719|PINC|100|PGIM ETF|25.10"]),
                new CapturingLogger()
            )
            .BackfillListedTickerCusips(CancellationToken.None);

        await using var verify = FreshContext();
        (await verify.Set<EquityListingCusipEvidence>().SingleAsync())
            .Cusip.Should()
            .Be("69344A719");
    }

    private async Task Seed()
    {
        var earlierTrust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "ETCT",
            Name: "Exchange Traded Concepts Trust",
            Cik: "1452937"
        );
        UsEquityDirectory.GetOrAddListing(earlierTrust, "BITQ").Active = false;
        // The trust trading the fund today presents the symbol, so it is a primary ticker now.
        var laterTrust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "BITQ",
            Name: "Bitwise Funds Trust",
            Cik: "1928561",
            ReferenceTickers: ["BITQ"]
        );
        // Any secondary listing, so the sweep has a symbol space to read against.
        var otherTrust = Equibles.TestSupport.EquityIssuerSeed.Create(
            Ticker: "XLBI",
            Name: "Sector Trust",
            Cik: "1064641",
            SecondaryTickers: ["XLE"]
        );
        _earlierTrustId = earlierTrust.Id;
        var earlierClaim = new EquityListingCusipEvidence
        {
            EquityIssuerId = earlierTrust.Id,
            ListedTicker = "BITQ",
            Cusip = "301505624",
        };
        var laterClaim = new EquityListingCusipEvidence
        {
            EquityIssuerId = earlierTrust.Id,
            ListedTicker = "BITQ",
            Cusip = "09175C103",
        };
        _earlierClaimId = earlierClaim.Id;
        _laterClaimId = laterClaim.Id;
        await using var seed = FreshContext();
        seed.Set<EquityIssuer>().AddRange(earlierTrust, laterTrust, otherTrust);
        seed.Set<EquityListingCusipEvidence>().AddRange(earlierClaim, laterClaim);
        await seed.SaveChangesAsync();
    }

    // Leaves the given number of files older than SEC's publication window unread, then the
    // window's own files, which this archive has not published.
    private async Task<List<string>> PlaceFrontierBefore(int olderFiles)
    {
        var all = FtdImportService.GetFileNames(new DateOnly(2017, 6, 1));
        var firstRecent = all.FindIndex(FtdImportService.IsRecentFtdFile);
        var start = firstRecent - olderFiles;
        await using var seed = FreshContext();
        seed.Set<BackfillState>()
            .Add(
                new BackfillState
                {
                    Name = FtdImportService.ListedCusipSettlementCursorName,
                    Floor = FtdImportService.FrontierOf(all[start - 1]),
                }
            );
        await seed.SaveChangesAsync();
        return all[start..];
    }

    // Serves the rows as one published file; every other file is unpublished, but for one that
    // fails as a transient server error.
    private static ISecEdgarClient Archive(string fileName, string[] rows, string failing = null)
    {
        var client = Substitute.For<ISecEdgarClient>();
        client
            .DownloadStream(Arg.Any<string>())
            .Returns(call =>
            {
                var url = call.Arg<string>();
                if (url.EndsWith(fileName))
                    return Task.FromResult(Zip(rows));
                var status =
                    failing != null && url.EndsWith(failing)
                        ? HttpStatusCode.BadGateway
                        : HttpStatusCode.NotFound;
                return Task.FromException<Stream>(
                    new HttpRequestException(status.ToString(), null, status)
                );
            });
        return client;
    }

    private static Stream Zip(string[] rows)
    {
        var buffer = new MemoryStream();
        using (var writer = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var stream = writer.CreateEntry("cnsfails.txt").Open();
            var bytes = Encoding.UTF8.GetBytes(string.Join('\n', [Header, .. rows]) + "\n");
            stream.Write(bytes, 0, bytes.Length);
        }
        buffer.Position = 0;
        return buffer;
    }

    private FtdImportService CreateSweep(
        ISecEdgarClient archive,
        CapturingLogger logger,
        IBus bus = null
    )
    {
        var context = FreshContext();
        var tickerMaps = ServiceScopeSubstitute.Create(
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(context)),
            (typeof(EquityListingRepository), new EquityListingRepository(context))
        );
        var scopes = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), context),
            (typeof(BackfillStateRepository), new BackfillStateRepository(context)),
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(context)),
            (
                typeof(EquityIdentityManager),
                new EquityIdentityManager(
                    new EquityIssuerRepository(context),
                    bus ?? Substitute.For<IBus>()
                )
            ),
            (
                typeof(FailToDeliverCusipSpanRepository),
                new FailToDeliverCusipSpanRepository(context)
            ),
            (typeof(TickerMapService), new TickerMapService(tickerMaps))
        );
        return new FtdImportService(
            scopes,
            archive,
            logger,
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(new WorkerOptions { TickersToSync = [] })
        );
    }

    private async Task<Dictionary<Guid, (Guid Owner, DateOnly? First, DateOnly? Last)>> Claims()
    {
        await using var read = FreshContext();
        return await read.Set<EquityListingCusipEvidence>()
            .ToDictionaryAsync(
                claim => claim.Id,
                claim => (claim.EquityIssuerId, claim.FirstSettledOn, claim.LastSettledOn)
            );
    }

    private EquiblesFinancialDbContext FreshContext()
    {
        var context = _fixture.CreateDbContext();
        _contexts.Add(context);
        return context;
    }

    private sealed class CapturingLogger : ILogger<FtdImportService>
    {
        public List<(LogLevel Level, string Message, Exception Exception)> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception exception,
            Func<TState, Exception, string> formatter
        ) => Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
