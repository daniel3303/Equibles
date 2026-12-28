using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Models;

/// <summary>One <c>dei:EntityCommonStockSharesOutstanding</c> the cover page tags, with the context it was tagged in.</summary>
public class ParsedCoverShareCount
{
    public ParsedCoverContext Context { get; init; }

    /// <summary>Null when the count is tagged but states no readable number, such as a co-registrant's "None".</summary>
    public decimal? Value { get; init; }

    /// <summary>"shares" when the unit is proven to be shares; null otherwise, and then no value is kept.</summary>
    public string Unit { get; init; }
    public int? Decimals { get; init; }

    /// <summary><see cref="CoverFieldConflict.ShareCount"/> on every value of a statement made twice with different values, and on one
    /// whose number, unit, scale or format is not valid.</summary>
    public CoverFieldConflict Conflicts { get; init; }
}
