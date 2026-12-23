using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// The registered title that is the one word "Common". It names a share only when the filing says nothing
/// more, so unlike every other title its meaning depends on having been read to its end.
/// </summary>
public static class BareCommonTitle
{
    /// <summary>
    /// The extraction version from which a cover title is read to its end. A row an earlier version stored may
    /// hold only the first part of a longer title.
    /// </summary>
    public const int ReadInFullVersion = 21;

    /// <summary>
    /// True when the whole title is that word, in any case. "Class A Common" or "Common (…)" leaves open what
    /// the listed security is.
    /// </summary>
    public static bool Is(string securityTitle) =>
        securityTitle != null
        && securityTitle.Trim().Equals("Common", StringComparison.OrdinalIgnoreCase);

    /// <summary>The stored cover rows with this title whose own filing was read in full.</summary>
    public static IQueryable<IssuerSecurityRegistration> ReadInFull(
        IQueryable<IssuerSecurityRegistration> registrations,
        IQueryable<Document> documents
    ) =>
        registrations.Where(row =>
            row.Title.Trim().ToLower() == "common"
            && row.AccessionNumber != null
            && documents.Any(document =>
                document.AccessionNumber != null
                && document.AccessionNumber == row.AccessionNumber
                && document.EquityIssuerId == row.EquityIssuerId
                && document.XbrlFactsVersion >= ReadInFullVersion
            )
        );
}
