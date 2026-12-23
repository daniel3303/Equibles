using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>
/// Which captured events move a fact. The issuer's own filings decide: an event is dropped only when
/// one witness (its share counts, its restated per-share figures) says it left the basis alone and
/// none shows it moved.
/// </summary>
internal static class FactSplitScope
{
    /// <summary>Whether the issuer's filings show the event left this kind of figure alone.</summary>
    public static bool Refutes(FactSplitKind kind, StockSplit split)
    {
        if (split.ShareCountEvidence == StockSplitShareCountEvidence.Confirmed)
            return false;
        if (split.PerShareEvidence == StockSplitPerShareEvidence.Unmoved)
            return true;
        // Restated per-share figures prove their own unit moved, whatever the counts say: an issuer
        // reporting per receipt restates them for a ratio change that leaves its share count alone.
        return split.ShareCountEvidence == StockSplitShareCountEvidence.Contradicted
            && !(
                kind == FactSplitKind.PerShare
                && split.PerShareEvidence == StockSplitPerShareEvidence.Moved
            );
    }

    public static List<StockSplit> ForListing(
        FactSplitKind kind,
        IEnumerable<StockSplit> splits,
        Guid listingId
    ) => ShareCountSplitScope.ForListing(splits, listingId, split => Refutes(kind, split));

    public static bool HasUnresolvedBasis(
        FactSplitKind kind,
        IEnumerable<StockSplit> splits,
        Guid listingId,
        DateOnly asOf
    ) =>
        ShareCountSplitScope.HasUnresolvedBasis(
            splits,
            listingId,
            asOf,
            split => Refutes(kind, split)
        );
}
