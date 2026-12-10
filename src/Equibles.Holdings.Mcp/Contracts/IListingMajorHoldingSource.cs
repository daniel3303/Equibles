using Equibles.CommonStocks.Data.Models;

namespace Equibles.Holdings.Mcp.Contracts;

/// <summary>
/// Optional reader of the major-holding notifications published outside the US, for <c>GetBeneficialOwnership</c> on a
/// listing outside the US. Schedules 13D and 13G cover US listings only; a deployment that holds other regulators'
/// notifications registers one source, which picks the regimes a listing reads (its country's, and any other holding a
/// notification naming the company) and answers a listing no regime covers itself, naming what is covered. The ticker or
/// the company name never picks a regime.
///
/// Nothing is registered by default and none is required: without a source, a <c>MIC:TICKER</c> symbol is answered that
/// only US listings are covered, never with an empty list that would read as no large holders.
/// </summary>
public interface IListingMajorHoldingSource
{
    /// <summary>
    /// The answer for one listing outside the US, in Markdown: the notifications each regime that covers it publishes,
    /// newest first and naming the regime. Rows of different regimes are never added together.
    /// </summary>
    Task<string> Read(
        ListingMajorHoldingQuery query,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// A sentence naming the company's listings outside the US whose regimes hold a notification naming it, for a US read
    /// that finds no Schedule 13D or 13G, or <c>null</c> when it has none. The listings come from the listing registry,
    /// never from the ticker text.
    /// </summary>
    Task<string> ListingsElsewhere(
        EquityIssuer issuer,
        CancellationToken cancellationToken = default
    );
}

/// <summary>One call for a listing outside the US, its arguments already clamped as the US read clamps them.</summary>
/// <param name="Issuer">The company.</param>
/// <param name="Listing">The listing the caller named, active and verified.</param>
/// <param name="Symbol">The listing as <c>MIC:TICKER</c>.</param>
/// <param name="MaxResults">Rows per page; the source may hold a page to a smaller cap of its own and says so.</param>
/// <param name="Offset">Rows to skip.</param>
public sealed record ListingMajorHoldingQuery(
    EquityIssuer Issuer,
    EquityListing Listing,
    string Symbol,
    int MaxResults,
    int Offset
);
