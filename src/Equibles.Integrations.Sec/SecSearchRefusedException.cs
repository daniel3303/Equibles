using System.Net;

namespace Equibles.Integrations.Sec;

/// <summary>SEC refused a search; asking again soon can prolong the refusal.</summary>
public sealed class SecSearchRefusedException(HttpStatusCode statusCode, string answer)
    : Exception($"SEC's search refused the request with {(int)statusCode}.")
{
    public HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>The start of the answer's body.</summary>
    public string Answer { get; } = answer;
}
