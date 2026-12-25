using Equibles.Integrations.Sec.Models;

namespace Equibles.Integrations.Sec.Contracts;

/// <summary>
/// Opt-in full-text search on the scoped <see cref="ISecEdgarClient"/> implementation. Each call
/// sends one request and never repeats it: the caller owns the pace and decides when to ask again.
/// </summary>
public interface ISecFullTextSearchClient
{
    /// <summary>Reads one page of the filings whose text holds the query's phrase.</summary>
    /// <exception cref="SecSearchRefusedException">SEC answered 403 or 429.</exception>
    /// <exception cref="SecSearchIncompleteException">
    /// The answer is not the whole answer to the query sent, or cannot be read.
    /// </exception>
    /// <exception cref="HttpRequestException">SEC did not answer, or answered with another error.</exception>
    Task<SecFullTextSearchPage> SearchFilings(
        SecFullTextSearchQuery query,
        int offset,
        CancellationToken cancellationToken = default
    );
}
