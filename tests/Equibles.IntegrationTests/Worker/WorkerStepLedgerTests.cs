using System.Diagnostics;
using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories;
using Equibles.TestSupport;
using Equibles.Worker.Steps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.IntegrationTests.Worker;

/// <summary>
/// A round of steps survives a stop at any point: a new ledger over the same database continues at
/// the step in progress, repeats at most the piece in flight and keeps the declared order.
/// </summary>
[Collection(ParadeDbCollection.Name)]
public class WorkerStepLedgerTests : IAsyncLifetime
{
    private const string Worker = "Test worker";

    private readonly ParadeDbFixture _fixture;
    private readonly ManualTimeProvider _time = new();
    private readonly List<string> _log = [];
    private readonly List<string> _reported = [];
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
            (step, _) =>
            {
                _reported.Add(step);
                return Task.CompletedTask;
            },
            _time
        ).Run(cancellationToken);

    private async Task<BackfillState> Row()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Set<BackfillState>().SingleAsync(row => row.Name == Worker);
    }

    private async Task Sql(string statement)
    {
        await using var db = _fixture.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync(statement);
    }

    private Func<CancellationToken, Task> Log(string name) =>
        _ =>
        {
            _log.Add(name);
            return Task.CompletedTask;
        };

    private Func<CancellationToken, Task> Fail(string name) =>
        _ =>
        {
            _log.Add(name);
            throw new InvalidOperationException("boom");
        };

    private static Task Stopped(Func<Task> run) =>
        FluentActions.Awaiting(run).Should().ThrowAsync<OperationCanceledException>();

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    [InlineData("c")]
    [InlineData("d")]
    public async Task Run_StoppedInAnyStep_TheNextProcessContinuesThereInOrder(string stoppedIn)
    {
        using var stop = new CancellationTokenSource();
        List<WorkerStep> Steps() =>
            [
                .. new[] { "a", "b", "c", "d" }.Select(name => new WorkerStep(
                    name,
                    token =>
                    {
                        if (name == stoppedIn && !stop.IsCancellationRequested)
                        {
                            stop.Cancel();
                            token.ThrowIfCancellationRequested();
                        }
                        _log.Add(name);
                        return Task.CompletedTask;
                    }
                )),
            ];

        await Stopped(() => Run(Steps(), stop.Token));
        (await Row()).Step.Should().Be(stoppedIn);
        var round = await Run(Steps());

        _log.Should().Equal("a", "b", "c", "d");
        round.Resumed.Should().BeTrue();
        round.End.Should().Be(WorkerStepRoundEnd.Complete);
        (await Row()).FinishedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task Run_ClosedRound_TheNextRunStartsANewOne()
    {
        List<WorkerStep> steps = [new("a", Log("a")), new("b", Log("b"))];

        await Run(steps);
        var first = await Row();
        var second = await Run(steps);

        second.Resumed.Should().BeFalse();
        (await Row()).RoundId.Should().NotBe(first.RoundId.Value);
        _log.Should().Equal("a", "b", "a", "b");
    }

    [Fact]
    public async Task Run_StoppedBetweenPieces_ResumesAtTheSavedPlace()
    {
        using var stop = new CancellationTokenSource();
        List<WorkerStep> steps =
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
                }
            ),
        ];

        await Stopped(() => Run(steps, stop.Token));
        await Run(steps);
        _log.Should().Equal("0", "1", "2", "3", "4");

        await Run(steps);
        _log.Should().HaveCount(10, "a new round starts from the top");
    }

    [Fact]
    public async Task Run_PlaceThatOutlivesTheRound_IsHandedToTheNextOne()
    {
        List<WorkerStep> steps =
        [
            new(
                "window",
                async (run, _) =>
                {
                    _log.Add(run.Place ?? "the top");
                    await run.SavePlace("half");
                }
            )
            {
                PlaceOutlivesRound = true,
            },
        ];

        await Run(steps);
        await Run(steps);

        _log.Should().Equal("the top", "half");
    }

    [Fact]
    public async Task Run_FailedStep_IsTriedAgainAtItsPlaceBeforeAnyOtherStep()
    {
        var attempts = 0;
        List<WorkerStep> steps =
        [
            new(
                "fails once",
                async (run, _) =>
                {
                    _log.Add($"from {run.Place ?? "the top"}");
                    await run.SavePlace("half");
                    if (++attempts == 1)
                        throw new InvalidOperationException("boom");
                }
            ),
            new("next", Log("next")),
        ];

        var round = await Run(steps);

        _log.Should().Equal("from the top", "from half", "next");
        _time.Waits.Should().Equal(TimeSpan.FromMinutes(1));
        round.End.Should().Be(WorkerStepRoundEnd.Complete);
    }

    [Fact]
    public async Task Run_StepThatGaveUp_TakesItsReadersOutOfTheRoundAndNothingElse()
    {
        List<WorkerStep> steps =
        [
            new("producer", Fail("producer")),
            new("reader", Log("reader")) { Requires = ["producer"] },
            new("reader of the reader", Log("reader of the reader")) { Requires = ["reader"] },
            new("other", Log("other")),
        ];

        var round = await Run(steps);

        round.End.Should().Be(WorkerStepRoundEnd.Incomplete);
        _log.Should().Equal("producer", "producer", "producer", "other");
        _time.Waits.Should().Equal(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
        _reported.Should().Equal("producer");
        (await Row())
            .Unfinished.Should()
            .ContainAll("InvalidOperationException: boom", "left out: producer did not finish");

        _log.Clear();
        (await Run([new("producer", Log("producer")), .. steps.Skip(1)]))
            .End.Should()
            .Be(WorkerStepRoundEnd.Complete);
        _log.Should().Equal("producer", "reader", "reader of the reader", "other");
        (await Row()).Unfinished.Should().BeNull();
    }

    [Fact]
    public async Task Run_StoppedDuringTheRetryPause_TheRestartKeepsTheCountAndThePause()
    {
        using var stop = new CancellationTokenSource();
        List<WorkerStep> steps = [new("fails", Fail("fails")), new("other", Log("other"))];
        _time.OnWait = stop.Cancel;
        await Stopped(() => Run(steps, stop.Token));
        _log.Should().Equal("fails");
        _time.OnWait = null;

        await Run(steps);

        _log.Should().Equal("fails", "fails", "fails", "other");
    }

    [Fact]
    public async Task Run_RoundTakenOverMeanwhile_TheOlderProcessWritesNothingMore()
    {
        using var stop = new CancellationTokenSource();
        BackfillState newer = null;
        var inFlight = CancellationToken.None;
        List<WorkerStep> older =
        [
            new(
                "a",
                async (run, token) =>
                {
                    inFlight = token;
                    // Another process closes this round and is stopped inside the next one.
                    await Run([new("a", Log("a")), new("b", Log("b"))]);
                    await Stopped(() =>
                        Run(
                            [
                                new("a", Log("a")),
                                new(
                                    "b",
                                    stopping =>
                                    {
                                        stop.Cancel();
                                        return Task.FromCanceled(stopping);
                                    }
                                ),
                            ],
                            stop.Token
                        )
                    );
                    newer = await Row();
                    await run.SavePlace("late");
                }
            ),
            new("b", Log("b of the older process")),
        ];

        var round = await Run(older);

        round.End.Should().Be(WorkerStepRoundEnd.TakenOver);
        inFlight.IsCancellationRequested.Should().BeTrue("the work in flight must stop as well");
        _log.Should().Equal("a", "b", "a");
        newer.Step.Should().Be("b");
        (await Row()).Should().BeEquivalentTo(newer);
    }

    [Fact]
    public async Task Run_RoundTakenOverDuringTheRetryPause_TheOlderProcessTriesNothingMore()
    {
        _time.OnWait = () =>
        {
            _time.OnWait = null;
            Run([new("a", Log("a of the newer process"))]).GetAwaiter().GetResult();
        };

        var round = await Run([new("a", Fail("a"))]);

        round.End.Should().Be(WorkerStepRoundEnd.TakenOver);
        _log.Should().Equal("a", "a of the newer process");
        _reported.Should().BeEmpty();
    }

    [Fact]
    public async Task Run_FinishThatCannotBeStored_TheProducerRunsAgainBeforeItsReader()
    {
        var broken = true;
        List<WorkerStep> steps =
        [
            new(
                "producer",
                async _ =>
                {
                    _log.Add("producer");
                    if (broken)
                        await Sql("""ALTER TABLE "BackfillState" RENAME TO "BackfillStateAway" """);
                }
            ),
            new("reader", Log("reader")) { Requires = ["producer"] },
        ];
        try
        {
            await FluentActions.Awaiting(() => Run(steps)).Should().ThrowAsync<Exception>();
        }
        finally
        {
            await Sql("""ALTER TABLE "BackfillStateAway" RENAME TO "BackfillState" """);
        }
        _log.Should().Equal("producer");
        broken = false;

        var round = await Run(steps);

        round.Resumed.Should().BeTrue();
        _log.Should().Equal("producer", "producer", "reader");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_RowLockedByAnotherTransaction_NeitherWaitsNorEntersTheNextStep(
        bool stopped
    )
    {
        using var stop = new CancellationTokenSource();
        await using var other = _fixture.CreateDbContext();
        var blocked = new Stopwatch();
        List<WorkerStep> steps =
        [
            new(
                "a",
                async _ =>
                {
                    await other.Database.BeginTransactionAsync();
                    await other.Database.ExecuteSqlRawAsync(
                        """SELECT 1 FROM "BackfillState" FOR UPDATE"""
                    );
                    if (stopped)
                        stop.CancelAfter(TimeSpan.FromMilliseconds(300));
                    blocked.Start();
                }
            ),
            new("b", Log("b")),
        ];

        var run = FluentActions.Awaiting(() => Run(steps, stop.Token)).Should();
        if (stopped)
            await run.ThrowAsync<OperationCanceledException>();
        else
            await run.ThrowAsync<TimeoutException>();

        blocked.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(stopped ? 8 : 25));
        _log.Should().BeEmpty();
        await other.Database.RollbackTransactionAsync();
        (await Row()).Step.Should().Be("a");
    }

    // The first process runs "a" and "b" and stops in "n", after "n" saved a place; the release
    // that follows declares the list given here.
    [Theory]
    [InlineData("a b producer n>producer c", "a b producer n@half c")]
    [InlineData("new a b n c", "a b new n@half c")]
    [InlineData("a b c n d", "a b c n@half d")]
    [InlineData("a n c", "a b n@half c")]
    [InlineData("a b c", "a b c")]
    [InlineData("b a n c", "a b n@half c")]
    public async Task Run_ReleaseChangesTheListOfAnOpenRound_EachStepRunsOnceAtItsDeclaredPlace(
        string declared,
        string expected
    )
    {
        using var stop = new CancellationTokenSource();
        await Stopped(() =>
            Run(
                [
                    new("a", Log("a")),
                    new("b", Log("b")),
                    new(
                        "n",
                        async (run, token) =>
                        {
                            await run.SavePlace("half");
                            stop.Cancel();
                            token.ThrowIfCancellationRequested();
                        }
                    ),
                    new("c", Log("c")),
                ],
                stop.Token
            )
        );
        var stopped = await Row();

        var round = await Run([
            .. declared
                .Split(' ')
                .Select(step => step.Split('>'))
                .Select(step => new WorkerStep(
                    step[0],
                    (run, _) =>
                    {
                        _log.Add(run.Place == null ? step[0] : $"{step[0]}@{run.Place}");
                        return Task.CompletedTask;
                    }
                )
                {
                    Requires = step[1..],
                }),
        ]);

        round.Resumed.Should().BeTrue();
        round.End.Should().Be(WorkerStepRoundEnd.Complete);
        _log.Should().Equal(expected.Split(' '));
        (await Row()).RoundId.Should().Be(stopped.RoundId);
    }

    [Fact]
    public async Task Run_ReleaseAddsAProducerThatFails_ItsReaderIsLeftOutOfTheOpenRound()
    {
        using var stop = new CancellationTokenSource();
        await Stopped(() =>
            Run(
                [
                    new("a", Log("a")),
                    new(
                        "reader",
                        token =>
                        {
                            stop.Cancel();
                            return Task.FromCanceled(token);
                        }
                    ),
                ],
                stop.Token
            )
        );

        var round = await Run([
            new("a", Log("a")),
            new("producer", Fail("producer")),
            new("reader", Log("reader")) { Requires = ["producer"] },
        ]);

        round.End.Should().Be(WorkerStepRoundEnd.Incomplete);
        _log.Should().Equal("a", "producer", "producer", "producer");
    }

    [Fact]
    public async Task Run_StepAddedBeforeOneInItsRetryPause_RunsAtOnceWithItsOwnTries()
    {
        using var stop = new CancellationTokenSource();
        _time.OnWait = stop.Cancel;
        await Stopped(() => Run([new("n", Fail("n"))], stop.Token));
        _time.OnWait = null;
        _time.Waits.Clear();
        _log.Clear();

        await Run([new("new", Fail("new")), new("n", Log("n"))]);

        _log.Should().Equal("new", "new", "new", "n");
        _time.Waits.Should().Equal(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Run_ReleaseLeavesNothingToRunInTheOpenRound_StartsANewRound()
    {
        using var stop = new CancellationTokenSource();
        await Stopped(() =>
            Run(
                [
                    new("a", Log("a")),
                    new(
                        "removed",
                        token =>
                        {
                            stop.Cancel();
                            return Task.FromCanceled(token);
                        }
                    ),
                ],
                stop.Token
            )
        );

        var round = await Run([new("a", Log("a"))]);

        round.Resumed.Should().BeFalse();
        round.End.Should().Be(WorkerStepRoundEnd.Complete);
        _log.Should().Equal("a", "a");
    }

    [Fact]
    public async Task Run_WithoutAStore_StillRunsEveryStep()
    {
        var ledger = new WorkerStepLedger(
            Worker,
            [new("a", Log("a")), new("b", Log("b")) { Requires = ["a"] }],
            ServiceScopeSubstitute.Create(),
            NullLogger.Instance
        );

        (await ledger.Run(CancellationToken.None)).End.Should().Be(WorkerStepRoundEnd.Complete);

        _log.Should().Equal("a", "b");
    }

    [Fact]
    public void Constructor_StepThatRequiresOneDeclaredLater_IsRefused()
    {
        var build = () =>
            new WorkerStepLedger(
                Worker,
                [new("a", Log("a")) { Requires = ["b"] }, new("b", Log("b"))],
                ServiceScopeSubstitute.Create(),
                NullLogger.Instance
            );

        build.Should().Throw<ArgumentException>();
    }
}
