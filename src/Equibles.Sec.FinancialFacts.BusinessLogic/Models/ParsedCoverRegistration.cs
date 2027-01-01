using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>
/// One 12(b) registration the cover page tags, with the context it was tagged in. Apart from
/// <see cref="ParsedSecurityListing"/>, which also recovers rows printed without tags, it holds only what the tags
/// themselves state.
/// </summary>
public class ParsedCoverRegistration
{
    public ParsedCoverContext Context { get; init; }

    public string Title { get; init; }
    public string TradingSymbol { get; init; }
    public string ExchangeName { get; init; }

    /// <summary>The fields that are no proof; the row keeps the first text of each.</summary>
    public CoverFieldConflict Conflicts { get; init; }
}
