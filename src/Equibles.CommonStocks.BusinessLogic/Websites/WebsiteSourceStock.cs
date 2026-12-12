using Equibles.CommonStocks.Data.Helpers;

namespace Equibles.CommonStocks.BusinessLogic.Websites;

/// <summary>
/// The identifying slice of an issuer handed to <see cref="IWebsiteSource"/> implementations,
/// enough for any backend to key its lookup (documents by issuer id, Wikidata by CIK or LEI, a
/// price feed by the venue-qualified symbol) without passing tracked entities between service scopes.
/// </summary>
/// <param name="SharesWebsiteHost">
/// Set by the re-check when another issuer's stored website is on the same registrable domain as
/// <paramref name="Website"/>: a site several issuers hold can be a third party's platform, so
/// <see cref="IWebsiteSource.FindReplacements"/> may move it, or report it for clearing, on
/// evidence that leaves a site one issuer holds alone untouched.
/// </param>
public sealed record WebsiteSourceStock(
    Guid Id,
    string Ticker,
    string Cik,
    string LegalEntityIdentifier = null,
    string Isin = null,
    string MarketIdentifierCode = null,
    string MarketCountryCode = "US",
    string Website = null,
    bool SharesWebsiteHost = false
)
{
    public string Symbol =>
        EquityListingSymbol.Display(Ticker, MarketCountryCode, MarketIdentifierCode);
}
