using Equibles.CommonStocks.Data.Models;

namespace Equibles.Finra.Mcp.Contracts;

/// <summary>
/// Optional reader for <c>GetShortInterest</c> on a listing the SEC directory does not hold: one outside the US, or a
/// foreign company's US over-the-counter line, whose FINRA rows it reads by listing id. A deployment that holds such
/// rows registers one source, which picks the regimes a listing reads (by the listing's market or country, or by the
/// security's ISIN or the company's LEI for a register keyed that way, wherever the listing trades) and answers a
/// listing no regime covers itself, naming what is covered. The ticker or the company name never picks a regime.
///
/// Nothing is registered by default and none is required: without a source, a <c>MIC:TICKER</c> symbol is answered
/// that only US listings are covered, never with an empty table that would read as no short interest.
/// </summary>
public interface IListingShortSource
{
    /// <summary>
    /// The answer for one listing outside the US, in Markdown: its short interest as each regime that covers it states
    /// it, newest first and naming the regime. Rows of different regimes are never added together.
    /// </summary>
    Task<string> Read(ListingShortQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// A sentence naming the company's listings outside the US that a covered regime reads, for a US read that finds no
    /// FINRA rows, or <c>null</c> when it has none. The listings come from the listing registry, never from the ticker
    /// text.
    /// </summary>
    Task<string> ListingsElsewhere(
        EquityIssuer issuer,
        CancellationToken cancellationToken = default
    );
}

/// <summary>One call for a listing outside the US, its arguments already validated and clamped as the US read clamps them.</summary>
/// <param name="Issuer">The company.</param>
/// <param name="Listing">The listing the caller named, active and verified.</param>
/// <param name="Symbol">The listing as <c>MIC:TICKER</c>.</param>
/// <param name="MaxResults">Rows per page.</param>
/// <param name="Offset">Rows to skip, newest first.</param>
/// <param name="FromDate">First position date to include.</param>
/// <param name="ToDate">Last position date to include.</param>
public sealed record ListingShortQuery(
    EquityIssuer Issuer,
    EquityListing Listing,
    string Symbol,
    int MaxResults,
    int Offset,
    DateOnly FromDate,
    DateOnly ToDate
);
