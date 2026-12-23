using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.Mcp.Contracts;

/// <summary>
/// Optional reader of the funds holding a listing outside the US, for <c>GetFundsHoldingStock</c> on such a listing.
/// Without one, the tool reads US funds' Form NPORT-P positions in the listing's shares by ISIN; a deployment that also
/// holds other countries' fund portfolios registers one source, which picks the regimes a listing reads (by the
/// security's identifier, by the listing's country, or by the security's ISIN in a register keyed that way, wherever the
/// listing trades) and answers a listing no regime covers itself, naming what is covered. The ticker or the company name
/// never picks a regime.
/// </summary>
public interface IListingFundOwnerSource
{
    /// <summary>
    /// The answer for one listing outside the US, in Markdown: the positions each regime that covers it states, largest
    /// first and naming the regime. Rows of different regimes are never added together, and a filter a regime cannot
    /// apply is refused in the answer, never ignored.
    /// </summary>
    Task<string> Read(ListingFundOwnerQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// A sentence naming the company's listings outside the US where a covered regime holds positions, for a US read that
    /// finds none, or <c>null</c> when it has none. The listings come from the listing registry, never from the ticker text.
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
/// <param name="Offset">Rows to skip.</param>
/// <param name="RegistrantOrSeries">Characters the fund's name or its company's must contain, or <c>null</c>.</param>
/// <param name="PeriodEnd">The quarter end a regime read one quarter at a time is read for, or <c>null</c> for each fund's newest report.</param>
public sealed record ListingFundOwnerQuery(
    EquityIssuer Issuer,
    EquityListing Listing,
    string Symbol,
    int MaxResults,
    int Offset,
    string RegistrantOrSeries,
    DateOnly? PeriodEnd
);
