using Equibles.CorporateActions.Data;

namespace Equibles.Prices.Data.Prices;

// The write guards every daily-bar writer applies to the shared price store, so a second source
// cannot store a bar the daily price feed would have refused or reconcile one on a different basis.
public static class DailyBarGuards
{
    // numeric(18,4) ceiling of the stored price columns.
    public const decimal MaxPriceValue = 99_999_999_999_999.9999m;

    // One last-digit tick of absolute headroom on top of the relative tolerance. Both closes are
    // rounded to 4 decimals at ingest, so a genuine minor revision of a sub-cent close moves it by
    // a full 0.0001, more than 1% of the price, and a purely relative tolerance would freeze the
    // resettle out of the OTC tail. One tick stays orders of magnitude below any split ratio.
    public const decimal SameBasisCloseTickHeadroom = 0.0001m;

    // The furthest a published close may lie outside the day's traded range, as a share of that close.
    // Of 4,508 recorded bars with a close or an open outside the range, it admits 3,872. The exchange's own close was
    // read for 625 of those: 623 equal it and two are a cent off. Beyond it 36 of 37 were still the exchange's close
    // and one was a bad print, so a wider limit needs other evidence than the bar itself. This constant is that limit's
    // only home.
    public const decimal MaxPublishedCloseExcess = 0.01m;

    // The furthest a stated open may lie outside the day's traded range, as a share of the close, for the rest of the
    // bar to be kept with the open withheld. Separate from MaxPublishedCloseExcess, as the two rest on different
    // evidence. It is judged once, on the figures as served: after rounding or a restatement the same bar could land on
    // the other side, and the stored bar no longer holds the open.
    public const decimal MaxWithheldOpenExcess = 0.01m;

    // A candle built from trades: every price is positive and the high and low bracket the open and close.
    // Anything else is impossible, as the close is itself one of the trades.
    public static bool IsValidOhlc(decimal open, decimal high, decimal low, decimal close) =>
        open > 0
        && high > 0
        && low > 0
        && close > 0
        && high >= open
        && high >= close
        && low <= open
        && low <= close
        && high >= low;

    // A candle whose close is the one the exchange published. A closing auction, a closing quote or a
    // reference price is not always a trade of the day, so that close alone may lie outside the range, by at
    // most MaxPublishedCloseExcess. The bar is kept as stated: the high and low stay the traded extremes and the
    // close is never moved to them. An open outside the range is still refused, as a carried quote is no opening trade.
    public static bool IsValidPublishedOhlc(
        decimal open,
        decimal high,
        decimal low,
        decimal close
    ) =>
        close > 0
        && IsValidOhlc(open, high, low, open)
        && Math.Max(close - high, low - close) <= close * MaxPublishedCloseExcess;

    // IsValidCandle with the close read as IsValidPublishedOhlc reads it.
    public static bool IsValidPublishedCandle(
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        long volume
    ) => IsValidPublishedOhlc(open, high, low, close) && FitsStore(open, high, low, close, volume);

    // A traded bar whose only fault is an open just outside the day's range: it may be stored without that open. The
    // close has to lie inside the range, so an open and a close both outside it are never excused together.
    public static bool IsValidWithheldOpenCandidate(
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        long volume
    ) =>
        open > 0
        && IsValidStoredWithheldOpenBar(high, low, close, volume)
        && (open > high || open < low)
        && FitsStore(open, high, low, close, volume)
        && Math.Max(low - open, open - high) <= close * MaxWithheldOpenExcess;

    // What a bar stored without its open still has to satisfy: a traded session whose close lies inside its range.
    public static bool IsValidStoredWithheldOpenBar(
        decimal high,
        decimal low,
        decimal close,
        long volume
    ) =>
        high > 0
        && low > 0
        && close > 0
        && low <= close
        && close <= high
        && volume > 0
        && !ExceedsPriceRange(high)
        && !ExceedsPriceRange(low)
        && !ExceedsPriceRange(close);

    // A full candle also has to fit the stored precision and carry a non-negative volume.
    public static bool IsValidCandle(
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        long volume
    ) => IsValidOhlc(open, high, low, close) && FitsStore(open, high, low, close, volume);

    private static bool FitsStore(
        decimal open,
        decimal high,
        decimal low,
        decimal close,
        long volume
    ) =>
        volume >= 0
        && !ExceedsPriceRange(open)
        && !ExceedsPriceRange(high)
        && !ExceedsPriceRange(low)
        && !ExceedsPriceRange(close);

    public static bool ExceedsPriceRange(decimal price) => Math.Abs(price) > MaxPriceValue;

    // A split moves price and volume by the same ratio in opposite directions, so two records of
    // one session are on the same basis only when their closes agree within a minor revision; the
    // guard is direction-agnostic because the store and the feed disagree in both orderings.
    public static bool IsSameSplitBasis(decimal storedClose, decimal fetchedClose)
    {
        // Nothing to compare against, so the basis is unproven rather than matching, and a zero
        // stored close would collapse the relative tolerance to exact equality.
        if (storedClose <= 0m || fetchedClose <= 0m)
            return false;

        return Math.Abs(fetchedClose - storedClose)
            <= storedClose * SplitEvents.SameBasisTolerance + SameBasisCloseTickHeadroom;
    }

    // Settled volume only ever accrues, so a fetched figure below the stored one is a degraded
    // response (a partial re-serve, a venue dropping out), never a correction.
    public static bool IsVolumeUpgrade(long stored, long fetched) => fetched > stored;

    // A daily chart includes the current, still-open session as a live candle whose figures keep
    // changing until the close, so only bars strictly before the current UTC date are settled.
    public static bool IsSettledDailyBar(DateOnly barDate, DateOnly today) => barDate < today;
}
