using Equibles.Prices.Data.Models;

namespace Equibles.Prices.Data.Prices;

/// <summary>
/// Compares prices on one exchange's local dates. A dated decision is true for a session
/// (including a special session), false for a confirmed closure, and null outside coverage.
/// The regular week alone can rule out a missing weekday, never declare it a holiday.
/// </summary>
public sealed class VenueSessionCalendar(
    Func<DateOnly, bool> regular,
    Func<DateOnly, bool?> stated = null
)
{
    private bool Trades(DateOnly date) => stated?.Invoke(date) ?? regular(date);

    // Search only as far as the caller read the calendar and checked for splits.
    public DateOnly? Next(DateOnly date, DateOnly through)
    {
        if (!Trades(date))
            return null;
        while (date < through)
        {
            date = date.AddDays(1);
            if (Trades(date))
                return date;
        }
        return null;
    }

    /// <summary>
    /// The basis for a one-session change. The caller supplies the previous traded close and
    /// every intervening row of the same listing, all in its original quotation unit.
    /// </summary>
    public decimal? Basis(
        DateOnly previous,
        decimal close,
        DateOnly latest,
        IEnumerable<EquityDailyStockPrice> between,
        DateOnly? splitBoundary = null
    )
    {
        if (
            close <= 0
            || previous >= latest
            || previous < splitBoundary
            || Next(previous, latest) != latest
        )
            return null;

        // A carried price on a confirmed closure is harmless. A different price or even a
        // non-flat candle with the same close contradicts that interpretation.
        foreach (var row in between)
        {
            if (
                row.Date <= previous
                || row.Date >= latest
                || stated?.Invoke(row.Date) != false
                || row.Volume != 0
                || row.Open != close
                || row.High != close
                || row.Low != close
                || row.Close != close
            )
                return null;
        }
        return close;
    }
}
