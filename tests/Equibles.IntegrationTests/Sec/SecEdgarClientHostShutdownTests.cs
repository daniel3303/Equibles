using System.Net;
using Equibles.Core.Contracts;
using Equibles.Integrations.Sec;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Equibles.IntegrationTests.Sec;

public class SecEdgarClientHostShutdownTests
{
    [Fact]
    public async Task GetDocumentContent_HostStopsDuringServerErrorBackoff_EndsWithoutRetrying()
    {
        using var stopping = new CancellationTokenSource();
        var handler = new StopsHostOnFirstRequestHandler(stopping);
        var sut = Client(handler, stopping);

        // No caller token, as most production callers send.
        var act = async () => await sut.GetDocumentContent("0001234567-24-000001", "0001234567");

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().Be(1);
    }

    // A timeout here is a failed read (HttpRequestException); a host stop must stay a
    // cancellation, or callers record a failure for work the stop merely cut off.
    [Fact]
    public async Task GetCompanyMetadata_HostStops_ThrowsCancellationNotReadFailure()
    {
        using var stopping = new CancellationTokenSource();
        var sut = Client(new StopsHostOnFirstRequestHandler(stopping), stopping);

        var act = async () => await sut.GetCompanyMetadata("0001234567");

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetCompanyFacts_HostStops_ThrowsCancellationNotReadFailure()
    {
        using var stopping = new CancellationTokenSource();
        var sut = Client(new StopsHostOnFirstRequestHandler(stopping), stopping);

        var act = async () => await sut.GetCompanyFacts("0001234567");

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetCompanyFacts_CallerCancels_ThrowsCancellationWithoutLoggingError()
    {
        using var caller = new CancellationTokenSource();
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(new StopsHostOnFirstRequestHandler(caller), new(), logger);

        var act = async () => await sut.GetCompanyFacts("0001234567", caller.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        AssertNoErrorLogged(logger);
    }

    [Fact]
    public async Task GetCompanyFilings_HostStops_RethrowsWithoutLoggingError()
    {
        using var stopping = new CancellationTokenSource();
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(new StopsHostOnFirstRequestHandler(stopping), stopping, logger);

        var act = async () => await sut.GetCompanyFilings("0001234567");

        await act.Should().ThrowAsync<OperationCanceledException>();
        AssertNoErrorLogged(logger);
    }

    [Fact]
    public async Task GetActiveCompanies_HostStops_RethrowsWithoutLoggingError()
    {
        using var stopping = new CancellationTokenSource();
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(new StopsHostOnFirstRequestHandler(stopping), stopping, logger);

        var act = async () => await sut.GetActiveCompanies();

        await act.Should().ThrowAsync<OperationCanceledException>();
        AssertNoErrorLogged(logger);
    }

    [Fact]
    public async Task GetFundClassTickers_HostStops_RethrowsWithoutLoggingError()
    {
        using var stopping = new CancellationTokenSource();
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(new StopsHostOnFirstRequestHandler(stopping), stopping, logger);

        var act = async () => await sut.GetFundClassTickers();

        await act.Should().ThrowAsync<OperationCanceledException>();
        AssertNoErrorLogged(logger);
    }

    [Fact]
    public async Task InsideWorkerLane_HostStops_CancelsViaWorkerTokenAfterWorkerTokenFlips()
    {
        using var hostStopping = new CancellationTokenSource();
        using var explicitStop = new CancellationTokenSource();
        using var workerLinked = CancellationTokenSource.CreateLinkedTokenSource(
            explicitStop.Token,
            hostStopping.Token
        );
        var logger = Substitute.For<ILogger<SecEdgarClient>>();
        var sut = Client(new StopsHostOnFirstRequestHandler(hostStopping), hostStopping, logger);

        bool? workerAlreadyCancelled = null;
        var act = () =>
            Task.Run(async () =>
            {
                using var _ = WorkerLane.Enter(
                    typeof(SecEdgarClientHostShutdownTests),
                    workerLinked.Token
                );
                try
                {
                    await sut.GetCompanyFacts("0001234567", workerLinked.Token);
                }
                catch (OperationCanceledException)
                {
                    workerAlreadyCancelled = workerLinked.Token.IsCancellationRequested;
                    throw;
                }
            });

        await act.Should().ThrowAsync<OperationCanceledException>();
        workerAlreadyCancelled.Should().BeTrue();
        AssertNoErrorLogged(logger);
    }

    private static void AssertNoErrorLogged(ILogger<SecEdgarClient> logger) =>
        logger
            .DidNotReceive()
            .Log(
                LogLevel.Error,
                Arg.Any<EventId>(),
                Arg.Any<object>(),
                Arg.Any<Exception>(),
                Arg.Any<Func<object, Exception, string>>()
            );

    private static SecEdgarClient Client(
        HttpMessageHandler handler,
        CancellationTokenSource stopping,
        ILogger<SecEdgarClient> logger = null
    )
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string> { ["Sec:ContactEmail"] = "test@example.com" }
            )
            .Build();
        return new SecEdgarClient(
            new HttpClient(handler),
            logger ?? Substitute.For<ILogger<SecEdgarClient>>(),
            config,
            hostLifetime: lifetime
        );
    }

    // The first request answers 503 and stops the host; a retry would get the document.
    private sealed class StopsHostOnFirstRequestHandler(CancellationTokenSource stopping)
        : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            Requests++;
            if (Requests > 1)
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("document"),
                    }
                );
            stopping.Cancel();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}
