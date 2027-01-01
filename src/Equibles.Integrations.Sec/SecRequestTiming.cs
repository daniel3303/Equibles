using System.Diagnostics;

namespace Equibles.Integrations.Sec;

/// <summary>
/// What a request waited for this client's own pacing before it was sent, stated on the request so a
/// handler of the host can measure it. A retry states its own wait; the backoff before it is not part.
/// </summary>
public static class SecRequestTiming
{
    public static readonly HttpRequestOptionsKey<TimeSpan> LimiterWait = new(
        "Equibles.Sec.LimiterWait"
    );

    internal static HttpRequestMessage Get(string url, long waitStarted)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Options.Set(LimiterWait, Stopwatch.GetElapsedTime(waitStarted));
        return request;
    }
}
