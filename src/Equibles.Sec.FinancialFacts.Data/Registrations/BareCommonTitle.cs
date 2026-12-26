using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Registrations;

/// <summary>
/// The registered title that is the one word "Common". It names a share only when the filing says nothing
/// more, so unlike every other title its meaning depends on having been read to its end.
/// </summary>
public static class BareCommonTitle
{
    /// <summary>
    /// The first extraction version that reads a cover title to its end. Keep this threshold fixed as the
    /// extractor advances: version 24 could still store just "Common" from "Common Units".
    /// </summary>
    public const int ReadInFullVersion = 25;

    /// <summary>
    /// True when the whole title is that word, in any case. "Class A Common" or "Common (…)" leaves open what
    /// the listed security is.
    /// </summary>
    public static bool Is(string securityTitle) =>
        securityTitle != null
        && securityTitle.Trim().Equals("Common", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The stored rows with this title whose own filing was read in full. Each row proves the title of its own
    /// issuer and symbol only. A skipped extraction can advance the version without reading the cover,
    /// and an older captured copy can still hold a different ending.
    /// </summary>
    public static IQueryable<IssuerSecurityRegistration> ReadInFull(
        IQueryable<IssuerSecurityRegistration> registrations,
        IQueryable<Document> documents
    ) =>
        registrations.Where(row =>
            row.Title.Trim().ToLower() == "common"
            && row.AccessionNumber != null
            && row.FullTitleDocumentId != null
            && documents.Any(document =>
                document.Id == row.FullTitleDocumentId
                && document.AccessionNumber != null
                && document.AccessionNumber == row.AccessionNumber
                && document.EquityIssuerId == row.EquityIssuerId
                && document.XbrlFactsVersion >= ReadInFullVersion
            )
            && !documents.Any(document =>
                document.AccessionNumber != null
                && document.AccessionNumber == row.AccessionNumber
                && document.EquityIssuerId == row.EquityIssuerId
                && document.XbrlStatus == XbrlCaptureStatus.Captured
                && document.XbrlFactsVersion < ReadInFullVersion
            )
        );
}
