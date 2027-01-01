using System.IO.Compression;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Consumers;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Messaging.Contracts.CommonStocks;
using Equibles.TestSupport;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

[Collection(ParadeDbCollection.Name)]
public class HoldingsScopedNoticeTests(ParadeDbFixture fixture) : IAsyncLifetime
{
    private const string Archive = "2023q1_form13f.zip";
    private const string Reconciling = "*being reconciled with SEC filings*";
    private const string Unfinished = "*have not finished importing*";
    private const string ChangedNumber = "30303M102";
    private const string OtherNumber = "02079K107";
    private static readonly DateOnly Quarter = new(2022, 12, 31);

    private readonly EquityIssuer _changed = EquityIssuerSeed.Create(
        Ticker: "AAA",
        Name: "Changed issuer",
        Cusip: "037833100"
    );
    private readonly EquityIssuer _owner = EquityIssuerSeed.Create(
        Ticker: "BBB",
        Name: "Owner of the number",
        Cusip: ChangedNumber
    );
    private readonly EquityIssuer _unrelated = EquityIssuerSeed.Create(
        Ticker: "CCC",
        Name: "Unrelated issuer",
        Cusip: OtherNumber
    );

    public async Task InitializeAsync()
    {
        await fixture.ResetAsync();
        await using var db = fixture.CreateDbContext();
        db.AddRange(
            _changed,
            _owner,
            _unrelated,
            new ProcessedDataSet
            {
                FileName = Archive,
                ParserVersion = ProcessedDataSet.CurrentParserVersion,
            },
            new RealtimeSweepState
            {
                WorkerName = HoldingsImportCoverage.SweepWorkerName,
                SweptThrough = DateOnly.FromDateTime(DateTime.UtcNow),
                UpdatedAt = DateTime.UtcNow,
            },
            // Discovery reads the newest days while a rewound sweep is behind.
            new RealtimeSweepState
            {
                WorkerName = HoldingsImportCoverage.DiscoveryWorkerName,
                SweptThrough = DateOnly.FromDateTime(DateTime.UtcNow),
                UpdatedAt = DateTime.UtcNow,
            }
        );
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task OpenRequest_ShowsOnBothIssuersOfTheNumber_AndNowhereElse()
    {
        await Request(_changed, ChangedNumber);
        // The owner is the one of the day the request was made.
        await using (var db = fixture.CreateDbContext())
            await db.Set<EquitySecurity>()
                .Where(row => row.Cusip == ChangedNumber)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Cusip, (string)null));

        (await Reason(_changed)).Should().Match(Reconciling);
        (await Reason(_owner)).Should().Match(Reconciling);
        (await Reason(_unrelated)).Should().BeNull();
        (await PageWideReason()).Should().Match(Reconciling);
    }

    [Fact]
    public async Task ScannedRequest_KeepsTheNoticeUntilItsLastFilingIsResolved()
    {
        await Request(_changed, ChangedNumber);
        await Scan();
        await CatchUp();

        await using (var db = fixture.CreateDbContext())
        {
            (await db.Set<HoldingsCusipRescan>().SingleAsync()).CompletedAt.Should().NotBeNull();
            (await db.Set<HoldingsRescanFiling>().Select(row => row.AccessionNumber).ToListAsync())
                .Should()
                .BeEquivalentTo("original", "later");
        }
        (await Reason(_changed)).Should().Match(Reconciling);
        (await Reason(_owner)).Should().Match(Reconciling);
        // The filings it queued reach no other issuer.
        (await Reason(_unrelated))
            .Should()
            .BeNull();

        await Resolve("original");
        (await Reason(_owner)).Should().Match(Reconciling);

        await Resolve("later");
        (await Reason(_changed)).Should().BeNull();
        (await Reason(_owner)).Should().BeNull();
    }

    // The scan reads published archives only: newer filings are read again by the realtime sweep.
    [Fact]
    public async Task ScannedRequest_KeepsTheNoticeUntilTheSweepHasReadUpToTheDayOfTheScan()
    {
        await Request(_changed, ChangedNumber);
        await Scan();
        await Resolve("original");
        await Resolve("later");
        await ShouldShowOnlyOnTheNumbersIssuers();

        await RealtimeReplay();
        await ShouldShowOnlyOnTheNumbersIssuers();

        var scanned = await LastScanDay();
        await SweepThrough(scanned.AddDays(-1));
        await ShouldShowOnlyOnTheNumbersIssuers();

        await SweepThrough(scanned);
        (await Reason(_changed)).Should().BeNull();
        (await Reason(_owner)).Should().BeNull();
    }

    // Every rescan rewinds the sweep over days that earlier requests had already seen read again.
    [Fact]
    public async Task LaterRescan_DoesNotBringBackARequestTheSweepHadCaughtUpWith()
    {
        await Request(_owner, ChangedNumber);
        await ScanAndImport("original", "later");
        await CatchUp();

        await Request(_unrelated, OtherNumber);
        await ScanAndImport("other");
        (await Reason(_owner)).Should().BeNull();
        (await Reason(_unrelated)).Should().Match(Reconciling);

        await RealtimeReplay();
        (await Reason(_owner)).Should().BeNull();
        (await Reason(_unrelated)).Should().Match(Reconciling);

        await SweepThrough(await LastScanDay());
        (await Reason(_unrelated)).Should().BeNull();
    }

    [Fact]
    public async Task LaterRescan_KeepsTheNoticeOfARequestTheSweepHadNotCaughtUpWith()
    {
        await Request(_owner, ChangedNumber);
        await ScanAndImport("original", "later");
        await RealtimeReplay();

        await Request(_unrelated, OtherNumber);
        await ScanAndImport("other");
        await ShouldShowOnTheIssuersOfBothRequests();

        await RealtimeReplay();
        await ShouldShowOnTheIssuersOfBothRequests();

        await SweepThrough(await LastScanDay());
        (await Reason(_owner)).Should().BeNull();
        (await Reason(_unrelated)).Should().BeNull();
    }

    [Fact]
    public async Task TwoScansBeforeOneReplay_BothWait_FromTheFirst()
    {
        await Request(_owner, ChangedNumber);
        await ScanAndImport("original", "later");
        DateTime first;
        await using (var db = fixture.CreateDbContext())
            first = (await db.Set<HoldingsCusipRescan>().SingleAsync()).CompletedAt.Value;

        // The sweep still stands at today: it has read nothing again for the first batch.
        await Request(_unrelated, OtherNumber);
        await ScanAndImport("other");
        await ShouldShowOnTheIssuersOfBothRequests();
        await using (var db = fixture.CreateDbContext())
            (await new ProcessedDataSetRepository(db).GetRescanCatchUpSince(CancellationToken.None))
                .Should()
                .Be(first);

        await RealtimeReplay();
        await ShouldShowOnTheIssuersOfBothRequests();
    }

    [Fact]
    public async Task RequestCompletedWeeksAgo_ShowsNothing()
    {
        await using (var db = fixture.CreateDbContext())
        {
            db.Add(
                new HoldingsCusipRescan
                {
                    EquityIssuerId = _changed.Id,
                    AffectedIssuerIds = [_changed.Id, _owner.Id],
                    CompletedAt = DateTime.UtcNow.AddDays(-21),
                }
            );
            await db.SaveChangesAsync();
        }

        (await Reason(_changed)).Should().BeNull();
    }

    [Fact]
    public async Task ResolvedFiling_ReopenedForAnotherCause_DoesNotBringTheNoticeBack()
    {
        await Request(_changed, ChangedNumber);
        await Scan();
        await CatchUp();
        await Resolve("original");
        await Resolve("later");
        await using (var db = fixture.CreateDbContext())
            await new HoldingsImportFailureRepository(db).EnqueueRecovery(
                "original",
                "123",
                new DateOnly(2023, 2, 1),
                CancellationToken.None,
                reason: HoldingsImportFailureReason.StoredReplay
            );

        (await Reason(_changed)).Should().BeNull();
    }

    [Fact]
    public async Task ResolutionRefusedToAnOlderRecovery_KeepsTheFilingOwed()
    {
        await Request(_changed, ChangedNumber);
        await Scan();
        await CatchUp();
        await Resolve("original", attemptedBefore: DateTime.UtcNow.AddHours(-1));
        await Resolve("later", attemptedBefore: DateTime.UtcNow.AddHours(-1));

        (await Reason(_changed)).Should().Match(Reconciling);
    }

    [Fact]
    public async Task EachRequest_WaitsOnlyForTheFilingsThatNameItsNumbers()
    {
        await Request(_owner, ChangedNumber);
        await Request(_unrelated, OtherNumber);
        await Scan();
        await CatchUp();

        await Resolve("other");

        (await Reason(_unrelated)).Should().BeNull();
        (await Reason(_owner)).Should().Match(Reconciling);
    }

    [Fact]
    public async Task QueuedFilingThatFailsForItsOwnReason_CountsForEveryIssuerAgain()
    {
        await Request(_changed, ChangedNumber);
        await Scan();
        await CatchUp();
        await using (var db = fixture.CreateDbContext())
            await new HoldingsImportFailureRepository(db).Record(
                "original",
                "123",
                new DateOnly(2023, 2, 1),
                Quarter,
                HoldingsImportFailureReason.ImportFailed,
                CancellationToken.None
            );

        (await Reason(_unrelated)).Should().Match(Unfinished);
        (await Reason(_changed)).Should().Match(Reconciling);
    }

    [Theory]
    [InlineData(ProcessedDataSet.RescanPendingFileName)]
    [InlineData(ProcessedDataSet.RealtimeReplayPendingFileName)]
    [InlineData(ProcessedDataSet.CoverageAuditPendingFileName)]
    public async Task BulkMarker_ShowsOnEveryIssuer(string marker)
    {
        await using (var db = fixture.CreateDbContext())
        {
            db.Add(new ProcessedDataSet { FileName = marker });
            await db.SaveChangesAsync();
        }

        (await Reason(_unrelated)).Should().Match(Reconciling);
    }

    [Fact]
    public async Task WithoutAnIssuer_TheRescanMarkerAndItsFilingsStillCount()
    {
        await Request(_changed, ChangedNumber);
        await Scan();
        (await PageWideReason()).Should().Match(Reconciling);

        await using (var db = fixture.CreateDbContext())
            await db.Set<ProcessedDataSet>()
                .Where(row => row.FileName != Archive)
                .ExecuteDeleteAsync();
        (await PageWideReason()).Should().Match(Unfinished);
    }

    [Fact]
    public async Task SecondScanOfARequest_RecordsEachFilingOnce()
    {
        await Request(_changed, ChangedNumber);
        await Scan();
        await CatchUp();
        // As a new scan rule does: the request starts again from the first archive.
        await using (var db = fixture.CreateDbContext())
            await db.Set<HoldingsCusipRescan>()
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ScanRuleVersion, 0));
        await Scan();
        await CatchUp();

        await using var verify = fixture.CreateDbContext();
        (await verify.Set<HoldingsRescanFiling>().CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task RequestWithoutStoredIssuers_ShowsEverywhere_UntilTheScanNamesThem()
    {
        await using (var db = fixture.CreateDbContext())
        {
            db.Add(
                new HoldingsCusipRescan
                {
                    EquityIssuerId = _changed.Id,
                    ChangedCusips = [ChangedNumber],
                }
            );
            await db.SaveChangesAsync();
        }
        (await Reason(_unrelated)).Should().Match(Reconciling);

        await Scan();
        await CatchUp();

        (await Reason(_unrelated)).Should().BeNull();
        (await Reason(_owner)).Should().Match(Reconciling);
    }

    private async Task Request(EquityIssuer issuer, string changedCusip)
    {
        await using var db = fixture.CreateDbContext();
        var context = Substitute.For<ConsumeContext<StockCusipChanged>>();
        context.MessageId.Returns(Guid.NewGuid());
        context.Message.Returns(
            new StockCusipChanged(issuer.Id, "TEST", null, null, [changedCusip])
        );
        await new StockCusipChangedConsumer(
            new HoldingsCusipRescanRepository(db),
            new HoldingsReplayBatchRepository(db),
            new EquityIssuerRepository(db),
            new HoldingsRescanSignal(),
            Substitute.For<ILogger<StockCusipChangedConsumer>>()
        ).Consume(context);
    }

    private async Task Scan()
    {
        var edgar = Substitute.For<ISecEdgarClient>();
        edgar.DownloadStream(Arg.Any<string>()).Returns(_ => Source());
        await using var db = fixture.CreateDbContext();
        await new HoldingsCusipRescanService(
            new HoldingsCusipRescanRepository(db),
            new HoldingsReplayBatchRepository(db),
            new ProcessedDataSetRepository(db),
            new RealtimeSweepStateRepository(db),
            new HoldingsDataSetClient(edgar, Substitute.For<ILogger<HoldingsDataSetClient>>()),
            new HoldingsImportFailureRepository(db),
            new InstitutionalHoldingRepository(db),
            new EquityIssuerRepository(db),
            new HoldingsRescanSignal(),
            new HoldingsRealtimeReplaySignal(),
            Substitute.For<ILogger<HoldingsCusipRescanService>>()
        ).Scan(new DateOnly(2020, 1, 1), CancellationToken.None);
    }

    private async Task ScanAndImport(params string[] queued)
    {
        await Scan();
        foreach (var accession in queued)
            await Resolve(accession);
    }

    private async Task<DateOnly> LastScanDay()
    {
        await using var db = fixture.CreateDbContext();
        return DateOnly.FromDateTime(
            (await db.Set<HoldingsCusipRescan>().MaxAsync(row => row.CompletedAt)).Value
        );
    }

    private async Task ShouldShowOnTheIssuersOfBothRequests()
    {
        (await Reason(_owner)).Should().Match(Reconciling);
        (await Reason(_unrelated)).Should().Match(Reconciling);
    }

    private async Task ShouldShowOnlyOnTheNumbersIssuers()
    {
        (await Reason(_changed)).Should().Match(Reconciling);
        (await Reason(_owner)).Should().Match(Reconciling);
        (await Reason(_unrelated)).Should().BeNull();
    }

    // The worker's own step after a scan: it rewinds the sweep to the day after the last archive.
    private async Task RealtimeReplay()
    {
        await using var services = new ServiceCollection()
            .AddScoped(_ => fixture.CreateDbContext())
            .AddScoped<ProcessedDataSetRepository>()
            .AddScoped<HoldingsReplayBatchRepository>()
            .AddScoped<ProcessedFilingRepository>()
            .AddScoped<RealtimeSweepStateRepository>()
            .AddSingleton<HoldingsRealtimeReplaySignal>()
            .BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        await new HoldingsScraperWorker(
            Substitute.For<ILogger<HoldingsScraperWorker>>(),
            scopes,
            Substitute.For<ErrorReporter>(scopes, Substitute.For<ILogger<ErrorReporter>>()),
            Options.Create(new WorkerOptions()),
            new ConfigurationBuilder().Build(),
            new HoldingsRescanSignal()
        ).ApplyPendingRealtimeReplay(CancellationToken.None);
    }

    private async Task SweepThrough(DateOnly day)
    {
        await using var db = fixture.CreateDbContext();
        await db.Set<RealtimeSweepState>()
            .Where(row => row.WorkerName == HoldingsImportCoverage.SweepWorkerName)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.SweptThrough, day));
    }

    private async Task CatchUp()
    {
        await RealtimeReplay();
        await SweepThrough(DateOnly.FromDateTime(DateTime.UtcNow));
    }

    private async Task Resolve(string accession, DateTime? attemptedBefore = null)
    {
        await using var db = fixture.CreateDbContext();
        await new HoldingsImportFailureRepository(db).Resolve(
            accession,
            CancellationToken.None,
            attemptedBefore
        );
    }

    private async Task<string> Reason(EquityIssuer issuer)
    {
        await using var db = fixture.CreateDbContext();
        return await Coverage(db).GetIncompleteReason(Quarter, issuer.Id);
    }

    private async Task<string> PageWideReason()
    {
        await using var db = fixture.CreateDbContext();
        return await Coverage(db).GetIncompleteReason(Quarter);
    }

    private static HoldingsImportCoverage Coverage(EquiblesFinancialDbContext db) =>
        new(
            new HoldingsImportFailureRepository(db),
            new ProcessedDataSetRepository(db),
            new RealtimeSweepStateRepository(db),
            new HoldingsCusipRescanRepository(db)
        );

    private static MemoryStream Source()
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("INFOTABLE.tsv").Open()))
                writer.Write(
                    "ACCESSION_NUMBER\tCUSIP\tSSHPRNAMTTYPE\tPUTCALL\tSSHPRNAMT\tVALUE\n"
                        + $"original\t{ChangedNumber}\tSH\t\t100\t5000\n"
                        // A filer's own spelling of the number.
                        + $"later\t{ChangedNumber.ToLowerInvariant()}\tSH\t\t100\t5000\n"
                        + $"other\t{OtherNumber}\tSH\t\t100\t5000\n"
                );
            using (var writer = new StreamWriter(archive.CreateEntry("SUBMISSION.tsv").Open()))
                writer.Write(
                    "ACCESSION_NUMBER\tCIK\tFILING_DATE\tPERIODOFREPORT\tSUBMISSIONTYPE\n"
                        + "original\t0000123\t01-FEB-2023\t31-DEC-2022\t13F-HR\n"
                        + "later\t0000123\t15-FEB-2023\t31-DEC-2022\t13F-HR/A\n"
                        + "other\t0000456\t01-FEB-2023\t31-DEC-2022\t13F-HR\n"
                );
        }
        stream.Position = 0;
        return stream;
    }
}
