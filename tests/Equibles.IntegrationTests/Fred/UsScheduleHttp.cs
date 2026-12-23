using System.Net;
using NSubstitute;

namespace Equibles.IntegrationTests.Fred;

/// <summary>Answers a publisher's address with a recorded body, or 503 where none is given.</summary>
internal static class UsScheduleHttp
{
    public static IHttpClientFactory Factory(Func<Uri, byte[]> body)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new Handler(body)));
        return factory;
    }

    private sealed class Handler(Func<Uri, byte[]> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                body(request.RequestUri!) is { } bytes
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(bytes),
                    }
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            );
    }
}
