using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// One row of a filing's cover-page 12(b) registration table, as parsed from the
/// inline-XBRL envelope: the security's title with the trading symbol and
/// exchange filed in the same XBRL context. Symbol and exchange are null when
/// the filer omitted them from the title's context.
/// </summary>
public class ParsedSecurityListing
{
    public string Title { get; set; }
    public string TradingSymbol { get; set; }
    public string ExchangeName { get; set; }

    /// <summary>
    /// The CIK the row's context names as its entity, or null when the context is missing, repeated
    /// or not under the SEC scheme. A combined filing names the filer CIK on every context.
    /// </summary>
    public string FilerCik { get; set; }

    /// <summary>
    /// True when the row's context carries a <c>dei:LegalEntityAxis</c> member.
    /// </summary>
    public bool IsCoRegistrantRow { get; set; }

    /// <summary>
    /// The CIK the cover itself names as the row's registrant, or null when it leaves the row open.
    /// A combined cover names the filer CIK on every context, so a row there is named only through
    /// a legal-entity member the cover states a CIK for.
    /// </summary>
    public string RegistrantCik { get; set; }

    /// <summary>
    /// True when the row carries the member of the cover's only co-registrant and the cover states
    /// no CIK for it: the row belongs to the registrant other than <see cref="FilerCik"/>.
    /// </summary>
    public bool IsSoleCoRegistrantRow { get; set; }

    /// <summary>The context the row was tagged in, with the class and registrant it proves.</summary>
    public ParsedCoverContext Context { get; set; }

    /// <summary>The fields the row's context states with different values; the row keeps the first of each.</summary>
    public CoverFieldConflict Conflicts { get; set; }
}
