using Equibles.CommonStocks.Data.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.HostedService.Services;

/// <summary>
/// Decides whether one copy of a filing's cover 12(b) row belongs to the issuer that stores the
/// copy. Each answer depends only on the cover itself and SEC's ticker directory, never on which
/// copy or filing was read first, so every copy of a combined filing settles the same owner.
/// </summary>
internal static class CoverRowOwnership
{
    /// <summary>
    /// A row the cover names keeps that registrant. An open row (several registrants, no member
    /// naming one) goes to whichever of the cover's registrants and this issuer SEC's directory last
    /// listed its symbol under; a directory CIK outside them is another company's reuse, not
    /// evidence. When the directory is silent, a report carrying the filer's financial statements
    /// gives a member-less row to its filer CIK, the registrant those statements present; any
    /// other filing's filer CIK is only the first registrant listed, so the row goes to no one.
    /// </summary>
    /// <param name="directoryHolders">
    /// The CIKs SEC's directory listed the row's symbol under on its latest day showing it.
    /// </param>
    public static bool IsIssuersRow(
        ParsedSecurityListing listing,
        EquityIssuer issuer,
        IReadOnlyCollection<string> coverRegistrantCiks,
        IReadOnlyCollection<string> directoryHolders,
        bool carriesFinancialStatements
    )
    {
        if (listing.RegistrantCik != null)
            return XbrlFactExtractionService.FilesForIssuer(listing.RegistrantCik, issuer);
        if (listing.IsSoleCoRegistrantRow)
            return !XbrlFactExtractionService.FilesForIssuer(listing.FilerCik, issuer);
        // A row whose context names no usable CIK keeps the filing's own issuer, as before
        // contexts were read.
        if (!IsUsableCik(listing.FilerCik))
            return true;

        var named = directoryHolders
            .Where(holder =>
                XbrlFactExtractionService.FilesForIssuer(holder, issuer)
                || coverRegistrantCiks.Any(cik => SameCik(cik, holder))
            )
            .ToList();
        var issuers = named.Count(holder =>
            XbrlFactExtractionService.FilesForIssuer(holder, issuer)
        );
        if (named.Count > 0 && issuers == named.Count)
            return true;
        if (named.Count > 0 && issuers == 0)
            return false;

        return !listing.IsCoRegistrantRow
            && carriesFinancialStatements
            && XbrlFactExtractionService.FilesForIssuer(listing.FilerCik, issuer);
    }

    /// <summary>True for an open row, the only kind <see cref="IsIssuersRow"/> asks SEC's directory about.</summary>
    public static bool NeedsDirectory(ParsedSecurityListing listing) =>
        listing.RegistrantCik == null
        && !listing.IsSoleCoRegistrantRow
        && IsUsableCik(listing.FilerCik);

    private static bool IsUsableCik(string cik) =>
        !string.IsNullOrEmpty(cik) && cik.All(char.IsAsciiDigit) && cik.TrimStart('0').Length > 0;

    private static bool SameCik(string first, string second) =>
        IsUsableCik(first) && IsUsableCik(second) && first.TrimStart('0') == second.TrimStart('0');
}
