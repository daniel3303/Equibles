using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.Worker.Steps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.IntegrationTests.Worker;

/// <summary>
/// A round of steps survives a stop at any point: a new ledger over the same database continues
/// it, repeats at most the piece in flight and ends in the state of an uninterrupted round.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class WorkerStepLedgerTests : IAsyncLifetime
{
    private const string Worker = "Test worker";

    private readonly ParadeDbFixture _fixture;
    private readonly ManualTimeProvider _time = new();
    private readonly List<string> _log = [];
    private ServiceProvider _services;

    public WorkerStepLedgerTests(ParadeDbFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await _fixture.ResetAsync();
        _services = new ServiceCollection()
            .AddScoped(_ => _fixture.CreateDbContext())
            .AddScoped<BackfillStateRepository>()
            .BuildServiceProvider();
    }

    public async Task DisposeAsync() => await _services.DisposeAsync();

    // A new ledger each time, as after a restart: only the database carries over.
    private Task<WorkerStepRound> Run(
        IReadOnlyList<WorkerStep> steps,
        CancellationToken cancellationToken = default
    ) =>
        new WorkerStepLedger(
            Worker,
            steps,
            _services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger.Instance,
            _time
        ).Run(cancellationToken);

    private async Task<BackfillState> Row(string step)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Set<BackfillState>().SingleAsync(row => row.Name == $"{Worker}/{step}");
    }

    private Func<CancellationToken, Task> Log(string name) =>
        _ =>
        {
            _log.Add(name);
            return Task.CompletedTask;
        };

    private static Func<CancellationToken, Task> Fail(string message = "boom") =>
        _ => throw new InvalidOperationException(message);

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    [InlineData("c")]
    [InlineData("d")]
    public async Task Run_StoppedInAnyStep_TheNextProcessFinishesTheRound(string stoppedIn)
    {
        using var stop = new CancellationTokenSource();
        var stopped = false;
        List<WorkerStep> Steps() =>
            [.. new[] { "a", "b", "c", "d" }.Select(name => new WorkerStep(name, Body(name)))];
        Func<CancellationToken, Task> Body(string name) =>
            token =>
            {
                if (name == stoppedIn && !stopped)
                {
                    stopped = true;
                    stop.Cancel();
                    token.ThrowIfCancellationRequested();
                }
                _log.Add(name);
                return Task.CompletedTask;
            };

        await FluentActions
            .Awaiting(() => Run(Steps(), stop.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        var round = await Run(Steps());

        _log.Should().BeEquivalentTo(["a", "b", "c", "d"], "each step ran to its end once");
        round.Resumed.Should().BeTrue();
        round.RetryAt.Should().BeNull();
        if (stoppedIn != "d")
            _log[^1].Should().Be(stoppedIn, "the steps it held up have waited longer");
    }

    [Fact]
    public async Task Run_ClosedRound_TheNextRunStartsANewOne()
    {
        List<WorkerStep> steps = [new("a", Log("a")), new("b", Log("b"))];

        await Run(steps);
        var second = await Run(steps);

        second.Resumed.Should().BeFalse();
        _log.Should().Equal("a", "b", "a", "b");
    }

    [Fact]
    public async Task Run_StoppedBetweenPieces_ResumesAtTheSavedPlace()
    {
        using var stop = new CancellationTokenSource();
        List<WorkerStep> Steps() =>
            [
                new(
                    "pieces",
                    async (run, token) =>
                    {
                        for (var piece = int.Parse(run.Place ?? "0"); piece < 5; piece++)
                        {
                            token.ThrowIfCancellationRequested();
                            _log.Add($"{piece}");
                            await run.SavePlace($"{piece + 1}");
                            if (piece == 2)
                                await stop.CancelAsync();
                        }
                        await run.SavePlace(null);
                        return WorkerStepOutcome.Finished;
                    }
                ),
            ];

        await FluentActions
            .Awaiting(() => Run(Steps(), stop.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        await Run(Steps());

        _log.Should().Equal("0", "1", "2", "3", "4");
        (await Row("pieces")).Place.Should().BeNull();
    }

    [Fact]
    public async Task Run_FailedStep_KeepsItsPlaceAndTheOthersStillRun()
    {
        var healthy = false;
        List<WorkerStep> steps =
        [
            new(
                "fails",
                async (run, _) =>
                {
                    _log.Add($"fails from {run.Place ?? "the top"}");
                    await run.SavePlace("half");
                    if (!healthy)
                        throw new InvalidOperationException("boom");
                    return WorkerStepOutcome.Finished;
                }
            ),
            new("behind", Log("behind")) { After = ["fails"] },
            new("other", Log("other")),
        ];

        var first = await Run(steps);
        first.RetryAt.Should().NotBeNull();
        _log.Should().Equal("fails from the top", "other");

        // Too early: the failed step backs off, across a restart too.
        (await Run(steps))
            .Ran.Should()
            .BeEmpty();

        healthy = true;
        _time.Advance(TimeSpan.FromMinutes(10));
        var last = await Run(steps);

        last.RetryAt.Should().BeNull();
        _log.Should().Equal("fails from the top", "other", "fails from half", "behind");
        (await Row("fails")).Failures.Should().BeNull();
    }

    [Fact]
    public async Task Run_StepThatKeepsFailing_GivesUpForTheRoundAndLeavesOutOnlyWhatRequiresIt()
    {
        List<WorkerStep> steps =
        [
            new("fails", Fail()),
            new("ordered", Log("ordered")) { After = ["fails"] },
            new("dependent", Log("dependent")) { Requires = ["fails"] },
            new("after dependent", Log("after dependent")) { After = ["dependent"] },
        ];

        var round = await Run(steps);
        var attempts = 1;
        while (round.RetryAt != null)
        {
            _log.Should().BeEmpty("the steps behind it wait for its last attempt");
            _time.Advance(TimeSpan.FromMinutes(10));
            round = await Run(steps);
            attempts++;
        }

        attempts.Should().Be(3);
        round.GaveUp.Keys.Should().Equal("fails");
        _log.Should().Equal("ordered", "after dependent");

        var next = await Run(steps);
        next.Resumed.Should().BeFalse();
        next.Ran.Should().Contain("fails", "a new round tries it again");
    }

    [Fact]
    public async Task Run_ChangedInput_ReopensExactlyTheStepsThatReadItAndDropsTheirPlace()
    {
        var version = "1";
        List<WorkerStep> steps =
        [
            new(
                "reader",
                async (run, _) =>
                {
                    _log.Add($"reader from {run.Place ?? "the top"}");
                    await run.SavePlace("kept");
                    return WorkerStepOutcome.Finished;
                }
            )
            {
                InputVersion = (_, _) => Task.FromResult(version),
            },
            new("behind reader", Log("behind reader")) { After = ["reader"] },
            // Keeps the round open, so the second run resumes it.
            new("fails", Fail()),
        ];
        await Run(steps);
        _log.Clear();

        await Run(steps);
        _log.Should().BeEmpty("nothing changed");

        version = "2";
        var resumed = await Run(steps);

        resumed.Resumed.Should().BeTrue();
        _log.Should().Equal("reader from the top");
    }

    [Fact]
    public async Task Run_InputWrittenByALaterFinish_ReopensTheReaderOnce()
    {
        var turns = 0;
        var version = "old";
        List<WorkerStep> steps =
        [
            new(
                "writer",
                (_, _) =>
                {
                    _log.Add("writer");
                    version = $"{++turns}";
                    return Task.FromResult(
                        turns < 3 ? WorkerStepOutcome.More : WorkerStepOutcome.Finished
                    );
                }
            ),
            new("reader", Log("reader"))
            {
                InputVersion = (input, _) =>
                    Task.FromResult(input.HasFinished("writer") ? version : input.RecordedVersion),
            },
        ];

        await Run(steps);

        _log.Should().Equal("writer", "reader", "writer", "writer", "reader");
    }

    [Fact]
    public async Task Run_InputThatAlwaysChanges_DoesNotKeepTheRoundOpen()
    {
        var version = 0;
        List<WorkerStep> steps =
        [
            new("reader", Log("reader"))
            {
                InputVersion = (_, _) => Task.FromResult($"{version++}"),
            },
        ];

        var round = await Run(steps);

        round.RetryAt.Should().BeNull();
        _log.Should().HaveCount(2);
    }

    [Fact]
    public async Task Run_LongStepHoldsTheRoundOpen_TheRepeatingStepsStillGetTheirTurn()
    {
        var turns = 0;
        List<WorkerStep> steps =
        [
            new("once", Log("once")),
            new("daily", Log("daily")) { RepeatEvery = TimeSpan.FromDays(1) },
            new(
                "long",
                (_, _) =>
                {
                    _log.Add("long");
                    _time.Advance(TimeSpan.FromHours(20));
                    return Task.FromResult(
                        ++turns < 3 ? WorkerStepOutcome.More : WorkerStepOutcome.Finished
                    );
                }
            ),
        ];

        await Run(steps);

        _log.Should().Equal("once", "daily", "long", "long", "daily", "long");
    }

    [Fact]
    public async Task Run_ClockMovedBack_DoesNotCountTheLastRoundsWork()
    {
        List<WorkerStep> steps = [new("a", Log("a"))];
        await Run(steps);

        _time.Advance(TimeSpan.FromHours(-3));
        await Run(steps);

        _log.Should().Equal("a", "a");
    }

    [Fact]
    public async Task Run_WithoutAStore_StillRunsEveryStep()
    {
        var ledger = new WorkerStepLedger(
            Worker,
            [new("a", Log("a")), new("b", Log("b")) { After = ["a"] }],
            ServiceScopeSubstitute.Create(),
            NullLogger.Instance,
            _time
        );

        (await ledger.Run(CancellationToken.None)).RetryAt.Should().BeNull();

        _log.Should().Equal("a", "b");
    }

    [Fact]
    public void Constructor_StepBehindOneDeclaredLater_IsRefused()
    {
        var build = () =>
            new WorkerStepLedger(
                Worker,
                [new("a", Log("a")) { After = ["b"] }, new("b", Log("b"))],
                ServiceScopeSubstitute.Create(),
                NullLogger.Instance
            );

        build.Should().Throw<ArgumentException>();
    }
}
