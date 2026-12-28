using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>One <c>dei:EntityCommonStockSharesOutstanding</c> the cover page tags, with the context it was tagged in.</summary>
public class ParsedCoverShareCount
{
    public ParsedCoverContext Context { get; init; }

    /// <summary>Null when the count is tagged but states no readable number, such as a co-registrant's "None".</summary>
    public decimal? Value { get; init; }
    public string Unit { get; init; }
    public int? Decimals { get; init; }

    /// <summary><see cref="CoverFieldConflict.ShareCount"/> on every value of a context that states several.</summary>
    public CoverFieldConflict Conflicts { get; init; }
}
