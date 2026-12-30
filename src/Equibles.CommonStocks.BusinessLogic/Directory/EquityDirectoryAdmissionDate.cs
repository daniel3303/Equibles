using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.EquityMarkets.Data.Catalog;

namespace Equibles.CommonStocks.BusinessLogic.Directory;

// Preserves a continuing listing's first admission date when a venue restates it near a recorded SEC succession.
internal static class EquityDirectoryAdmissionDate
{
    public static bool AcceptsRestatedDate(
        EquityDirectoryListingInput input,
        EquityIssuer issuer,
        EquitySecurity security,
        EquityListing listing,
        IEnumerable<EquityIssuerSuccession> successions
    )
    {
        if (
            input.ListedOn is not { } stated
            || listing.ListedOn is not { } recorded
            || stated <= recorded
            || input.DelistedOn.HasValue
            || input.SecondLine
            || listing.IsSecondLine
            || listing.DelistedOn.HasValue
            || input.Source == EquityMarketCatalog.RegisterDirectorySource
            || input.ProvenSecurityId != security.Id
        )
            return false;
        var presentationSecurityId =
            issuer.Presentation?.Listing?.EquitySecurityId
            ?? (
                issuer.Presentation is { } presentation
                && security.Listings.Any(row => row.Id == presentation.EquityListingId)
                    ? security.Id
                    : (Guid?)null
            );
        if (presentationSecurityId != security.Id)
            return false;
        var currentCik = CikNormalizer.Canonicalize(issuer.Cik);
        if (currentCik == null)
            return false;
        return successions.Any(succession =>
            succession.EquityIssuerId == issuer.Id
            && CikNormalizer.Canonicalize(succession.SuccessorCik) == currentCik
            && recorded < succession.HandoverOn
            && Math.Abs(stated.DayNumber - succession.HandoverOn.DayNumber)
                <= CusipHandoverRule.WindowDays
        );
    }
}
