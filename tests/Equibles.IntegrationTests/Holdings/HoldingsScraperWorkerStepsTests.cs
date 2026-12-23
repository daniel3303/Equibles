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
using Equibles.IntegrationTests.Worker;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.Worker.Steps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Equibles.IntegrationTests.Holdings;

/// <summary>
/// The 13F round as the worker declares it: a restart in any step leaves the same work done, in an
/// order that keeps every data dependency, and the bulk walk keeps what it already asked for.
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
            .AddScoped<HoldingsCusipRescanRepository>()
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
    }

    private IServiceScopeFactory Scopes => _services.GetRequiredService<IServiceScopeFactory>();

    // The declared steps with their work replaced by an entry in the log.
    private List<WorkerStep> DeclaredSteps(
        Func<string, CancellationToken, Task<WorkerStepOutcome>> body
    ) =>
        [
            .. new FastWorker(Scopes)
                .BuildSteps(
                    HoldingsDataSetClient.GetDataSetFileNames(Start),
                    DateOnly.FromDateTime(Start)
                )
                .Select(step => new WorkerStep(step.Name, (_, token) => body(step.Name, token))
                {
                    After = step.After,
                    Requires = step.Requires,
                    InputVersion = step.InputVersion,
                    RepeatEvery = step.RepeatEvery,
                }),
        ];

    private Task<WorkerStepRound> Run(
        string worker,
        IReadOnlyList<WorkerStep> steps,
        CancellationToken cancellationToken = default
    ) =>
        new WorkerStepLedger(worker, steps, Scopes, NullLogger.Instance, _time).Run(
            cancellationToken
        );

    [Fact]
    public async Task Round_StoppedInEachStepInTurn_RunsEveryStepOnceInADependableOrder()
    {
        var names = DeclaredSteps((_, _) => Task.FromResult(WorkerStepOutcome.Finished))
            .Select(step => step.Name)
            .ToList();
        foreach (var stoppedIn in names)
        {
            // An earlier full round: the readers of positions know which import they last read.
            await Run(
                stoppedIn,
                DeclaredSteps((_, _) => Task.FromResult(WorkerStepOutcome.Finished))
            );
            _log.Clear();
            using var stop = new CancellationTokenSource();
            Task<WorkerStepOutcome> Body(string name, CancellationToken token)
            {
                if (name == stoppedIn && !stop.IsCancellationRequested)
                {
                    stop.Cancel();
                    token.ThrowIfCancellationRequested();
                }
                _log.Add(name);
                return Task.FromResult(WorkerStepOutcome.Finished);
            }

            await FluentActions
                .Awaiting(() => Run(stoppedIn, DeclaredSteps(Body), stop.Token))
                .Should()
                .ThrowAsync<OperationCanceledException>();
            var round = await Run(stoppedIn, DeclaredSteps(Body));

            round.RetryAt.Should().BeNull();
            _log.Should().BeEquivalentTo(names, "stopped in {0}", stoppedIn);
            foreach (
                var (first, then) in new[]
                {
                    ("cusip-rescan-marker", "data-sets"),
                    ("label-convergence", "data-sets"),
                    ("data-sets", "cusip-rescan"),
                    ("data-sets", "realtime-replay"),
                    ("stale-holder-profiles", "stale-holder-links"),
                    ("holder-filer-profiles", "holder-profiles"),
                    ("holder-profiles", "holder-links"),
                    ("holder-successions", "holder-links"),
                    ("form-13f-notices", "confidential-gap"),
                    ("split-basis-repair", "value-recalculation"),
                    ("filed-value-repair", "value-recalculation"),
                }
            )
                _log.IndexOf(first)
                    .Should()
                    .BeLessThan(_log.IndexOf(then), "{0} feeds {1}", first, then);
        }
    }

    [Fact]
    public async Task Round_NewImportWhileOtherStepsRan_ReopensOnlyTheStepsThatReadPositions()
    {
        var turns = 0;
        async Task<WorkerStepOutcome> Body(string name, CancellationToken token)
        {
            _log.Add(name);
            if (name != "data-sets" || ++turns < 2)
                return name == "data-sets" ? WorkerStepOutcome.More : WorkerStepOutcome.Finished;
            await using var db = _fixture.CreateDbContext();
            db.Add(
                new ProcessedDataSet
                {
                    FileName = "01jun2026-31aug2026_form13f.zip",
                    ParserVersion = ProcessedDataSet.CurrentParserVersion,
                    SubmissionCount = 9000,
                }
            );
            await db.SaveChangesAsync(token);
            return WorkerStepOutcome.Finished;
        }

        await Run("replay", DeclaredSteps(Body));

        _log.GroupBy(name => name)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .Should()
            .BeEquivalentTo(
                "data-sets",
                "holder-identity",
                "holder-filer-profiles",
                "holder-profiles",
                "form-13f-notices",
                "confidential-gap",
                "holder-successions",
                "holder-links",
                "split-basis-repair",
                "filed-value-repair",
                "value-recalculation",
                "impossible-positions",
                "filing-rollup-types"
            );
    }

    [Fact]
    public async Task Round_WalkThatCannotRun_HoldsBackTheReplayAndNothingElse()
    {
        Task<WorkerStepOutcome> Body(string name, CancellationToken token)
        {
            if (name == "data-sets")
                throw new InvalidOperationException("boom");
            _log.Add(name);
            return Task.FromResult(WorkerStepOutcome.Finished);
        }

        var round = await Run("failing", DeclaredSteps(Body));
        while (round.RetryAt != null)
        {
            _time.Advance(TimeSpan.FromMinutes(10));
            round = await Run("failing", DeclaredSteps(Body));
        }

        _log.Should().NotContain(["cusip-rescan", "realtime-replay"]);
        _log.Should().Contain(["holder-links", "value-recalculation", "coverage-audit"]);
    }

    [Fact]
    public async Task DoWork_StoppedInTheWalk_DoesNotAskAgainForWhatFailedUntilTheEnd()
    {
        var files = HoldingsDataSetClient.GetDataSetFileNames(Start);
        await using (var db = _fixture.CreateDbContext())
        {
            // The guard keeps history from being seeded as processed.
            db.Add(new ProcessedDataSet { FileName = ProcessedDataSet.BackfillGuardFileName });
            var startedAt = DateTime.UtcNow.AddMinutes(-5);
            db.Add(new BackfillState { Name = "Holdings scraper", StartedAt = startedAt });
            foreach (var step in new[] { "listed-cusip-transfer", "label-convergence" })
                db.Add(
                    new BackfillState
                    {
                        Name = $"Holdings scraper/{step}",
                        FinishedAt = startedAt.AddMinutes(1),
                    }
                );
            await db.SaveChangesAsync();
        }
        using var stop = new CancellationTokenSource();
        _sec.DownloadStream(Arg.Any<string>())
            .Returns<Task<Stream>>(call =>
            {
                var file = files.Single(name => call.Arg<string>().EndsWith(name));
                if (_log.LastOrDefault() != file)
                    _log.Add(file);
                if (file == files[1])
                    stop.Cancel();
                throw new HttpRequestException("SEC unavailable");
            });
        Task DoWork(CancellationToken token) =>
            (Task)
                typeof(HoldingsScraperWorker)
                    .GetMethod("DoWork", BindingFlags.NonPublic | BindingFlags.Instance)
                    .Invoke(new FastWorker(Scopes), [token]);

        await FluentActions
            .Awaiting(() => DoWork(stop.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        _log.Should().Equal(files.Take(2));
        _log.Clear();
        await DoWork(CancellationToken.None);

        _log.Should().Equal(files.Skip(1).Concat(files), "the failed ones are asked once more");
    }
}
