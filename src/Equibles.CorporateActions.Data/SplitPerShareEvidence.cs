using Equibles.CorporateActions.Data.Models;

namespace Equibles.CorporateActions.Data;

/// <summary>
/// Judges captured split ratios against the issuer's own comparatives: a filing after a split
/// restates earlier periods' per-share figures by its ratio (ASC 260, IAS 33), so a period filed on
/// both sides of the event shows whether the event changed the unit those figures are stated in.
/// </summary>
public static class SplitPerShareEvidence
{
    /// <summary>One period can be restated or left alone for another reason; two agreeing ones cannot be chance.</summary>
    public const int MinimumPeriods = 2;

    // Weighted averages are recomputed when a filer restates, so a restated figure lands near the ratio,
    // not on it. A ratio close to 1 gets less room, or an unrelated restatement would pass for the split.
    private const double RestatementTolerance = 0.15;
    private const double RestatementShareOfShift = 0.25;

    // Per-share figures are printed to the cent at least, and one or two printed units are too coarse
    // to prove that nothing moved: -0.01 stays -0.01 through a doubling.
    private const int MinimumPrintedDecimals = 2;
    private const int MinimumPrintedUnits = 3;

    // Buybacks do not shrink a count this far, so a fall towards such a ratio is the reverse split. A
    // rise proves nothing: an offering or a merger brings one too.
    private const double ReverseSplitFactor = 1.5;

    private enum Testimony
    {
        Silent,
        Moved,
        Unmoved,
    }

    private readonly record struct Straddle(
        DateOnly PeriodStart,
        DateOnly PeriodEnd,
        PerShareComparative Before,
        List<PerShareComparative> After
    );

    /// <summary>
    /// Returns one verdict per row, for the issuer's complete split history. The cover-page
    /// <paramref name="counts"/> decide nothing here: they only withhold "unmoved" from a reverse split
    /// that did shrink the count, because some issuers file their old comparatives unrestated.
    /// </summary>
    public static List<SplitPerShareVerdict> Evaluate(
        IReadOnlyCollection<StockSplit> splits,
        IReadOnlyCollection<PerShareComparative> comparatives,
        IReadOnlyCollection<ShareCountObservation> counts
    )
    {
        var events = SplitEvents.Group(splits);
        var lines = comparatives
            .Where(figure => figure.Value != 0m)
            .GroupBy(figure =>
                (
                    figure.ConceptId,
                    figure.Unit,
                    figure.ShareClass,
                    figure.PeriodStart,
                    figure.PeriodEnd
                )
            )
            .Select(line => line.OrderBy(figure => figure.FiledDate).ToList())
            .Where(line => line[0].FiledDate < line[^1].FiledDate)
            .ToList();
        var newestPeriodByFiling = comparatives
            .GroupBy(figure => figure.AccessionNumber ?? "")
            .ToDictionary(filing => filing.Key, filing => filing.Max(figure => figure.PeriodEnd));
        return events
            .SelectMany(
                (rows, index) =>
                    Judge(
                        rows,
                        events,
                        counts,
                        index == 0 ? DateOnly.MinValue : events[index - 1][^1].EffectiveDate,
                        index == events.Count - 1
                            ? DateOnly.MaxValue
                            : events[index + 1][0].EffectiveDate,
                        lines,
                        newestPeriodByFiling
                    )
            )
            .ToList();
    }

    private static IEnumerable<SplitPerShareVerdict> Judge(
        List<StockSplit> rows,
        List<List<StockSplit>> events,
        IReadOnlyCollection<ShareCountObservation> counts,
        DateOnly previousEvent,
        DateOnly nextEvent,
        List<List<PerShareComparative>> lines,
        Dictionary<string, DateOnly> newestPeriodByFiling
    )
    {
        var start = rows[0].EffectiveDate;
        var end = rows[^1].EffectiveDate;
        // Filings of another event's day or beyond it carry that event too, so they witness neither.
        var clear = lines
            .Select(line =>
                line.Where(figure =>
                        figure.FiledDate > previousEvent && figure.FiledDate < nextEvent
                    )
                    .ToList()
            )
            .ToList();
        var witnesses = clear
            .Select(line => StraddleOf(line, start, end))
            .OfType<Straddle>()
            .ToList();
        var restatedEarly = clear.SelectMany(line => EarlyRefilings(line, start)).ToList();
        var spans = lines
            .Select(line => SpanOf(line, start, end, rows, events))
            .OfType<Span>()
            .ToList();
        var countRatio = CountRatio(counts, start, end);

        // Statements of periods that ended before the event may still be on the old basis however
        // late they are filed; statements of a later period cannot be.
        bool StatesPeriodAfterTheEvent(PerShareComparative figure) =>
            newestPeriodByFiling[figure.AccessionNumber ?? ""] >= end;

        foreach (var row in rows)
        {
            if (SplitEvents.Ratio(row) is not { } ratio || SplitEvents.IsSameBasis(ratio, 1m))
            {
                yield return new SplitPerShareVerdict(row, null, null);
                continue;
            }

            var moved = new Dictionary<(DateOnly, DateOnly), DateOnly>();
            var unmoved = new Dictionary<(DateOnly, DateOnly), DateOnly>();
            foreach (var witness in witnesses)
            {
                var period = (witness.PeriodStart, witness.PeriodEnd);
                var restated = witness
                    .After.Where(figure =>
                        Compare(witness.Before.Value, figure.Value, ratio) == Testimony.Moved
                    )
                    .Select(figure => (DateOnly?)figure.FiledDate)
                    .FirstOrDefault();
                if (restated is { } restatedOn)
                {
                    Keep(moved, period, restatedOn);
                    continue;
                }
                var first = witness
                    .After.Where(StatesPeriodAfterTheEvent)
                    .Select(figure => (PerShareComparative?)figure)
                    .FirstOrDefault();
                if (
                    first is { } figure
                    && Compare(witness.Before.Value, figure.Value, ratio) == Testimony.Unmoved
                )
                    Keep(unmoved, period, figure.FiledDate);
            }
            foreach (var (before, after) in restatedEarly)
                if (Compare(before.Value, after.Value, ratio) == Testimony.Moved)
                    Keep(moved, (after.PeriodStart, after.PeriodEnd), after.FiledDate);

            yield return moved.Count >= MinimumPeriods && unmoved.Count == 0
                ? new SplitPerShareVerdict(
                    row,
                    StockSplitPerShareEvidence.Moved,
                    moved.Values.Max()
                )
            : unmoved.Count >= MinimumPeriods
            && moved.Count == 0
            && !spans.Exists(span => span.Restates(ratio))
            && !ShrankTheCount(ratio, countRatio)
                ? new SplitPerShareVerdict(
                    row,
                    StockSplitPerShareEvidence.Unmoved,
                    unmoved.Values.Max()
                )
            : new SplitPerShareVerdict(row, null, null);
        }
    }

    private static void Keep(
        Dictionary<(DateOnly, DateOnly), DateOnly> periods,
        (DateOnly, DateOnly) period,
        DateOnly filed
    )
    {
        if (!periods.TryGetValue(period, out var known) || filed > known)
            periods[period] = filed;
    }

    // The last figure filed before the event beside those filed after it, or null when the line does
    // not cross the event or its last filing day before the event states two values.
    private static Straddle? StraddleOf(
        List<PerShareComparative> line,
        DateOnly start,
        DateOnly end
    )
    {
        var earlier = line.Where(figure => figure.FiledDate < start).ToList();
        var after = line.Where(figure => figure.FiledDate > end).ToList();
        if (earlier.Count == 0 || after.Count == 0)
            return null;
        var before = earlier[^1];
        if (
            earlier.Any(figure =>
                figure.FiledDate == before.FiledDate && figure.Value != before.Value
            )
        )
            return null;
        return new Straddle(before.PeriodStart, before.PeriodEnd, before, after);
    }

    // A line filed before the event and again after it with other events between. It cannot say alone
    // that this event moved, but a figure restated by every ratio together, and not by the others
    // without this one, denies that it did not: 1:3 then 1:7 restated by 21.
    private readonly record struct Span(decimal Before, decimal After, decimal OtherRatios)
    {
        public bool Restates(decimal ratio) =>
            Compare(Before, After, OtherRatios * ratio) == Testimony.Moved
            && Compare(Before, After, OtherRatios) != Testimony.Moved;
    }

    private static Span? SpanOf(
        List<PerShareComparative> line,
        DateOnly start,
        DateOnly end,
        List<StockSplit> rows,
        List<List<StockSplit>> events
    )
    {
        var earlier = line.FindLastIndex(figure => figure.FiledDate < start);
        var later = line.FindIndex(figure => figure.FiledDate > end);
        if (earlier < 0 || later < 0)
            return null;
        var before = line[earlier];
        var after = line[later];
        var others = events
            .Where(other =>
                other != rows
                && other[^1].EffectiveDate >= before.FiledDate
                && other[0].EffectiveDate <= after.FiledDate
            )
            .ToList();
        if (others.Count == 0)
            return null;
        var product = 1m;
        foreach (var other in others)
        {
            // A filing among an event's own days, or an event of no known ratio, leaves the product open.
            if (
                other[0].EffectiveDate <= before.FiledDate
                || other[^1].EffectiveDate >= after.FiledDate
                || other.Select(SplitEvents.Ratio).OfType<decimal>().ToList()
                    is not { Count: > 0 } ratios
                || ratios.Exists(ratio => !SplitEvents.IsSameBasis(ratio, ratios[0]))
            )
                return null;
            product *= ratios[0];
        }
        return new Span(before.Value, after.Value, product);
    }

    // The issuer's count after the event over the one before it, or null without both. The earlier one
    // must be filed before the event too: a cover page can state the new count early.
    private static double? CountRatio(
        IReadOnlyCollection<ShareCountObservation> counts,
        DateOnly start,
        DateOnly end
    )
    {
        var before = counts
            .Where(count => count.AsOf < start && count.FiledDate < start && count.Shares > 0m)
            .OrderByDescending(count => count.AsOf)
            .ThenByDescending(count => count.FiledDate)
            .Select(count => (double?)count.Shares)
            .FirstOrDefault();
        var after = counts
            .Where(count => count.AsOf >= end && count.Shares > 0m)
            .OrderBy(count => count.AsOf)
            .ThenByDescending(count => count.FiledDate)
            .Select(count => (double?)count.Shares)
            .FirstOrDefault();
        return after / before;
    }

    // More than half of the way to the ratio: new shares are often issued around a reverse split.
    private static bool ShrankTheCount(decimal ratio, double? countRatio) =>
        countRatio is { } observed
        && (double)ratio <= 1 / ReverseSplitFactor
        && Math.Log(observed) <= Math.Log((double)ratio) / 2;

    // Consecutive filings of one line whose later one came just before the stored date: a source can
    // date a split some weeks late, and the filing in between already restates.
    private static IEnumerable<(
        PerShareComparative Before,
        PerShareComparative After
    )> EarlyRefilings(List<PerShareComparative> line, DateOnly start) =>
        line.Zip(line.Skip(1))
            .Where(pair =>
                pair.First.FiledDate < pair.Second.FiledDate
                && pair.Second.FiledDate < start
                && start.DayNumber - pair.Second.FiledDate.DayNumber
                    <= SplitEvents.CrossSourceSameEventWindowDays
            );

    private static Testimony Compare(decimal before, decimal after, decimal ratio)
    {
        var beforeUnit = PrintedUnit(before);
        var afterUnit = PrintedUnit(after);
        var unmoved = Math.Abs(after - before) <= Math.Max(beforeUnit, afterUnit) / 2m;
        var moved = IsRestatedBy(
            (double)before,
            (double)after,
            (double)ratio,
            (double)beforeUnit,
            (double)afterUnit
        );
        if (unmoved == moved)
            return Testimony.Silent;
        if (moved)
            return Testimony.Moved;
        return
            Math.Abs(before) >= MinimumPrintedUnits * beforeUnit
            && Math.Abs(after) >= MinimumPrintedUnits * afterUnit
            ? Testimony.Unmoved
            : Testimony.Silent;
    }

    // In doubles: a corrupt figure over a tiny ratio would overflow a decimal.
    private static bool IsRestatedBy(
        double before,
        double after,
        double ratio,
        double beforeUnit,
        double afterUnit
    )
    {
        var restated = before / ratio;
        if (Math.Abs(after - restated) <= (beforeUnit / ratio + afterUnit) / 2)
            return true;
        if (Math.Sign(after) != Math.Sign(before))
            return false;
        var tolerance = Math.Min(
            RestatementTolerance,
            Math.Abs(Math.Log(ratio)) * RestatementShareOfShift
        );
        return Math.Abs(Math.Log(after / restated)) <= tolerance;
    }

    private static decimal PrintedUnit(decimal value) =>
        new(1, 0, 0, false, (byte)Math.Max((int)value.Scale, MinimumPrintedDecimals));
}
