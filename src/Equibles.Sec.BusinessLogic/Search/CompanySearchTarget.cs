using Equibles.Sec.Data.Models.Chunks;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// One company (and optional fund share class) to search inside a multi-company document search.
/// </summary>
public sealed record CompanySearchTarget(string Ticker, string FundSeriesId = null);

/// <summary>
/// Outcome of searching one company inside a multi-company search, distinguishing no match from
/// partial results, budget exhaustion, or unreadable fund passages.
/// </summary>
public sealed record CompanySearchResult(
    string Ticker,
    List<Chunk> Chunks,
    bool Incomplete = false,
    bool TimedOut = false,
    bool Unread = false
);
