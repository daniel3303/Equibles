using System.Reflection;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// Pins <c>DoWork</c>'s full per-cycle body: backfill (seeds all-but-latest as
/// processed), the per-file loop with the already-processed skip, the
/// latest-file failure path that adds to failedDataSets, and the end-of-cycle
/// retry that permanently fails and escalates. The retry backoff and
/// failed-data-set cooldown are collapsed via the protected seams so the cycle
/// runs in milliseconds.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class HoldingsScraperWorkerDoWorkCycleTests : ParadeDbMcpTestBase
{
    public HoldingsScraperWorkerDoWorkCycleTests(ParadeDbFixture fixture)
        : base(fixture) { }

    private sealed class FastWorker : HoldingsScraperWorker
    {
        public FastWorker(
            ILogger<HoldingsScraperWorker> logger,
            IServiceScopeFactory scopeFactory,
            ErrorReporter errorReporter,
            IOptions<WorkerOptions> workerOptions,
            IConfiguration configuration
        )
            : base(
                logger,
                scopeFactory,
                errorReporter,
                workerOptions,
                configuration,
                new HoldingsRescanSignal()
            ) { }

        protected override TimeSpan[] RetryDelays =>
            [
                TimeSpan.FromMilliseconds(1),
                TimeSpan.FromMilliseconds(1),
                TimeSpan.FromMilliseconds(1),
            ];

        protected override TimeSpan FailedDataSetCooldown => TimeSpan.FromMilliseconds(1);
    }

    // The steps before the audit that need a wide object graph: they ran in this round already.
    private async Task SeedRoundWithFinishedSteps(params string[] steps)
    {
        var startedAt = DateTime.UtcNow.AddMinutes(-5);
        DbContext.Add(new BackfillState { Name = "Holdings scraper", StartedAt = startedAt });
        foreach (var step in steps)
            DbContext.Add(
                new BackfillState
                {
                    Name = $"Holdings scraper/{step}",
                    StartedAt = startedAt,
                    FinishedAt = startedAt.AddMinutes(1),
                }
            );
        await DbContext.SaveChangesAsync();
    }

    private HoldingsDataSetClient ThrowingDataSetClient(CancellationTokenSource stop = null)
    {
        var secEdgar = Substitute.For<ISecEdgarClient>();
        secEdgar
            .DownloadStream(Arg.Any<string>())
            .Returns(_ =>
            {
                stop?.Cancel();
                return Task.FromException<Stream>(
                    stop != null
                        ? new OperationCanceledException()
                        : new HttpRequestException("SEC unavailable")
                );
            });
        return new HoldingsDataSetClient(
            secEdgar,
            Substitute.For<ILogger<HoldingsDataSetClient>>()
        );
    }

    private HoldingsImportService BuildImporter() =>
        new(
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<ILogger<HoldingsImportService>>(),
            Options.Create(new WorkerOptions()),
            Substitute.For<IStockPriceProvider>(),
            Substitute.For<MassTransit.IBus>()
        );

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoWork_AuditsBeforeMaintenance_PreservesFailureAndCancellation(bool cancelled)
    {
        using var stop = new CancellationTokenSource();
        await SeedRoundWithFinishedSteps("listed-cusip-transfer", "label-convergence");
        var repairScopes = ServiceScopeSubstitute.Create(
            (typeof(EquiblesFinancialDbContext), Fixture.CreateDbContext())
        );
        var prices = Substitute.For<IStockPriceProvider>();
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(BackfillStateRepository), new BackfillStateRepository(DbContext)),
            (typeof(HoldingsCusipRescanRepository), new HoldingsCusipRescanRepository(DbContext)),
            (
                typeof(HoldingsCusipRescanService),
                new HoldingsCusipRescanService(
                    new HoldingsCusipRescanRepository(DbContext),
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    Substitute.For<ILogger<HoldingsCusipRescanService>>()
                )
            ),
            (
                typeof(SplitBasisHoldingRepairService),
                new SplitBasisHoldingRepairService(
                    repairScopes,
                    prices,
                    Substitute.For<ILogger<SplitBasisHoldingRepairService>>()
                )
            ),
            (
                typeof(HoldingValueFallbackRepairService),
                new HoldingValueFallbackRepairService(
                    repairScopes,
                    prices,
                    Substitute.For<ILogger<HoldingValueFallbackRepairService>>()
                )
            ),
            (typeof(ProcessedDataSetRepository), new ProcessedDataSetRepository(DbContext)),
            (typeof(HoldingsDataSetClient), ThrowingDataSetClient()),
            (typeof(HoldingsImportService), BuildImporter()),
            (typeof(InstitutionalHolderRepository), new InstitutionalHolderRepository(DbContext)),
            (
                typeof(HoldingsArchiveCoverageService),
                new HoldingsArchiveCoverageService(
                    BuildImporter(),
                    ThrowingDataSetClient(cancelled ? stop : null),
                    new ProcessedDataSetRepository(DbContext),
                    new InstitutionalHolderRepository(DbContext),
                    new InstitutionalHoldingRepository(DbContext),
                    new HoldingsImportFailureRepository(DbContext),
                    new HoldingsCusipRescanRepository(DbContext),
                    new HoldingsRealtimeReplaySignal(),
                    Substitute.For<ILogger<HoldingsArchiveCoverageService>>()
                )
            )
        );

        var config = Substitute.For<IConfiguration>();
        config["Sec:ContactEmail"].Returns("test@example.com");

        // A 2024 start yields a small (>1) new-format file list, so backfill
        // seeds all-but-latest and only the latest file is actually processed.
        var worker = new FastWorker(
            Substitute.For<ILogger<HoldingsScraperWorker>>(),
            scopeFactory,
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(new WorkerOptions { MinSyncDate = new DateTime(2024, 6, 1) }),
            config
        );

        var doWork = typeof(HoldingsScraperWorker).GetMethod(
            "DoWork",
            BindingFlags.NonPublic | BindingFlags.Instance
        );

        var provider = scopeFactory.CreateScope().ServiceProvider;
        if (cancelled)
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                (Task)doWork.Invoke(worker, [stop.Token])
            );
            provider.DidNotReceive().GetService(typeof(HoldingsValueRecalculator));
        }
        else
        {
            await (Task)doWork.Invoke(worker, [CancellationToken.None]);
            Received.InOrder(() =>
            {
                provider.GetService(typeof(HoldingsArchiveCoverageService));
                provider.GetService(typeof(HoldingsValueRecalculator));
            });
        }
        (
            await DbContext
                .Set<ProcessedDataSet>()
                .AnyAsync(row => row.FileName == ProcessedDataSet.CoverageAuditPendingFileName)
        )
            .Should()
            .BeTrue("an unreadable source audit must retain its incomplete-coverage warning");

        // Backfill seeded every file except the latest as already-processed.
        var processedCount = await DbContext
            .Set<ProcessedDataSet>()
            .AsNoTracking()
            .CountAsync(CancellationToken.None);
        processedCount.Should().BeGreaterThan(0, "backfill marked historical periods processed");
    }

    [Fact]
    public async Task DoWork_CurrentSourceAudit_WakesTheWorkerWhenItFallsDue()
    {
        var start = new DateTime(2024, 6, 1);
        foreach (var name in HoldingsDataSetClient.GetDataSetFileNames(start))
            DbContext.Add(
                new ProcessedDataSet
                {
                    FileName = name,
                    ParserVersion = ProcessedDataSet.CurrentParserVersion,
                    CreationTime = DateTime.UtcNow.AddHours(-2),
                }
            );
        await DbContext.SaveChangesAsync();
        var processed = new ProcessedDataSetRepository(DbContext);
        await processed.CompleteCoverageAudit(CancellationToken.None);
        var stamp = await processed
            .GetByFileName(ProcessedDataSet.CoverageAuditedFileName)
            .Select(row => row.CreationTime)
            .SingleAsync();
        var audits = ThrowingDataSetClient();
        await SeedRoundWithFinishedSteps(
            "listed-cusip-transfer",
            "label-convergence",
            "cusip-rescan"
        );
        var scopeFactory = ServiceScopeSubstitute.Create(
            (typeof(BackfillStateRepository), new BackfillStateRepository(DbContext)),
            (typeof(ProcessedDataSetRepository), processed),
            (typeof(HoldingsDataSetClient), ThrowingDataSetClient()),
            (typeof(HoldingsImportService), BuildImporter()),
            (typeof(InstitutionalHolderRepository), new InstitutionalHolderRepository(DbContext)),
            (
                typeof(HoldingsArchiveCoverageService),
                new HoldingsArchiveCoverageService(
                    BuildImporter(),
                    audits,
                    processed,
                    new InstitutionalHolderRepository(DbContext),
                    new InstitutionalHoldingRepository(DbContext),
                    new HoldingsImportFailureRepository(DbContext),
                    new HoldingsCusipRescanRepository(DbContext),
                    new HoldingsRealtimeReplaySignal(),
                    Substitute.For<ILogger<HoldingsArchiveCoverageService>>()
                )
            )
        );
        var config = Substitute.For<IConfiguration>();
        config["Sec:ContactEmail"].Returns("test@example.com");
        var worker = new FastWorker(
            Substitute.For<ILogger<HoldingsScraperWorker>>(),
            scopeFactory,
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(new WorkerOptions { MinSyncDate = start }),
            config
        );
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;

        await (Task)
            typeof(HoldingsScraperWorker)
                .GetMethod("DoWork", flags)
                .Invoke(worker, [CancellationToken.None]);

        worker.CoverageAuditDueAt.Should().Be(stamp + HoldingsArchiveCoverageService.AuditInterval);

        // After a restart the audit has already run this round, and its due time must survive.
        var restarted = new FastWorker(
            Substitute.For<ILogger<HoldingsScraperWorker>>(),
            scopeFactory,
            new ErrorReporter(
                Substitute.For<IServiceScopeFactory>(),
                Substitute.For<ILogger<ErrorReporter>>()
            ),
            Options.Create(new WorkerOptions { MinSyncDate = start }),
            config
        );
        await (Task)
            typeof(HoldingsScraperWorker)
                .GetMethod("DoWork", flags)
                .Invoke(restarted, [CancellationToken.None]);
        restarted
            .CoverageAuditDueAt.Should()
            .Be(stamp + HoldingsArchiveCoverageService.AuditInterval);

        worker.CoverageAuditDueAt = DateTime.UtcNow.AddMilliseconds(200);
        var wait = (Task)
            typeof(HoldingsScraperWorker)
                .GetMethod("WaitForNextCycle", flags)
                .Invoke(worker, [TimeSpan.FromHours(24), CancellationToken.None]);
        (await Task.WhenAny(wait, Task.Delay(TimeSpan.FromSeconds(30))))
            .Should()
            .BeSameAs(wait, "the daily sleep must end when the skipped audit falls due");
    }
}
