using System.Net;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// A replay of stored filings can wait, so unlike live reads it takes SEC's first refusal as an
/// order to stop and tries a passing failure once more only.
/// </summary>
public class SecEdgarClientReplayTests
{
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "Slow down")]
    [InlineData(HttpStatusCode.Forbidden, "Request Rate Threshold Exceeded")]
    [InlineData(HttpStatusCode.Forbidden, "Undeclared Automated Tool")]
    public async Task Refused_IsNotRetriedAndCarriesTheStatusAndWords(
        HttpStatusCode status,
        string words
    )
    {
        var handler = new Handler(() =>
            Answer(
                status,
                $"<html><head><style>p {{ color: red }}</style></head><body>\n<h1>{words}</h1></body></html>"
            )
        );

        var act = () => Read(handler);

        var refused = (await act.Should().ThrowAsync<SecRefusedException>()).Which;
        refused.StatusCode.Should().Be(status);
        refused.Words.Should().Be(words);
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ServerError_IsTriedOnceMore()
    {
        var recovering = new Handler(
            () => Answer(HttpStatusCode.ServiceUnavailable, ""),
            () => Answer(HttpStatusCode.OK, "filing")
        );
        (await Read(recovering)).Should().Be("filing");
        recovering.Calls.Should().Be(2);

        var down = new Handler(() => Answer(HttpStatusCode.ServiceUnavailable, ""));
        var act = () => Read(down);
        await act.Should().ThrowAsync<HttpRequestException>();
        down.Calls.Should().Be(2);
    }

    private static Task<string> Read(HttpMessageHandler handler) =>
        new SecEdgarClient(
            new HttpClient(handler),
            NullLogger<SecEdgarClient>.Instance,
            new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string> { ["Sec:RateLimitPauseSeconds"] = "0" }
                )
                .Build()
        ).GetDocumentContentForReplay("0000899243-22-038492", "1932393");

    private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    private sealed class Handler(params Func<HttpResponseMessage>[] answers) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => Task.FromResult(answers[Math.Min(Calls++, answers.Length - 1)]());
    }
}
