#nullable enable

using System.Net;
using Equibles.Core.Contracts;
using Equibles.Integrations.Common.RateLimiter;
using Equibles.Integrations.Sec;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Equibles.UnitTests.Sec;

public class SecEdgarClientShutdownCancellationTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task InsideWorkerLane_HostStops_WorkerTokenIsAlreadyCancelledBeforeRequestTokenFires()
    {
        using var hostStopping = new CancellationTokenSource();
        using var explicitStop = new CancellationTokenSource();
        using var workerLinked = CancellationTokenSource.CreateLinkedTokenSource(
            explicitStop.Token,
            hostStopping.Token
        );
        bool? workerTokenCancelledWhenRequestFired = null;
        var requestStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handler = new ObservingBlockingHandler(ct =>
        {
            ct.Register(() =>
                workerTokenCancelledWhenRequestFired = workerLinked.Token.IsCancellationRequested
            );
            requestStarted.TrySetResult();
        });
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(handler, logger, hostStopping.Token);

        var requestTask = Task.Run(async () =>
        {
            using var _ = WorkerLane.Enter(
                typeof(SecEdgarClientShutdownCancellationTests),
                workerLinked.Token
            );
            return await sut.GetCompanyFilings("0000320193");
        });

        await requestStarted.Task.WaitAsync(Deadline);
        await hostStopping.CancelAsync();

        var act = async () => await requestTask.WaitAsync(Deadline);
        await act.Should().ThrowAsync<OperationCanceledException>();
        workerTokenCancelledWhenRequestFired.Should().BeTrue();
        AssertNoErrorLogged(logger);
    }

    [Fact]
    public async Task InsideWorkerLane_WorkerTokenStopsAlone_CancelsRequestWithoutHostStop()
    {
        using var hostStopping = new CancellationTokenSource();
        using var workerStopping = new CancellationTokenSource();
        var requestStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handler = new ObservingBlockingHandler(_ => requestStarted.TrySetResult());
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(handler, logger, hostStopping.Token);

        var requestTask = Task.Run(async () =>
        {
            using var _ = WorkerLane.Enter(
                typeof(SecEdgarClientShutdownCancellationTests),
                workerStopping.Token
            );
            return await sut.GetActiveCompanies();
        });

        await requestStarted.Task.WaitAsync(Deadline);
        await workerStopping.CancelAsync();

        var act = async () => await requestTask.WaitAsync(Deadline);
        await act.Should().ThrowAsync<OperationCanceledException>();
        hostStopping.IsCancellationRequested.Should().BeFalse();
        AssertNoErrorLogged(logger);
    }

    [Fact]
    public async Task OutsideWorkerLane_HostStops_CancelsRequestImmediately()
    {
        using var hostStopping = new CancellationTokenSource();
        var requestStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var handler = new ObservingBlockingHandler(_ => requestStarted.TrySetResult());
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(handler, logger, hostStopping.Token);

        var requestTask = Task.Run(async () => await sut.GetFundClassTickers());

        await requestStarted.Task.WaitAsync(Deadline);
        await hostStopping.CancelAsync();

        var act = async () => await requestTask.WaitAsync(Deadline);
        await act.Should().ThrowAsync<OperationCanceledException>();
        AssertNoErrorLogged(logger);
    }

    [Fact]
    public async Task GetCompanyFilings_HostStops_RethrowsWithoutLoggingError()
    {
        using var hostStopping = new CancellationTokenSource();
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(new CancelHostOnRequestHandler(hostStopping), logger, hostStopping.Token);

        var act = async () => await sut.GetCompanyFilings("0000320193");

        await act.Should().ThrowAsync<OperationCanceledException>();
        AssertNoErrorLogged(logger);
    }

    [Fact]
    public async Task GetActiveCompanies_HostStops_RethrowsWithoutLoggingError()
    {
        using var hostStopping = new CancellationTokenSource();
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(new CancelHostOnRequestHandler(hostStopping), logger, hostStopping.Token);

        var act = async () => await sut.GetActiveCompanies();

        await act.Should().ThrowAsync<OperationCanceledException>();
        AssertNoErrorLogged(logger);
    }

    [Fact]
    public async Task GetFundClassTickers_HostStops_RethrowsWithoutLoggingError()
    {
        using var hostStopping = new CancellationTokenSource();
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(new CancelHostOnRequestHandler(hostStopping), logger, hostStopping.Token);

        var act = async () => await sut.GetFundClassTickers();

        await act.Should().ThrowAsync<OperationCanceledException>();
        AssertNoErrorLogged(logger);
    }

    [Fact]
    public async Task GetCompanyFacts_CallerCancels_RethrowsOperationCanceledWithoutLoggingError()
    {
        using var caller = new CancellationTokenSource();
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(new CancelHostOnRequestHandler(caller), logger, CancellationToken.None);

        var act = async () => await sut.GetCompanyFacts("0000320193", caller.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        AssertNoErrorLogged(logger);
    }

    [Fact]
    public async Task GetCompanyFacts_HostStops_RethrowsOperationCanceledWithoutLoggingError()
    {
        using var hostStopping = new CancellationTokenSource();
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(new CancelHostOnRequestHandler(hostStopping), logger, hostStopping.Token);

        var act = async () => await sut.GetCompanyFacts("0000320193");

        await act.Should().ThrowAsync<OperationCanceledException>();
        AssertNoErrorLogged(logger);
    }

    [Fact]
    public async Task GetCompanyFacts_HttpTimeoutWhileNotStopping_StillThrowsHttpRequestException()
    {
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(new TimedOutHandler(), logger, CancellationToken.None);

        var act = async () => await sut.GetCompanyFacts("0000320193", CancellationToken.None);

        (
            await act.Should().ThrowAsync<HttpRequestException>()
        ).WithInnerException<OperationCanceledException>();
    }

    private static void AssertNoErrorLogged(ILogger<SecEdgarClient> logger)
    {
        logger
            .DidNotReceive()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception?>(),
                Arg.Any<Func<object, Exception?, string>>()
            );
    }

    private static SecEdgarClient Client(
        HttpMessageHandler handler,
        ILogger<SecEdgarClient> logger,
        CancellationToken hostStopping
    )
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(hostStopping);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?> { ["Sec:ContactEmail"] = "test@example.com" }
            )
            .Build();
        return new SecEdgarClient(
            new RateLimiter(100, TimeSpan.FromSeconds(1)),
            new HttpClient(handler),
            logger,
            config,
            hostLifetime: lifetime
        );
    }

    private sealed class ObservingBlockingHandler(Action<CancellationToken> onSend)
        : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            onSend(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class CancelHostOnRequestHandler(CancellationTokenSource cts)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException(cts.Token);
        }
    }

    private sealed class TimedOutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) =>
            throw new TaskCanceledException(
                "The request was canceled due to the configured timeout."
            );
    }
}
