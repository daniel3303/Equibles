using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.Mcp.Contracts;

/// <summary>
/// Optional reader of the filing registers a host covers for a listing outside the US, for <c>ListFilings</c>.
/// Stored searchable documents remain the primary corpus; a deployment that also holds exchange or regulator
/// filing catalogues registers one source to serve them alongside stored documents (or narrowed by <c>query</c>
/// or <c>regime</c>), resolve recorded issuer lines, and point a US read with no stored documents to the
/// company's covered listings outside the US.
///
/// Nothing is registered by default and none is required: without a source, <c>ListFilings</c> reads stored
/// documents only.
/// </summary>
public interface IListingFilingSource
{
    /// <summary>
    /// Resolves a listing outside the US that is not in the tracked listings table (for example, a recorded
    /// issuer line), returning the issuer, its tracked listing, its display symbol, and an optional notice,
    /// or <c>null</c> when unknown.
    /// </summary>
    Task<ResolvedFilingListing> ResolveRecordedListing(
        string ticker,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Validates <c>query</c> or <c>regime</c> for a market-wide or US call that reads stored documents only.
    /// Returns <c>null</c> when the call may proceed against stored documents, or an error message to answer
    /// with when a parameter does not apply.
    /// </summary>
    Task<string> ValidateStoredOnlyCall(
        EquityIssuer issuer,
        string query,
        string regime,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Whether any filing register covers this listing outside the US. When <c>false</c> and neither
    /// <c>query</c> nor <c>regime</c> was passed, <c>ListFilings</c> answers with its built-in stored-document
    /// table.
    /// </summary>
    Task<bool> CoversListing(EquityListing listing, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads one page of filings for a listing outside the US, in Markdown, combining stored searchable
    /// documents and the listing's filing registers grouped by regime without merging across them. A filter
    /// that does not apply is refused in the answer, never ignored.
    /// </summary>
    Task<string> Read(ListingFilingQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// A sentence naming the company's listings outside the US that a filing register covers, for a US read
    /// with no stored documents, or <c>null</c> when it has none. The listings come from the listing registry,
    /// never from the ticker text.
    /// </summary>
    Task<string> ListingsElsewhere(
        EquityIssuer issuer,
        CancellationToken cancellationToken = default
    );
}

/// <summary>One recorded line outside the US resolved to its company's tracked listing.</summary>
/// <param name="Issuer">The company.</param>
/// <param name="Listing">The company's tracked listing.</param>
/// <param name="Symbol">The tracked listing as <c>MIC:TICKER</c>.</param>
/// <param name="RecordedLineNotice">Optional notice naming the asked line and the tracked listing read instead.</param>
public sealed record ResolvedFilingListing(
    EquityIssuer Issuer,
    EquityListing Listing,
    string Symbol,
    string RecordedLineNotice = null
);

/// <summary>One <c>ListFilings</c> call for a listing outside the US, its shared arguments already validated.</summary>
/// <param name="Issuer">The company.</param>
/// <param name="Listing">The listing the caller named, active and verified.</param>
/// <param name="Symbol">The listing as <c>MIC:TICKER</c>.</param>
/// <param name="Page">1-based page number.</param>
/// <param name="MaxItems">Maximum items per page, already clamped to <c>McpLimit</c>.</param>
/// <param name="StartDate">Earliest filing date, or <c>null</c>.</param>
/// <param name="EndDate">Latest filing date, or <c>null</c>.</param>
/// <param name="DocumentType">Parsed stored-document type filter, or <c>null</c>.</param>
/// <param name="ItemNumber">Normalized SEC 8-K item number, or <c>null</c>.</param>
/// <param name="Query">Raw title/category word filter, or <c>null</c>.</param>
/// <param name="Regime">Requested filing regime key, or <c>null</c>.</param>
/// <param name="RecordedLineNotice">Notice when resolved through a recorded line, or <c>null</c>.</param>
public sealed record ListingFilingQuery(
    EquityIssuer Issuer,
    EquityListing Listing,
    string Symbol,
    int Page,
    int MaxItems,
    DateOnly? StartDate,
    DateOnly? EndDate,
    DocumentType DocumentType,
    string ItemNumber,
    string Query,
    string Regime,
    string RecordedLineNotice = null
);
