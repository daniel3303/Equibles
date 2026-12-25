using System.Reflection;
using Equibles.Core.Configuration;
using Equibles.Core.Contracts;
using Equibles.Errors.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Equibles.Worker.Steps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// The 13F round as the worker declares it: a restart in any step continues there and keeps the
/// order, a step that gave up takes only its readers with it, and the bulk walk keeps what it
/// already asked for as long as the import markers stand.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class HoldingsScraperWorkerStepsTests : IAsyncLifetime
{
    private static readonly DateTime Start = new(2024, 6, 1);

    private readonly ParadeDbFixture _fixture;
    private readonly ManualTimeProvider _time = new();
    private readonly List<string> _log = [];
    private readonly ISecEdgarClient _sec = Substitute.For<ISecEdgarClient>();
    private ServiceProvider _services;

    public HoldingsScraperWorkerStepsTests(ParadeDbFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        _services = new ServiceCollection()
            .AddScoped(_ => _fixture.CreateDbContext())
            .AddScoped<BackfillStateRepository>()
            .AddScoped<ProcessedDataSetRepository>()
            .AddScoped<HoldingsReplayBatchRepository>()
            .AddScoped<HoldingsCusipRescanRepository>()
            .AddScoped<RealtimeSweepStateRepository>()
            .AddScoped<ProcessedFilingRepository>()
            .AddScoped(_ => new HoldingsDataSetClient(
                _sec,
                NullLogger<HoldingsDataSetClient>.Instance
            ))
            .AddScoped(provider => new HoldingsArchiveCoverageService(
                null,
                null,
                provider.GetRequiredService<ProcessedDataSetRepository>(),
                null,
                null,
                null,
                null,
                new HoldingsRealtimeReplaySignal(),
                NullLogger<HoldingsArchiveCoverageService>.Instance
            ))
            .AddScoped(provider => new HoldingsImportService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<HoldingsImportService>.Instance,
                Options.Create(new WorkerOptions()),
                Substitute.For<IStockPriceProvider>(),
                Substitute.For<MassTransit.IBus>()
            ))
            .BuildServiceProvider();
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    private sealed class FastWorker(IServiceScopeFactory scopes)
        : HoldingsScraperWorker(
            NullLogger<HoldingsScraperWorker>.Instance,
            scopes,
            new ErrorReporter(scopes, NullLogger<ErrorReporter>.Instance),
            Options.Create(new WorkerOptions { MinSyncDate = Start }),
            new ConfigurationBuilder().Build(),
            new HoldingsRescanSignal()
        )
    {
        protected override TimeSpan[] RetryDelays => [TimeSpan.Zero];
        protected override TimeSpan FailedDataSetCooldown => TimeSpan.Zero;
        protected override TimeProvider StepClock { get; } = new ManualTimeProvider();
    }

    private IServiceScopeFactory Scopes => _services.GetRequiredService<IServiceScopeFactory>();

    // The declared steps with their work replaced.
    private List<WorkerStep> DeclaredSteps(Func<string, CancellationToken, Task> body) =>
        [
            .. new FastWorker(Scopes)
                .BuildSteps(
                    HoldingsDataSetClient.GetDataSetFileNames(Start),
                    DateOnly.FromDateTime(Start)
                )
                .Select(step => new WorkerStep(step.Name, token => body(step.Name, token))
                {
                    Requires = step.Requires,
                    PlaceOutlivesRound = step.PlaceOutlivesRound,
                }),
        ];

    private Task<WorkerStepRound> Run(
        string worker,
        IReadOnlyList<WorkerStep> steps,
        CancellationToken cancellationToken = default
    ) =>
        new WorkerStepLedger(worker, steps, Scopes, NullLogger.Instance, timeProvider: _time).Run(
            cancellationToken
        );

    [Fact]
    public async Task Round_StoppedInEachStepInTurn_RunsEveryStepOnceInTheDeclaredOrder()
    {
        var names = DeclaredSteps((_, _) => Task.CompletedTask).Select(step => step.Name).ToList();
        names.Should().HaveCount(22);
        foreach (var stoppedIn in names)
        {
            _log.Clear();
            using var stop = new CancellationTokenSource();
            Task Body(string name, CancellationToken token)
            {
                if (name == stoppedIn && !stop.IsCancellationRequested)
                {
                    stop.Cancel();
                    token.ThrowIfCancellationRequested();
                }
                _log.Add(name);
                return Task.CompletedTask;
            }

            await FluentActions
                .Awaiting(() => Run(stoppedIn, DeclaredSteps(Body), stop.Token))
                .Should()
                .ThrowAsync<OperationCanceledException>();
            var round = await Run(stoppedIn, DeclaredSteps(Body));

            round.End.Should().Be(WorkerStepRoundEnd.Complete);
            _log.Should().Equal(names, "stopped in {0}", stoppedIn);
        }
    }

    [Theory]
    [InlineData(
        "data-sets",
        "cusip-rescan",
        "realtime-replay",
        "holder-profiles",
        "holder-successions",
        "holder-links",
        "coverage-audit"
    )]
    [InlineData("holder-identity", "holder-profiles", "holder-successions", "holder-links")]
    [InlineData("holder-filer-profiles", "holder-profiles", "holder-links")]
    [InlineData("form-13f-notices", "confidential-gap", "holder-successions", "holder-links")]
    [InlineData("listed-cusip-transfer")]
    [InlineData("reused-symbol-claims")]
    [InlineData("label-convergence")]
    [InlineData("filed-value-repair")]
    public async Task Round_StepThatGaveUp_LeavesOutExactlyItsReaders(
        string failing,
        params string[] readers
    )
    {
        Task Body(string name, CancellationToken token)
        {
            if (name == failing)
                throw new InvalidOperationException("boom");
            _log.Add(name);
            return Task.CompletedTask;
        }

        var steps = DeclaredSteps(Body);
        var round = await Run("failing", steps);

        round.End.Should().Be(WorkerStepRoundEnd.Incomplete);
        steps.Select(step => step.Name).Except(_log).Should().Equal([failing, .. readers]);
    }

    // Opens the round at the walk, as a process that stopped there left it.
    private async Task SeedRoundAtTheWalk(params ProcessedDataSet[] markers)
    {
        await using var db = _fixture.CreateDbContext();
        // The guard keeps history from being seeded as processed.
        db.Add(new ProcessedDataSet { FileName = ProcessedDataSet.BackfillGuardFileName });
        db.AddRange(markers);
        db.Add(
            new BackfillState
            {
                Name = "Holdings scraper",
                RoundId = Guid.NewGuid(),
                StartedAt = DateTime.UtcNow.AddMinutes(-5),
                Step = "data-sets",
            }
        );
        await db.SaveChangesAsync();
    }

    private static ProcessedDataSet Imported(string fileName) =>
        new() { FileName = fileName, ParserVersion = ProcessedDataSet.CurrentParserVersion };

    private Task Walk(CancellationToken token = default) =>
        (Task)
            typeof(HoldingsScraperWorker)
                .GetMethod("DoWork", BindingFlags.NonPublic | BindingFlags.Instance)
                .Invoke(new FastWorker(Scopes), [token]);

    private static Task Stopped(Func<Task> run) =>
        FluentActions.Awaiting(run).Should().ThrowAsync<OperationCanceledException>();

    // Every download fails; the log holds each data set once per time the walk asks for it.
    private void FailDownloads(List<string> files, Func<string, Task> onRequest = null) =>
        _sec.DownloadStream(Arg.Any<string>())
            .Returns<Task<Stream>>(async call =>
            {
                var file = files.Single(name => call.Arg<string>().EndsWith(name));
                if (_log.LastOrDefault() != file)
                    _log.Add(file);
                if (onRequest != null)
                    await onRequest(file);
                throw new HttpRequestException("SEC unavailable");
            });

    [Fact]
    public async Task Walk_Stopped_DoesNotAskAgainForWhatFailedUntilTheEnd()
    {
        var files = HoldingsDataSetClient.GetDataSetFileNames(Start);
        await SeedRoundAtTheWalk(Imported(files[0]));
        using var stop = new CancellationTokenSource();
        FailDownloads(
            files,
            file =>
            {
                if (file == files[2])
                    stop.Cancel();
                return Task.CompletedTask;
            }
        );

        await Stopped(() => Walk(stop.Token));
        _log.Should().Equal(files[1], files[2]);
        _log.Clear();
        await Walk();

        _log.Should().Equal(files.Skip(2).Concat(files.Skip(1)), "the failed ones come once more");
    }

    [Fact]
    public async Task Walk_StoppedAfterARetryWasMarked_DoesNotImportThatDataSetAgain()
    {
        var files = HoldingsDataSetClient.GetDataSetFileNames(Start);
        await SeedRoundAtTheWalk([.. files.SkipLast(1).Select(Imported)]);
        using var stop = new CancellationTokenSource();
        var requests = 0;
        FailDownloads(
            files,
            async file =>
            {
                // Three attempts of the first pass fail; the retry stores its mark, then stops.
                if (++requests < 4)
                    return;
                await using var db = _fixture.CreateDbContext();
                db.Add(Imported(file));
                await db.SaveChangesAsync();
                await stop.CancelAsync();
            }
        );

        await Stopped(() => Walk(stop.Token));
        requests.Should().Be(4);
        await Walk();

        requests.Should().Be(4, "its marker says it is imported");
    }

    [Fact]
    public async Task Walk_MarkersClearedByAProcessWithoutTheLedger_StartsOver()
    {
        var files = HoldingsDataSetClient.GetDataSetFileNames(Start);
        await SeedRoundAtTheWalk(Imported(files[0]));
        using var stop = new CancellationTokenSource();
        FailDownloads(
            files,
            file =>
            {
                if (file == files[2])
                    stop.Cancel();
                return Task.CompletedTask;
            }
        );
        await Stopped(() => Walk(stop.Token));
        _log.Clear();
        await ApplyRescanAsAnOlderRelease();

        await Walk();

        _log.Take(files.Count).Should().Equal(files, "all are due under the new CUSIP mapping");
    }

    [Fact]
    public async Task Walk_MarkersClearedWhileItRuns_StartsOverInTheSameRound()
    {
        var files = HoldingsDataSetClient.GetDataSetFileNames(Start);
        await SeedRoundAtTheWalk(Imported(files[0]));
        var cleared = false;
        FailDownloads(
            files,
            async file =>
            {
                if (cleared || file != files[2])
                    return;
                cleared = true;
                await ApplyRescanAsAnOlderRelease();
            }
        );

        await Walk();

        _log.Take(2 + files.Count).Should().Equal(files.Skip(1).Take(2).Concat(files));
    }

    private async Task ApplyRescanAsAnOlderRelease()
    {
        await using (var db = _fixture.CreateDbContext())
        {
            db.Add(new ProcessedDataSet { FileName = ProcessedDataSet.RescanPendingFileName });
            await db.SaveChangesAsync();
        }
        await new FastWorker(Scopes).ApplyPendingCusipRescan(CancellationToken.None);
    }
}
