using System.Net;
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
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        var handler = new StopsHostOnFirstRequestHandler(stopping);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string> { ["Sec:ContactEmail"] = "test@example.com" }
            )
            .Build();
        var sut = new SecEdgarClient(
            new HttpClient(handler),
            Substitute.For<ILogger<SecEdgarClient>>(),
            config,
            hostLifetime: lifetime
        );

        // No caller token, as most production callers send.
        var act = async () => await sut.GetDocumentContent("0001234567-24-000001", "0001234567");

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.Requests.Should().Be(1);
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
