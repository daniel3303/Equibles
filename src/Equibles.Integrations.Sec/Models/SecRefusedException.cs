using System.Net;
using System.Net.Http;

namespace Equibles.Integrations.Sec.Models;

/// <summary>
/// SEC answered a replay's request with 403 or 429. The caller must send no further request of that
/// run; <see cref="Words"/> is the start of SEC's answer as plain text, for whoever reads the log.
/// </summary>
public sealed class SecRefusedException(HttpStatusCode statusCode, string words, string url)
    : HttpRequestException(
        $"SEC refused {url} with {(int)statusCode}: {words}",
        inner: null,
        statusCode
    )
{
    public string Words { get; } = words;
}
