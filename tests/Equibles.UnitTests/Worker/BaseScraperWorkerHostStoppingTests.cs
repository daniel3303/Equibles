#nullable enable

using Equibles.Core.Contracts;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.UnitTests.Worker;

public class BaseScraperWorkerHostStoppingTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ExecuteAsync_HostApplicationStoppingCancelled_CancelsDoWorkWithoutFaultOrReport()
    {
        using var hostStopping = new CancellationTokenSource();
        await using var services = BuildServices(hostStopping.Token);
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
        var logger = Substitute.For<ILogger>();
        var errorScopeFactory = Substitute.For<IServiceScopeFactory>();
        var errorReporter = new ErrorReporter(
            errorScopeFactory,
            Substitute.For<ILogger<ErrorReporter>>()
        );
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var worker = new ProbeWorker(
            logger,
            scopeFactory,
            errorReporter,
            async stoppingToken =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
        );

        await worker.StartAsync(CancellationToken.None);
        await entered.Task.WaitAsync(Deadline);

        await hostStopping.CancelAsync();
        await worker.ExecuteTask!.WaitAsync(Deadline);
        await worker.StopAsync(CancellationToken.None);

        worker.ExecuteTask.IsCompletedSuccessfully.Should().BeTrue();
        logger
            .DidNotReceive()
            .Log(
                LogLevel.Critical,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        logger
            .Received(1)
            .Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("cancelled")),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        errorScopeFactory.DidNotReceive().CreateScope();
    }

    [Fact]
    public async Task ExecuteAsync_StopAsyncAloneWhileHostRunning_StillCancelsDoWorkCleanly()
    {
        using var hostStopping = new CancellationTokenSource();
        await using var services = BuildServices(hostStopping.Token);
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
        var logger = Substitute.For<ILogger>();
        var errorScopeFactory = Substitute.For<IServiceScopeFactory>();
        var errorReporter = new ErrorReporter(
            errorScopeFactory,
            Substitute.For<ILogger<ErrorReporter>>()
        );
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var worker = new ProbeWorker(
            logger,
            scopeFactory,
            errorReporter,
            async stoppingToken =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
        );

        await worker.StartAsync(CancellationToken.None);
        await entered.Task.WaitAsync(Deadline);

        await worker.StopAsync(CancellationToken.None);

        hostStopping.IsCancellationRequested.Should().BeFalse();
        worker.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
        logger
            .DidNotReceive()
            .Log(
                LogLevel.Critical,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
        logger
            .Received(1)
            .Log(
                LogLevel.Information,
                Arg.Any<EventId>(),
                Arg.Is<object>(o => o.ToString()!.Contains("cancelled")),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    [Fact]
    public async Task ExecuteAsync_NoHostLifetimeRegistered_RunsAndStopsCleanly()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
        var logger = Substitute.For<ILogger>();
        var errorScopeFactory = Substitute.For<IServiceScopeFactory>();
        var errorReporter = new ErrorReporter(
            errorScopeFactory,
            Substitute.For<ILogger<ErrorReporter>>()
        );
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var worker = new ProbeWorker(
            logger,
            scopeFactory,
            errorReporter,
            async stoppingToken =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
        );

        await worker.StartAsync(CancellationToken.None);
        await entered.Task.WaitAsync(Deadline);
        await worker.StopAsync(CancellationToken.None);

        worker.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_ChildLinkedToWorkerLaneStoppingToken_WorkerTokenAlreadyCancelledWhenChildFires()
    {
        using var hostStopping = new CancellationTokenSource();
        await using var services = BuildServices(hostStopping.Token);
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
        var logger = Substitute.For<ILogger>();
        var errorScopeFactory = Substitute.For<IServiceScopeFactory>();
        var errorReporter = new ErrorReporter(
            errorScopeFactory,
            Substitute.For<ILogger<ErrorReporter>>()
        );
        var childLinked = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        bool? workerCancelledAtChildCallback = null;
        bool? workerCancelledAtCatch = null;

        using var worker = new ProbeWorker(
            logger,
            scopeFactory,
            errorReporter,
            async stoppingToken =>
            {
                WorkerLane.StoppingToken.Should().Be(stoppingToken);
                using var child = CancellationTokenSource.CreateLinkedTokenSource(
                    WorkerLane.StoppingToken
                );
                using var registration = child.Token.Register(() =>
                    workerCancelledAtChildCallback = stoppingToken.IsCancellationRequested
                );
                childLinked.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, child.Token);
                }
                catch (OperationCanceledException)
                {
                    workerCancelledAtCatch = stoppingToken.IsCancellationRequested;
                    throw;
                }
            }
        );

        await worker.StartAsync(CancellationToken.None);
        await childLinked.Task.WaitAsync(Deadline);

        await hostStopping.CancelAsync();
        await worker.ExecuteTask!.WaitAsync(Deadline);
        await worker.StopAsync(CancellationToken.None);

        workerCancelledAtChildCallback.Should().BeTrue();
        workerCancelledAtCatch.Should().BeTrue();
        worker.ExecuteTask.IsCompletedSuccessfully.Should().BeTrue();
    }

    private static ServiceProvider BuildServices(CancellationToken hostStopping)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(hostStopping);
        return new ServiceCollection().AddSingleton(lifetime).BuildServiceProvider();
    }

    private sealed class ProbeWorker(
        ILogger logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        Func<CancellationToken, Task> work
    ) : BaseScraperWorker(logger, scopeFactory, errorReporter)
    {
        protected override string WorkerName => "HostStoppingProbeWorker";
        protected override TimeSpan SleepInterval => TimeSpan.FromHours(1);
        protected override ErrorSource ErrorSource => ErrorSource.Other;
        protected override bool PacedOnStartup => false;

        protected override Task DoWork(CancellationToken stoppingToken) => work(stoppingToken);
    }
}
