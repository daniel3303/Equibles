using System.Net;

namespace Equibles.UnitTests.EquiblesApi;

// Answers each request with the next queued response and keeps the requests for assertions.
internal sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpResponseMessage>> _responses = new();

    public List<HttpRequestMessage> Requests { get; } = [];
    public List<string> Bodies { get; } = [];

    public StubHttpHandler Answer(
        HttpStatusCode status,
        string body,
        params (string Name, string Value)[] headers
    )
    {
        _responses.Enqueue(() =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
            foreach (var (name, value) in headers)
                response.Headers.TryAddWithoutValidation(name, value);
            return response;
        });
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        Requests.Add(request);
        Bodies.Add(
            request.Content == null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken)
        );
        return _responses.Dequeue()();
    }
}
