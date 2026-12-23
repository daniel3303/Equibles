using Equibles.Integrations.DelayedTrades;

namespace Equibles.DelayedTrades.BusinessLogic.RetiredLines;

// The adjusted closes of a retired line's history, read from the venue's own figures. The venue states each session's
// change against its reference price, the previous close it restates on an ex-dividend, split or rights day, so a
// session whose reference price (close / (1 + change / 100)) differs from the previous session's close beyond the
// venue's rounding marks an adjustment event, and every earlier close is scaled by reference / previous close. The
// newest session keeps its close: the series ends on the basis of the line's last session. Sessions without trades
// stay in the chain, carrying the close the venue states for them, and are never bars themselves.
public static class RetiredLineAdjustment
{
    // The venue's reference price strayed from the previous close by up to 0.11% on sessions without any event (a
    // close fixed in an auction against a stated reference), while a cash dividend or a split steps it by far more; a
    // smaller step is read as that rounding, so a dividend under a quarter of a percent is not adjusted for.
    public const decimal Tolerance = 0.0025m;

    // The adjusted close of every session with a positive close, by date, and the dates of the adjustment events.
    public static (Dictionary<DateOnly, decimal> AdjustedCloses, List<DateOnly> Events) Read(
        IReadOnlyList<InstrumentSessionRow> rows
    )
    {
        var adjusted = new Dictionary<DateOnly, decimal>(rows.Count);
        var events = new List<DateOnly>();
        var factor = 1m;
        for (var index = rows.Count - 1; index >= 0; index--)
        {
            var row = rows[index];
            if (row.Result.Close > 0)
                adjusted[row.SessionDate] = Math.Round(
                    row.Result.Close * factor,
                    4,
                    MidpointRounding.AwayFromZero
                );
            if (index == 0 || Step(rows[index - 1].Result.Close, row.Result) is not { } step)
                continue;
            factor *= step;
            events.Add(row.SessionDate);
        }
        events.Reverse();
        return (adjusted, events);
    }

    // The factor the session's reference price applies to the closes before it, or null when it states none.
    private static decimal? Step(decimal previousClose, SessionResultRow session)
    {
        if (previousClose <= 0 || session.ReferencePrice is not { } reference || reference <= 0)
            return null;
        var ratio = reference / previousClose;
        return Math.Abs(ratio - 1m) > Tolerance ? ratio : null;
    }
}
