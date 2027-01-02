using System.Net;
using System.Net.Http;

namespace Equibles.Integrations.Sec;

/// <summary>
/// SEC answered, but the body exceeded <see cref="HttpClient.MaxResponseContentBufferSize"/>.
/// The status is <see cref="HttpStatusCode.OK"/> so callers that treat a missing status as an
/// outage see a deterministic refusal, and the failure is not retried as a transient network error.
/// </summary>
public sealed class SecResponseTooLargeException : HttpRequestException
{
    public SecResponseTooLargeException(
        string url,
        long limitBytes,
        Exception innerException = null
    )
        : base(
            HttpRequestError.ConfigurationLimitExceeded,
            $"SEC response from {url} exceeded the {limitBytes} byte buffer limit.",
            innerException,
            HttpStatusCode.OK
        )
    {
        Url = url;
        LimitBytes = limitBytes;
    }

    public string Url { get; }

    public long LimitBytes { get; }
}
