using System.Collections.Immutable;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>One factor for arithmetic, all its dated definitions for attribution and audit.</summary>
internal sealed record ComparativeSplitEvent(
    StockSplit Factor,
    ImmutableArray<SplitBasisRow> Rows,
    bool Ambiguous,
    bool MovesBoth
)
{
    public DateOnly Start => Rows[0].EffectiveDate;
    public DateOnly End => Rows[^1].EffectiveDate;

    public static List<ComparativeSplitEvent> Group(
        IEnumerable<StockSplit> history,
        Guid listing,
        FactSplitKind kind
    )
    {
        var events = new List<ComparativeSplitEvent>();
        foreach (var group in SplitEvents.Group(history))
        {
            var scoped = FactSplitScope.ForListing(kind, group, listing);
            var otherKind =
                kind == FactSplitKind.PerShare
                    ? FactSplitKind.StatedShareCount
                    : FactSplitKind.PerShare;
            var other = FactSplitScope.ForListing(otherKind, group, listing);
            var selected = scoped.ToHashSet();
            // The scope adopts a single confirmed sibling for arithmetic. Retain all the
            // confirming rows so an amendment to any one of them changes the evidence.
            var relevant = group
                .Where(row =>
                    selected.Contains(row)
                    || row.ShareCountEvidence == StockSplitShareCountEvidence.Confirmed
                    || row.EquityListingId == null
                        && row.ShareCountEvidence == null
                        && !FactSplitScope.Refutes(kind, row)
                )
                .ToList();
            if (relevant.Count == 0)
                continue;
            var factor = scoped.FirstOrDefault() ?? relevant[0];
            var ambiguous =
                scoped.Count == 0
                || relevant.Any(row =>
                    row.EquityListingId == null && row.ShareCountEvidence == null
                    || !SameRatio(row, factor)
                );
            var both = other.Count != 0 && other.All(row => SameRatio(row, factor));
            var item = new ComparativeSplitEvent(
                factor,
                [.. relevant.Select(SplitBasisRow.Of)],
                ambiguous,
                both
            );
            if (events.Count > 0 && SameEvent(events[^1].Rows[^1], item.Rows[0]))
            {
                var previous = events[^1];
                events[^1] = previous with
                {
                    Rows = previous.Rows.AddRange(item.Rows),
                    Ambiguous =
                        previous.Ambiguous
                        || item.Ambiguous
                        || !SameRatio(previous.Factor, item.Factor),
                    MovesBoth = previous.MovesBoth && item.MovesBoth,
                };
            }
            else
                events.Add(item);
        }
        return events;
    }

    private static bool SameEvent(SplitBasisRow a, SplitBasisRow b)
    {
        try
        {
            return SplitEvents.IsSameRatio(a.Numerator, a.Denominator, b.Numerator, b.Denominator)
                && SplitEvents.IsSameEvent(
                    a.EffectiveDate,
                    a.Source,
                    b.EffectiveDate,
                    b.Source,
                    a.Numerator,
                    a.Denominator
                );
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static bool SameRatio(StockSplit a, StockSplit b)
    {
        try
        {
            return SplitEvents.Ratio(a) is > 0 and not 1
                && SplitEvents.Ratio(b) is > 0 and not 1
                && SplitEvents.IsSameRatio(a.Numerator, a.Denominator, b.Numerator, b.Denominator);
        }
        catch (OverflowException)
        {
            return false;
        }
    }
}
