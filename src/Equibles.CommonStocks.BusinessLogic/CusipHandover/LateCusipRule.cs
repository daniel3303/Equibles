using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// Tests whether the positions filers still report under a number after its change are the issuer's
/// shares. Late rows that agree with each other on a price that is not the issuer's are another
/// company's, as when a parent keeps the number after a spin-off. A count of late filers proves
/// nothing, so it decides nothing.
/// </summary>
public sealed class LateCusipRule
{
    /// <summary>Raise it with any change that can give another figure.</summary>
    public const int Version = 1;

    // Of the live price.
    private const decimal FitMargin = 0.10m;

    // Between rows with one price, and between a row and the price it repeats.
    private const decimal SamePriceMargin = 0.02m;

    // The band of QuarterAveragePriceCalculator.MaximumFiledPriceRatio, which this project cannot
    // reference: a filed price and a reference further apart are on different share bases.
    private const decimal SameBasisRatio = 1.25m;

    // Filers without a late row, so a filer that misreports cannot set the price it is tested against.
    private const int LivePriceNeeds = 3;

    // At the first quarter-end filers that cannot price the dead number repeat its last price together.
    private const int FirstQuarterNeeds = 3;
    private const int LaterQuarterNeeds = 2;
    private const int GroupOneIn = 3;
    private const int CleanNeeds = 2;

    // A smaller count can repeat by chance.
    private const int RepeatedCountNeeds = 100;

    // A filer can state thousands where the date asks for dollars, and the other way round.
    private static readonly decimal[] Units = [1m, 1000m, 0.001m];

    private readonly LateCusipCandidate _candidate;
    private readonly LateCusipBook _book;
    private readonly List<LateCusipSplitEvent> _events;
    private readonly DateOnly _splitsAfter;
    private readonly DateOnly _firstQuarter;
    private readonly Dictionary<DateOnly, MainPrices> _mainPrices = [];

    /// <param name="book">
    /// The candidate number at every quarter-end, and each number of its chain at the late ones.
    /// </param>
    /// <param name="events">The splits of the candidate's share series, one for each event.</param>
    public LateCusipRule(
        LateCusipCandidate candidate,
        LateCusipBook book,
        IEnumerable<LateCusipSplitEvent> events
    )
    {
        _candidate = candidate;
        _book = book;
        _events = events.OrderBy(split => split.EffectiveDate).ToList();
        _splitsAfter = Earlier(candidate.LastSettledOn, candidate.QuarterBefore);
        // The next number can start after the first quarter-end that follows the last settled day.
        var following = QuarterEndAfter(QuarterEndBefore(candidate.LastSettledOn.AddDays(1)));
        _firstQuarter = candidate.QuarterAfter > following ? candidate.QuarterAfter : following;
    }

    /// <summary>
    /// The figures of each quarter-end after the last settled day at which a filer reports the number,
    /// oldest first.
    /// </summary>
    /// <param name="stopBefore">
    /// The first quarter-end whose filings are not all read; it and every later one are left out, because
    /// what it finds can change whether they are held.
    /// </param>
    public IReadOnlyList<LateCusipFigures> Judge(DateOnly? stopBefore = null)
    {
        var rows = _book
            .Quarters(_candidate.Cusip)
            .Where(quarter => quarter > _candidate.LastSettledOn)
            .TakeWhile(quarter => stopBefore == null || quarter < stopBefore)
            .Select(JudgeQuarter)
            .ToList();
        var main = Held(rows.Select(row => row.Main).ToList());
        var nearest = Held(rows.Select(row => row.Nearest).ToList());
        return rows.Select(
                (row, index) =>
                    row with
                    {
                        Main = row.Main with { IsHeld = main[index] },
                        Nearest = row.Nearest with { IsHeld = nearest[index] },
                    }
            )
            .ToList();
    }

    private LateCusipFigures JudgeQuarter(DateOnly quarter)
    {
        var late = Own(quarter);
        var live = LiveAt(quarter);
        var isFirst = quarter == _firstQuarter;
        var needs = isFirst ? FirstQuarterNeeds : LaterQuarterNeeds;

        var prices = MainPricesAt(quarter);
        var main = Test(prices.ByFiler, live.Price, needs, filer => IsStale(quarter, filer));

        var nearestPrices = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var (filer, holding) in late)
            if (holding.PriceNearest(live.Price) is { } price)
                nearestPrices[filer] = price;
        var nearest = Test(
            nearestPrices,
            live.Price,
            needs,
            filer => IsStaleInAnyUnit(quarter, filer)
        );

        return new LateCusipFigures
        {
            ReportDate = quarter,
            LiveCusip = live.Cusip,
            IsFirstQuarter = isFirst,
            LateFilers = late.Count,
            LiveFilers = live.Holdings.Count,
            LivePriceFilers = live.PricedFilers,
            FilersWithBoth = late.Keys.Count(live.Holdings.ContainsKey),
            LivePrice = live.Price,
            UntestedReason =
                main.IsTested ? null
                : live.Cusip == null ? LateCusipUntestedReason.NoLiveNumber
                : live.Price == null ? LateCusipUntestedReason.NoLivePrice
                : LateCusipUntestedReason.TooFewRows,
            SplitFactor = prices.SplitFactor,
            UnitsConverted = prices.Converted,
            UnitsUnclear = prices.Unclear.Count,
            Main = main,
            Nearest = nearest,
        };
    }

    private static LateCusipReading Test(
        IReadOnlyDictionary<string, decimal> prices,
        decimal? livePrice,
        int needs,
        Func<string, bool> isStale
    )
    {
        if (livePrice == null)
            return new LateCusipReading { PricedRows = prices.Count };
        var fit = prices.Count(row => IsWithin(row.Value, livePrice, FitMargin));
        var others = prices.Where(row => !IsWithin(row.Value, livePrice, FitMargin)).ToList();
        var own = others.Where(row => !isStale(row.Key)).Select(row => row.Value).ToList();
        var (size, at) = LargestGroup(own);
        var left = fit + own.Count;
        var isTested = left >= needs;
        var isBreached = isTested && size >= needs && GroupOneIn * size >= left;
        return new LateCusipReading
        {
            PricedRows = prices.Count,
            StaleRows = others.Count - own.Count,
            FitRows = fit,
            GroupSize = size,
            GroupPrice = at,
            IsTested = isTested,
            IsBreached = isBreached,
            IsClean = isTested && !isBreached && fit >= CleanNeeds,
        };
    }

    // A breach starts or continues a hold. The second clean test in a row lifts it from the first of the
    // two on, with the untested quarter-ends between them.
    private static bool[] Held(IReadOnlyList<LateCusipReading> readings)
    {
        var held = new bool[readings.Count];
        var isHeld = false;
        int? cleanFrom = null;
        for (var index = 0; index < readings.Count; index++)
        {
            var reading = readings[index];
            if (reading.IsBreached)
                (isHeld, cleanFrom) = (true, null);
            else if (isHeld && reading.IsClean && cleanFrom is { } first)
            {
                isHeld = false;
                Array.Fill(held, false, first, index - first);
            }
            else if (isHeld && reading.IsTested)
                cleanFrom = reading.IsClean ? index : null;
            held[index] = isHeld;
        }
        return held;
    }

    // Before the last settled day the rows stand as filed.
    private MainPrices MainPricesAt(DateOnly quarter)
    {
        if (_mainPrices.TryGetValue(quarter, out var known))
            return known;
        var splits =
            quarter > _candidate.LastSettledOn
                ? SplitsBetween(_splitsAfter, quarter)
                : SplitSpan.None;
        var result = new MainPrices { SplitFactor = splits.IsAny ? splits.Factor : null };
        // A ratio this near one moves no price far enough to tell.
        var isChecked = splits.IsAny && !(splits.Factor is { } ratio && HasSameBasis(ratio, 1m));
        var livePrice = isChecked ? LiveAt(quarter).Price : null;
        foreach (var (filer, holding) in Own(quarter))
        {
            var filed = holding.Price;
            if (!isChecked)
            {
                if (filed != null)
                    result.ByFiler[filer] = filed.Value;
                continue;
            }
            // An unconfirmed ratio can be a spin-off's price adjustment, which moves no count.
            var isOldCount =
                splits is { Factor: not null, IsConfirmed: true }
                && holding.Shares >= RepeatedCountNeeds
                && holding.Shares == LastCountBefore(filer, splits.FirstOn);
            var converted = filed / splits.Factor;
            if (filed == null || livePrice == null)
            {
                if (isOldCount)
                    result.Converted++;
                if (filed != null)
                    result.ByFiler[filer] = isOldCount ? converted.Value : filed.Value;
            }
            else if (HasSameBasis(filed.Value, livePrice.Value))
                result.ByFiler[filer] = filed.Value;
            else if (
                isOldCount
                || converted is { } onNewBasis && HasSameBasis(onNewBasis, livePrice.Value)
            )
            {
                result.ByFiler[filer] = converted.Value;
                result.Converted++;
            }
            else
            {
                // It stays in the test as filed: the rows of a breach are at a price of their own, so
                // they fit neither basis by definition.
                result.ByFiler[filer] = filed.Value;
                result.Unclear.Add(filer);
            }
        }
        return _mainPrices[quarter] = result;
    }

    private bool IsStale(DateOnly quarter, string filer)
    {
        var prices = MainPricesAt(quarter);
        var price = prices.ByFiler[filer];
        return IsCopied(quarter, filer)
            || IsWithin(price, PriorPrice(quarter, filer), SamePriceMargin)
            || prices.Unclear.Contains(filer)
                && IsWithin(price, PriorPriceAsFiled(quarter, filer), SamePriceMargin);
    }

    private bool IsStaleInAnyUnit(DateOnly quarter, string filer) =>
        IsCopied(quarter, filer)
        || Own(quarter)[filer].UnflooredPrice is { } price
            && PriorPriceAsFiled(quarter, filer) is { } prior
            && Units.Any(unit => IsWithin(price * unit, prior, SamePriceMargin));

    // The filer's row of the quarter-end before again: the same count and value, also across the change
    // of unit.
    private bool IsCopied(DateOnly quarter, string filer)
    {
        if (
            !Own(quarter).TryGetValue(filer, out var now)
            || !Own(QuarterEndBefore(quarter)).TryGetValue(filer, out var before)
            || now.Shares != before.Shares
            || now.Dollars is not { } value
            || before.Dollars is not { } prior
        )
            return false;
        return value == prior || value * 1000 == prior || value == prior * 1000;
    }

    // The price the filer reported a quarter-end earlier, or the number's median then when it has none,
    // on this quarter-end's side of the splits.
    private decimal? PriorPrice(DateOnly quarter, string filer)
    {
        var before = QuarterEndBefore(quarter);
        var prices = MainPricesAt(before).ByFiler;
        var prior = prices.TryGetValue(filer, out var own) ? own : Median(prices.Values);
        var after = before > _splitsAfter ? before : _splitsAfter;
        return SplitsBetween(after, quarter).Factor is { } factor ? prior / factor : prior;
    }

    private decimal? PriorPriceAsFiled(DateOnly quarter, string filer)
    {
        var rows = Own(QuarterEndBefore(quarter));
        return rows.GetValueOrDefault(filer)?.Price
            ?? Median(rows.Values.Select(row => row.Price).OfType<decimal>());
    }

    private long? LastCountBefore(string filer, DateOnly day)
    {
        foreach (
            var quarter in _book
                .Quarters(_candidate.Cusip)
                .Where(quarter => quarter < day)
                .Reverse()
        )
            if (Own(quarter).TryGetValue(filer, out var holding))
                return holding.Shares;
        return null;
    }

    private LiveSide LiveAt(DateOnly quarter)
    {
        var cusip = ChainedCusip.AliveAt(_candidate.Chain, quarter);
        var holdings = _book.At(cusip, quarter);
        var late = Own(quarter);
        var prices = holdings
            .Where(row => !late.ContainsKey(row.Key))
            .Select(row => row.Value.Price)
            .OfType<decimal>()
            .ToList();
        return new LiveSide(
            cusip,
            holdings,
            prices.Count,
            prices.Count >= LivePriceNeeds ? Median(prices) : null
        );
    }

    private SplitSpan SplitsBetween(DateOnly after, DateOnly through)
    {
        var inside = _events
            .Where(split => split.EffectiveDate > after && split.EffectiveDate <= through)
            .ToList();
        return inside.Count == 0
            ? SplitSpan.None
            : new SplitSpan(
                true,
                inside.Aggregate((decimal?)1m, (factor, split) => factor * split.Ratio),
                inside[0].EffectiveDate,
                inside.All(split => split.IsConfirmed)
            );
    }

    private IReadOnlyDictionary<string, LateCusipHolding> Own(DateOnly quarter) =>
        _book.At(_candidate.Cusip, quarter);

    private static bool IsWithin(decimal price, decimal? reference, decimal margin) =>
        reference is > 0 && Math.Abs(price - reference.Value) <= margin * reference.Value;

    private static bool HasSameBasis(decimal price, decimal reference) =>
        reference > 0
        && price > 0
        && price <= SameBasisRatio * reference
        && SameBasisRatio * price >= reference;

    // The lowest group among equals.
    private static (int Size, decimal? At) LargestGroup(IEnumerable<decimal> prices)
    {
        var sorted = prices.Order().ToList();
        var (size, from, first) = (0, 0, 0);
        for (var last = 0; last < sorted.Count; last++)
        {
            while (sorted[last] > (1 + SamePriceMargin) * sorted[first])
                first++;
            if (last - first + 1 > size)
                (size, from) = (last - first + 1, first);
        }
        return (size, Median(sorted.GetRange(from, size)));
    }

    private static decimal? Median(IEnumerable<decimal> values)
    {
        var sorted = values.Order().ToList();
        if (sorted.Count == 0)
            return null;
        var middle = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }

    private static DateOnly Earlier(DateOnly one, DateOnly other) => one < other ? one : other;

    private static DateOnly QuarterEndBefore(DateOnly day) =>
        UnrecordedCusipRule.QuarterEndBefore(day);

    private static DateOnly QuarterEndAfter(DateOnly quarterEnd) =>
        UnrecordedCusipRule.QuarterEndAfter(quarterEnd);

    private sealed record LiveSide(
        string Cusip,
        IReadOnlyDictionary<string, LateCusipHolding> Holdings,
        int PricedFilers,
        decimal? Price
    );

    // The factor is null when a ratio is not known.
    private readonly record struct SplitSpan(
        bool IsAny,
        decimal? Factor,
        DateOnly FirstOn,
        bool IsConfirmed
    )
    {
        public static readonly SplitSpan None = new(false, 1m, default, false);
    }

    private sealed class MainPrices
    {
        public Dictionary<string, decimal> ByFiler { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Unclear { get; } = new(StringComparer.Ordinal);
        public int Converted { get; set; }
        public decimal? SplitFactor { get; init; }
    }
}
