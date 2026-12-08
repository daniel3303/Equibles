using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.Repositories.Models;

/// <summary>
/// A verified line a company trades on outside the US that can stand for it at home, and whether it trades in its
/// home country; a reader composes further on it, so it is a class EF can project through.
/// </summary>
public sealed class EquityHomeLine
{
    public EquityIssuer Issuer { get; init; }
    public EquityListing Listing { get; init; }

    // In its security's ISIN country, or in Canada for an ISIN-less line of a company SEC records as Canadian.
    public bool InHomeCountry { get; init; }
}
