using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Messaging.Contracts.Activity;
using Equibles.Worker;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.UnitTests.Worker;

public class BaseScraperWorkerFaultActivityOomTests
{
    [Fact]
    public async Task FaultedCycle_ActivityLoggerThrowsOutOfMemory_StillBacksOff()
    {
        var parked = new TaskCompletionSource();
        var logger = Substitute.For<ILogger>();
        logger
            .When(l =>
                l.Log(
                    LogLevel.Debug,
                    Arg.Any<EventId>(),
                    Arg.Any<object>(),
                    Arg.Any<Exception>(),
                    Arg.Any<Func<object, Exception, string>>()
                )
            )
            .Do(_ => throw new OutOfMemoryException());

        var bus = Substitute.For<IBus>();
        bus.Publish(Arg.Any<ScraperActivity>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("bus down")));
        var scope = Substitute.For<IServiceScope>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        serviceProvider.GetService(typeof(IBus)).Returns(bus);
        scope.ServiceProvider.Returns(serviceProvider);
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        using var worker = new FaultThenParkWorker(
            logger,
            scopeFactory,
            new ErrorReporter(scopeFactory, Substitute.For<ILogger<ErrorReporter>>()),
            parked
        );

        await worker.StartAsync(CancellationToken.None);
        await parked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.StopAsync(CancellationToken.None);

        worker.Waits.Should().ContainSingle().Which.Should().Be(TimeSpan.FromMilliseconds(5));
    }

    private sealed class FaultThenParkWorker : BaseScraperWorker
    {
        private readonly TaskCompletionSource _parked;
        private int _cycle;

        public List<TimeSpan> Waits { get; } = [];

        public FaultThenParkWorker(
            ILogger logger,
            IServiceScopeFactory scopeFactory,
            ErrorReporter errorReporter,
            TaskCompletionSource parked
        )
            : base(logger, scopeFactory, errorReporter)
        {
            _parked = parked;
        }

        protected override string WorkerName => "FaultThenPark";
        protected override TimeSpan SleepInterval => TimeSpan.FromHours(1);
        protected override TimeSpan ErrorBackoffInterval => TimeSpan.FromMilliseconds(5);
        protected override ErrorSource ErrorSource => ErrorSource.Other;

        protected override Task DoWork(CancellationToken stoppingToken)
        {
            if (++_cycle == 1)
                throw new InvalidOperationException("boom");
            _parked.TrySetResult();
            return Task.Delay(Timeout.Infinite, stoppingToken);
        }

        protected override Task WaitForNextCycle(TimeSpan interval, CancellationToken stoppingToken)
        {
            Waits.Add(interval);
            return Task.CompletedTask;
        }
    }
}
