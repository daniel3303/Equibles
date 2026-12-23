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

    /// <summary>Returns one verdict per row, for the issuer's complete split history.</summary>
    public static List<SplitPerShareVerdict> Evaluate(
        IReadOnlyCollection<StockSplit> splits,
        IReadOnlyCollection<PerShareComparative> comparatives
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
            : unmoved.Count >= MinimumPeriods && moved.Count == 0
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
