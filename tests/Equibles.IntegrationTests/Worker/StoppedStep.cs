using Equibles.IntegrationTests.Helpers;
using Equibles.Sec.Repositories;
using Equibles.Worker.Steps;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.IntegrationTests.Worker;

/// <summary>
/// Runs work as a ledger step whose process stops after the work committed and before the ledger
/// recorded it, then again as the restarted process does.
/// </summary>
internal static class StoppedStep
{
    /// <param name="fixture">The database both processes use.</param>
    /// <param name="work">The step's work.</param>
    /// <param name="betweenProcesses">What the first process left, or others do before the second.</param>
    public static async Task RunTwice(
        ParadeDbFixture fixture,
        Func<CancellationToken, Task> work,
        Func<Task> betweenProcesses
    )
    {
        await using var services = new ServiceCollection()
            .AddScoped(_ => fixture.CreateDbContext())
            .AddScoped<BackfillStateRepository>()
            .BuildServiceProvider();
        var runs = 0;
        Task<WorkerStepRound> Run(Action afterwards, CancellationToken cancellationToken) =>
            new WorkerStepLedger(
                "Stopped worker",
                [
                    new WorkerStep(
                        "work",
                        async token =>
                        {
                            await work(token);
                            runs++;
                            afterwards();
                        }
                    ),
                ],
                services.GetRequiredService<IServiceScopeFactory>(),
                NullLogger.Instance
            ).Run(cancellationToken);

        using var stop = new CancellationTokenSource();
        await FluentActions
            .Awaiting(() => Run(stop.Cancel, stop.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        await betweenProcesses();
        var round = await Run(() => { }, CancellationToken.None);

        round.Resumed.Should().BeTrue();
        round.End.Should().Be(WorkerStepRoundEnd.Complete);
        runs.Should().Be(2, "the ledger never heard of the first run");
    }
}
