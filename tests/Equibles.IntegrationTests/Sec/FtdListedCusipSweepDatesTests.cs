using System.IO.Compression;
using System.Net;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;
using Equibles.Sec.Repositories;
using Equibles.Worker;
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
    public async Task BackfillListedTickerCusips_ArchiveReadThrough_DatesEachClaimAndLeavesItsOwner()
    {
        await Seed();
        var unread = await PlaceFrontierBefore(olderFiles: 1);
        var logger = new CapturingLogger();
        var archive = Archive(unread[0], BitqRows);

        await CreateSweep(archive, logger).BackfillListedTickerCusips(CancellationToken.None);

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
    public async Task BackfillListedTickerCusips_FileTemporarilyUnreadable_KeepsTheSpanButLeavesClaimsUndated(
        int olderFiles
    )
    {
        await Seed();
        var unread = await PlaceFrontierBefore(olderFiles);
        var archive = Archive(unread[0], BitqRows, failing: unread[1]);

        await CreateSweep(archive, new CapturingLogger())
            .BackfillListedTickerCusips(CancellationToken.None);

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
                    Name = FtdImportService.ListedCusipSweepCursorName,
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

    private FtdImportService CreateSweep(ISecEdgarClient archive, CapturingLogger logger)
    {
        var context = FreshContext();
        var tickerMaps = ServiceScopeSubstitute.Create(
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(context)),
            (typeof(EquityListingRepository), new EquityListingRepository(context))
        );
        var scopes = ServiceScopeSubstitute.Create(
            (typeof(BackfillStateRepository), new BackfillStateRepository(context)),
            (typeof(EquityIssuerRepository), new EquityIssuerRepository(context)),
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

    private async Task<
        Dictionary<Guid, (Guid Owner, DateOnly? First, DateOnly? Last)>
    > Claims()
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
