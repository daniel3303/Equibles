using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>
/// Which captured events move a fact. The issuer's own filings decide: an event is dropped only when
/// one witness (its share counts, its restated per-share figures, its report on the event) says it left
/// the basis alone and none shows it moved.
/// </summary>
internal static class FactSplitScope
{
    /// <summary>Whether the issuer's filings show the event left this kind of figure alone.</summary>
    public static bool Refutes(FactSplitKind kind, StockSplit split)
    {
        if (split.ShareCountEvidence == StockSplitShareCountEvidence.Confirmed)
            return false;
        if (
            split.PerShareEvidence == StockSplitPerShareEvidence.Unmoved
            && (kind != FactSplitKind.ObservedShareCount || IsBeyondCapitalReturn(split))
        )
            return true;
        // Restated per-share figures prove their own unit moved, whatever the counts say: an issuer
        // reporting per receipt restates them for a ratio change that leaves its share count alone.
        if (split.ShareCountEvidence == StockSplitShareCountEvidence.Contradicted)
            return kind != FactSplitKind.PerShare
                || split.PerShareEvidence != StockSplitPerShareEvidence.Moved;
        // Last, because it rests on the issuer's words: a ratio change of the receipts touches neither the
        // earnings nor the count of the shares below them.
        return split.DepositaryRatioOnly == true
            && split.PerShareEvidence != StockSplitPerShareEvidence.Moved
            && (kind != FactSplitKind.ObservedShareCount || IsBeyondCapitalReturn(split));
    }

    // A consolidation that comes with a cash return leaves earlier earnings per share unrestated and
    // still cancels shares (IAS 33.29: Thomson Reuters' 0.964 of 2023 took 476 to 453 million), so
    // unmoved earnings prove an unmoved literal count only at a ratio no such return reaches.
    private const decimal CapitalReturnFactor = 1.5m;

    private static bool IsBeyondCapitalReturn(StockSplit split) =>
        SplitEvents.Ratio(split) is { } ratio
        && (ratio >= CapitalReturnFactor || ratio <= 1m / CapitalReturnFactor);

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
