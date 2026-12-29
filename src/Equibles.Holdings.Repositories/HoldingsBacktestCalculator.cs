using Equibles.Holdings.Repositories.Models;

namespace Equibles.Holdings.Repositories;

public static class HoldingsBacktestCalculator
{
    // 13F filings are due 45 days after the quarter-end ReportDate (a weekend or holiday deadline
    // moves 1-3 days later); rebalancing there approximates when a cloner learned the portfolio.
    public const int RebalanceDelayDays = 45;

    // Bound memory and rendering cost — a 10y simulation already exceeds 3,600 daily points.
    public const int MaxYears = 10;

    public const decimal InitialValue = 100m;

    // Annualizing a sub-quarter window extrapolates noise into an absurd rate (19 days of
    // +8.75% reads as a "448% CAGR"); below this window length no CAGR is reported at all.
    public const int MinAnnualizationDays = 90;

    // How long past its last rebalance a portfolio is still treated as this filer's. A filer that
    // is still filing rebalances every ~91 days (a quarter's report, 45 days later), so a gap this
    // wide means the filings stopped — the filer deregistered, was acquired, or fell under the
    // reporting threshold. Simulating past it does not extend the manager's track record, it just
    // marks a frozen snapshot to market and credits the manager with it: Scion's last filing
    // matured on 2025-11-14, and the three-year window kept trading those three stocks for another
    // eight months as though they were still his book.
    public const int StaleTailDays = 150;

    // How much of any one portfolio a partial result may leave out. A product decision about what
    // still counts as the filer's return, not a measured threshold, so never raise it to make a
    // filer pass. The assistant tool's description and the docs state it too.
    public const decimal MaxLeftOutPercent = 0.05m;

    // Shift a 13F ReportDate forward to its rebalance date (+RebalanceDelayDays). A ReportDate
    // within RebalanceDelayDays of DateOnly.MaxValue would overflow the calendar, so cap the
    // shift at MaxValue instead of throwing — a far-future date then reads as out-of-window.
    public static DateOnly RebalanceDateOf(DateOnly reportDate) =>
        reportDate.DayNumber > DateOnly.MaxValue.DayNumber - RebalanceDelayDays
            ? DateOnly.MaxValue
            : reportDate.AddDays(RebalanceDelayDays);

    // `priceOf` is expected to forward-fill the last-known close so weekends, holidays, and
    // post-delisting dates still yield a non-null value. The calculator does not maintain
    // its own price cache; if priceOf returns null for a held stock on a given day, that
    // position's contribution is excluded that day.
    public static BacktestResult Calculate(
        IReadOnlyList<BacktestQuarterSnapshot> snapshots,
        DateOnly from,
        DateOnly to,
        Func<Guid, DateOnly, decimal?> priceOf,
        Func<DateOnly, decimal?> benchmarkPriceOf
    ) =>
        CalculateByListing(
            snapshots,
            from,
            to,
            (stockId, _, date) => priceOf(stockId, date),
            benchmarkPriceOf
        );

    /// <summary>
    /// Listing-aware simulation over price functions. A sibling share class is priced from its
    /// own exact series; null <see cref="BacktestPosition.ListedTicker"/> means the primary.
    /// </summary>
    public static BacktestResult CalculateByListing(
        IReadOnlyList<BacktestQuarterSnapshot> snapshots,
        DateOnly from,
        DateOnly to,
        Func<Guid, string, DateOnly, decimal?> priceOf,
        Func<DateOnly, decimal?> benchmarkPriceOf
    ) =>
        CalculateBySeries(
            snapshots,
            from,
            to,
            (stockId, listedTicker) =>
                new DelegateBacktestPriceSeries(date => priceOf(stockId, listedTicker, date)),
            new DelegateBacktestPriceSeries(benchmarkPriceOf)
        );

    /// <summary>
    /// The simulation behind every overload, and the one production loaders call.
    /// <paramref name="seriesOf"/> is asked for each security of a portfolio; null means the
    /// security has no series and is not bought. With <paramref name="allowPartial"/>, a window
    /// refused only for the splits of a trace of the holdings is simulated without them, and
    /// <see cref="BacktestResult.LeftOut"/> says which.
    /// </summary>
    public static BacktestResult CalculateBySeries(
        IReadOnlyList<BacktestQuarterSnapshot> snapshots,
        DateOnly from,
        DateOnly to,
        Func<Guid, string, IBacktestPriceSeries> seriesOf,
        IBacktestPriceSeries benchmark,
        bool allowPartial = false
    )
    {
        var complete = Simulate(snapshots, from, to, seriesOf, benchmark, out var crossings);
        if (!allowPartial || LeaveOut(snapshots, crossings) is not { } reduced)
            return complete;

        // The same rules check what remains, and whatever they still refuse stays refused.
        var partial = Simulate(reduced.Portfolios, from, to, seriesOf, benchmark, out _);
        if (partial.Points.Count == 0)
            return complete;
        partial.LeftOut = reduced.LeftOut;
        return partial;
    }

    private static BacktestResult Simulate(
        IReadOnlyList<BacktestQuarterSnapshot> snapshots,
        DateOnly from,
        DateOnly to,
        Func<Guid, string, IBacktestPriceSeries> seriesOf,
        IBacktestPriceSeries benchmark,
        out List<SplitCrossing> crossings
    )
    {
        crossings = [];
        var result = new BacktestResult { StartDate = from, EndDate = to };

        if (from > to)
        {
            result.Reason = "from must be on or before to";
            return result;
        }

        var horizonCap = from.Year > 9999 - MaxYears ? DateOnly.MaxValue : from.AddYears(MaxYears);
        if (to > horizonCap)
            to = horizonCap;
        result.EndDate = to;

        if (snapshots.Count == 0)
        {
            result.Reason = "no quarterly snapshots available";
            return result;
        }

        var ordered = snapshots
            .Select(s => (Snapshot: s, RebalanceDate: RebalanceDateOf(s.ReportDate)))
            .OrderBy(x => x.RebalanceDate)
            .ToList();

        // Stop where the filer's portfolio stopped being current, so the tail of a window is never
        // a dead filer's frozen book presented as a live track record.
        var lastRebalance = ordered[^1].RebalanceDate;
        var staleAfter =
            lastRebalance.DayNumber > DateOnly.MaxValue.DayNumber - StaleTailDays
                ? DateOnly.MaxValue
                : lastRebalance.AddDays(StaleTailDays);
        if (to > staleAfter)
        {
            to = staleAfter;
            result.EndDate = to;
            result.TruncatedAt = staleAfter;
        }

        // The snapshot active at `from`: the latest whose rebalance date is on or before
        // `from`, so the simulation opens at `from` with the portfolio that had actually
        // matured by then (marking it to market until the next rebalance date inside the
        // window). If `from` precedes every rebalance date, no filing has matured yet —
        // open at the earliest snapshot's rebalance date instead.
        var priorIdx = ordered.FindLastIndex(x => x.RebalanceDate <= from);
        var snapshotIdx = priorIdx < 0 ? 0 : priorIdx;
        var firstSnapshotIdx = snapshotIdx;

        var startDate = ordered[snapshotIdx].RebalanceDate;
        if (startDate < from)
            startDate = from;
        if (startDate > to)
        {
            result.Reason = "no rebalance date falls inside the requested window";
            return result;
        }
        result.StartDate = startDate;

        var benchStart = benchmark.PriceOn(startDate);
        if (benchStart is null || benchStart.Value <= 0)
        {
            result.Reason = $"no benchmark price at {startDate:yyyy-MM-dd}";
            return result;
        }

        crossings = FindSplitCrossings(
            ordered.Skip(firstSnapshotIdx).Where(x => x.RebalanceDate <= to).ToList(),
            startDate,
            to,
            seriesOf,
            benchmark
        );
        if (crossings.Count > 0)
            return UnavailableSplitWindow(result, BlockingSplits(crossings));

        var holdings = new List<(IBacktestPriceSeries Series, decimal Shares)>();
        var portfolioValue = InitialValue;
        var exits = new List<BacktestUnresolvedExit>();
        var maximumCarried = 0m;

        Rebalance(holdings, ordered[snapshotIdx].Snapshot, startDate, portfolioValue, seriesOf);
        var ending = Ending(holdings);

        for (var day = startDate; ; day = day.AddDays(1))
        {
            // Read before this day's rebalance: selling a listing after its end is no known exit either.
            if (day > startDate && ending.Count > 0)
            {
                var heldUntil =
                    snapshotIdx + 1 < ordered.Count && ordered[snapshotIdx + 1].RebalanceDate < to
                        ? ordered[snapshotIdx + 1].RebalanceDate
                        : to;
                var yesterday = day.AddDays(-1);
                exits.AddRange(EndedOn(yesterday, ending, portfolioValue, heldUntil));
                CountCarried(yesterday, endedBy: yesterday);
            }

            // Advance through any rebalance dates that fall on/before `day`. Mark to market
            // with the prior holdings first so the rebalance uses an honest portfolio value.
            while (snapshotIdx + 1 < ordered.Count && ordered[snapshotIdx + 1].RebalanceDate <= day)
            {
                snapshotIdx++;
                portfolioValue = MarkToMarket(holdings, day, portfolioValue);
                CountCarried(day, endedBy: day.AddDays(-1));
                Rebalance(holdings, ordered[snapshotIdx].Snapshot, day, portfolioValue, seriesOf);
                ending = Ending(holdings);
            }

            portfolioValue = MarkToMarket(holdings, day, portfolioValue);

            var benchPriceToday = benchmark.PriceOn(day) ?? benchStart.Value;
            var benchValue = InitialValue * (benchPriceToday / benchStart.Value);

            result.Points.Add(
                new BacktestPoint
                {
                    Date = day,
                    PortfolioValue = Math.Round(portfolioValue, 4),
                    BenchmarkValue = Math.Round(benchValue, 4),
                }
            );

            if (day >= to)
            {
                if (day > startDate)
                    CountCarried(day, endedBy: day.AddDays(-1));
                break;
            }
        }

        // The last day a holding is carried is valued before its sale, so its rebalance counts too. A
        // listing that ends on the sale day itself was sold in its last session and is not carried.
        void CountCarried(DateOnly day, DateOnly endedBy)
        {
            if (ending.Count > 0)
                maximumCarried = Math.Max(
                    maximumCarried,
                    CarriedPercent(ending, endedBy, day, portfolioValue)
                );
        }

        if (result.Points.Count > 0)
        {
            result.PortfolioSummary = ComputeSummary(result.Points.Select(p => p.PortfolioValue));
            result.BenchmarkSummary = ComputeSummary(result.Points.Select(p => p.BenchmarkValue));
        }

        result.UnresolvedExits = Summarize(exits, maximumCarried);

        // Measured over the snapshots the simulation actually rebalanced on, not every snapshot
        // handed in — a quarter before the start or after the end says nothing about what this
        // result covers, and a start moved past quarters with nothing to buy must not count them.
        result.Coverage = ComputeCoverage(
            ordered
                .Skip(firstSnapshotIdx)
                .Take(snapshotIdx - firstSnapshotIdx + 1)
                .Select(x => x.Snapshot)
        );

        return result;
    }

    /// <summary>
    /// Every uncertified split the simulation would cross. A purchase, a sale and the benchmark are
    /// measured on their day, so a split counts from its effective date even while the last close
    /// is an older one. The last portfolio is only kept, so what counts for it are the closes it is
    /// valued at: until one follows the split, nothing was compared across it. A listing states no
    /// close after its verified end, so a later split of its ticker or issuer never reaches it.
    /// </summary>
    private static List<SplitCrossing> FindSplitCrossings(
        List<(BacktestQuarterSnapshot Snapshot, DateOnly RebalanceDate)> portfolios,
        DateOnly startDate,
        DateOnly to,
        Func<Guid, string, IBacktestPriceSeries> seriesOf,
        IBacktestPriceSeries benchmark
    )
    {
        var crossings = benchmark
            .UncertifiedSplits(startDate, to)
            .Select(split => new SplitCrossing(split with { IsBenchmark = true }, null, default))
            .ToList();

        for (var index = 0; index < portfolios.Count; index++)
        {
            var bought = index == 0 ? startDate : portfolios[index].RebalanceDate;
            DateOnly? sold =
                index + 1 < portfolios.Count ? portfolios[index + 1].RebalanceDate : null;
            var portfolio = portfolios[index].Snapshot;
            var securities = portfolio.Positions.Where(p => p.IsCloneable).Select(KeyOf).Distinct();
            foreach (var security in securities)
            {
                var series = seriesOf(security.CommonStockId, security.ListedTicker);
                if (series?.PriceOn(bought) is not > 0)
                    continue;
                var lastClose = series.CloseDateOn(to);
                var heldUntil = sold ?? (lastClose > bought ? lastClose.Value : bought);
                if (series.ListingEnd?.EndedOn < heldUntil)
                    heldUntil = series.ListingEnd.EndedOn;
                crossings.AddRange(
                    series
                        .UncertifiedSplits(bought, heldUntil)
                        .Select(split => new SplitCrossing(split, portfolio, security))
                );
            }
        }
        return crossings;
    }

    // Oldest first. A portfolio may hold the benchmark itself, whose split is then stated once, as
    // its own.
    private static List<BacktestBlockingSplit> BlockingSplits(List<SplitCrossing> crossings) =>
        crossings
            .Select(crossing => crossing.Split)
            .OrderBy(split => split.EffectiveDate)
            .ThenByDescending(split => split.IsBenchmark)
            .ThenBy(split => split.ListedTicker, StringComparer.Ordinal)
            .DistinctBy(split => (split.ListedTicker, split.EffectiveDate))
            .ToList();

    /// <summary>
    /// The portfolios without the holdings that would cross a split in them, or null when nothing
    /// crosses one, the benchmark does, or the holdings are more than
    /// <see cref="MaxLeftOutPercent"/> of what the clone could buy in a portfolio. The caller's own
    /// positions stay unmarked, because other runs read them.
    /// </summary>
    private static (List<BacktestQuarterSnapshot> Portfolios, BacktestLeftOut LeftOut)? LeaveOut(
        IReadOnlyList<BacktestQuarterSnapshot> snapshots,
        List<SplitCrossing> crossings
    )
    {
        if (crossings.Count == 0 || crossings.Exists(crossing => crossing.Split.IsBenchmark))
            return null;

        var crossingIn = crossings.ToLookup(
            crossing => crossing.Portfolio,
            crossing => crossing.Security
        );
        var maximumPercent = 0m;
        var portfolios = new List<BacktestQuarterSnapshot>(snapshots.Count);
        foreach (var snapshot in snapshots)
        {
            var securities = crossingIn[snapshot].ToHashSet();
            if (securities.Count == 0)
            {
                portfolios.Add(snapshot);
                continue;
            }

            decimal total = 0;
            decimal leftOut = 0;
            var positions = new List<BacktestPosition>(snapshot.Positions.Count);
            foreach (var position in snapshot.Positions)
            {
                if (position.IsCloneable)
                    total += position.Value;
                if (!position.IsCloneable || !securities.Contains(KeyOf(position)))
                {
                    positions.Add(position);
                    continue;
                }
                leftOut += position.Value;
                positions.Add(
                    new BacktestPosition
                    {
                        CommonStockId = position.CommonStockId,
                        ListedTicker = position.ListedTicker,
                        Shares = position.Shares,
                        Value = position.Value,
                        LeftOut = true,
                    }
                );
            }

            var percent = leftOut / total * 100m;
            if (percent > MaxLeftOutPercent)
                return null;
            maximumPercent = Math.Max(maximumPercent, percent);
            portfolios.Add(
                new BacktestQuarterSnapshot
                {
                    ReportDate = snapshot.ReportDate,
                    Positions = positions,
                }
            );
        }

        return (
            portfolios,
            new BacktestLeftOut(
                BlockingSplits(crossings),
                Math.Ceiling(maximumPercent * 100m) / 100m
            )
        );
    }

    // The window is never shortened to end before the split: a shortened alpha would replace the
    // requested experiment with a different one.
    private static BacktestResult UnavailableSplitWindow(
        BacktestResult result,
        List<BacktestBlockingSplit> blockingSplits
    )
    {
        var named = blockingSplits.Find(split => split.IsBenchmark) ?? blockingSplits[0];
        var owner = named.IsBenchmark ? $"the benchmark {named.ListedTicker}" : named.ListedTicker;
        var others = blockingSplits.Count > 1 ? $" and {blockingSplits.Count - 1} more" : "";
        return new()
        {
            StartDate = result.StartDate,
            EndDate = result.EndDate,
            TruncatedAt = result.TruncatedAt,
            HasUncertifiedSplitPrices = true,
            BlockingSplits = blockingSplits,
            Reason =
                $"the price history does not confirm the captured split of {owner} on {named.EffectiveDate:yyyy-MM-dd}{others}; returns are unavailable for this window",
        };
    }

    private static void Rebalance(
        List<(IBacktestPriceSeries Series, decimal Shares)> holdings,
        BacktestQuarterSnapshot snapshot,
        DateOnly date,
        decimal currentValue,
        Func<Guid, string, IBacktestPriceSeries> seriesOf
    )
    {
        holdings.Clear();
        if (currentValue <= 0)
            return;

        // Aggregate per exact listing — a holder may report one class across multiple rows when
        // several managers share discretion. Sibling classes never share a price series.
        var positions = snapshot
            .Positions.Where(p => p.IsCloneable)
            .GroupBy(KeyOf)
            .Select(g => (Security: g.Key, Value: g.Sum(p => p.Value)))
            .ToList();
        var totalValue = positions.Sum(p => p.Value);
        if (totalValue <= 0)
            return;

        foreach (var (security, value) in positions)
        {
            var series = seriesOf(security.CommonStockId, security.ListedTicker);
            var price = series?.PriceOn(date);
            if (price is null || price.Value <= 0)
                continue;
            var weight = (decimal)value / totalValue;
            var allocation = currentValue * weight;
            holdings.Add((series, allocation / price.Value));
        }
    }

    // The few holdings with a verified end, so no other is looked at again every day.
    private static List<(IBacktestPriceSeries Series, decimal Shares)> Ending(
        List<(IBacktestPriceSeries Series, decimal Shares)> holdings
    ) => holdings.Where(holding => holding.Series.ListingEnd != null).ToList();

    // The holdings whose listing ended on `day`, at their share of what the clone was worth that day.
    private static IEnumerable<BacktestUnresolvedExit> EndedOn(
        DateOnly day,
        List<(IBacktestPriceSeries Series, decimal Shares)> ending,
        decimal portfolioValue,
        DateOnly heldUntil
    ) =>
        // A filing can name one listing both by its ticker and as the primary, which is one holding.
        ending
            .Where(holding => holding.Series.ListingEnd.EndedOn == day)
            .GroupBy(holding => holding.Series)
            .Select(group => new BacktestUnresolvedExit(
                group.Key.ListingEnd.ListedTicker,
                day,
                group.Key.CloseDateOn(day) ?? day,
                heldUntil,
                CarriedPercent(group, day, day, portfolioValue),
                group.Key.ListingEnd.RenamedTo
            ));

    // What the holdings whose listing ended by `endedBy` make up of the clone's value on `day`. Both
    // sides are of that one day: shares of different days do not add up to a share of anything.
    private static decimal CarriedPercent(
        IEnumerable<(IBacktestPriceSeries Series, decimal Shares)> ending,
        DateOnly endedBy,
        DateOnly day,
        decimal portfolioValue
    )
    {
        if (portfolioValue <= 0)
            return 0;
        var carried = ending
            .Where(holding => holding.Series.ListingEnd.EndedOn <= endedBy)
            .Sum(holding => holding.Shares * Math.Max(holding.Series.PriceOn(day) ?? 0, 0));
        return Math.Round(carried / portfolioValue * 100m, 4);
    }

    private static BacktestUnresolvedExits Summarize(
        List<BacktestUnresolvedExit> exits,
        decimal maximumPercent
    ) =>
        exits.Count == 0
            ? null
            : new BacktestUnresolvedExits(
                exits
                    .OrderBy(exit => exit.EndedOn)
                    .ThenBy(exit => exit.ListedTicker, StringComparer.Ordinal)
                    .ToList(),
                Math.Ceiling(maximumPercent * 100m) / 100m
            );

    private static decimal MarkToMarket(
        List<(IBacktestPriceSeries Series, decimal Shares)> holdings,
        DateOnly date,
        decimal fallback
    )
    {
        if (holdings.Count == 0)
            return fallback;
        decimal sum = 0;
        foreach (var (series, shares) in holdings)
        {
            var price = series.PriceOn(date);
            if (price is null || price.Value <= 0)
                continue;
            sum += shares * price.Value;
        }
        return sum > 0 ? sum : fallback;
    }

    /// <summary>
    /// The share of each snapshot's reported value that the long-only clone could actually hold.
    /// Options and unpriced holdings are counted in the denominator precisely because they are what
    /// the clone drops: leaving them out would report 100% coverage for a filer whose book is all puts.
    /// </summary>
    private static BacktestCoverage ComputeCoverage(IEnumerable<BacktestQuarterSnapshot> snapshots)
    {
        var coverage = new BacktestCoverage();
        var shares = new List<decimal>();
        var unpricedShares = new List<decimal>();
        var endedShares = new List<decimal>();
        var ended = new HashSet<BacktestSecurityKey>();

        foreach (var snapshot in snapshots)
        {
            decimal total = 0;
            decimal longValue = 0;
            decimal unpricedValue = 0;
            decimal endedValue = 0;
            foreach (var position in snapshot.Positions)
            {
                if (position.Value <= 0)
                    continue;
                total += position.Value;
                if (position.IsCloneable)
                    longValue += position.Value;
                else if (position.Unpriced && !position.IsOption)
                {
                    unpricedValue += position.Value;
                    if (position.ListingEnded)
                    {
                        endedValue += position.Value;
                        ended.Add(KeyOf(position));
                    }
                }
            }

            if (total <= 0)
                continue;

            shares.Add(longValue / total * 100m);
            unpricedShares.Add(unpricedValue / total * 100m);
            endedShares.Add(endedValue / total * 100m);
        }

        if (shares.Count == 0)
            return coverage;

        coverage.QuartersMeasured = shares.Count;
        coverage.AverageLongPercent = Math.Round(shares.Sum() / shares.Count, 2);
        coverage.MinimumLongPercent = Math.Round(shares.Min(), 2);
        coverage.AverageUnpricedPercent = Math.Round(
            unpricedShares.Sum() / unpricedShares.Count,
            2
        );
        coverage.AverageEndedPercent = Math.Round(endedShares.Sum() / endedShares.Count, 2);
        coverage.EndedHoldings = ended.Count;
        return coverage;
    }

    private static BacktestStrategySummary ComputeSummary(IEnumerable<decimal> series)
    {
        var values = series.ToList();
        if (values.Count == 0)
            return new BacktestStrategySummary();
        var initial = values[0];
        var final = values[^1];
        if (initial <= 0)
            return new BacktestStrategySummary();

        var totalReturn = (final / initial - 1m) * 100m;
        var cagr = ComputeCagr(initial, final, values.Count - 1);
        var maxDrawdown = ComputeMaxDrawdown(values);

        return new BacktestStrategySummary
        {
            TotalReturnPercent = Math.Round(totalReturn, 2),
            CagrPercent = cagr is null ? null : Math.Round(cagr.Value, 2),
            MaxDrawdownPercent = Math.Round(maxDrawdown, 2),
        };
    }

    private static decimal? ComputeCagr(decimal initial, decimal final, int dayCount)
    {
        if (dayCount < MinAnnualizationDays)
            return null;
        if (final <= 0)
            return 0m;

        var years = dayCount / 365.25;
        var ratio = (double)(final / initial);
        var compounded = Math.Pow(ratio, 1.0 / years) - 1.0;
        try
        {
            return (decimal)compounded * 100m;
        }
        catch (OverflowException)
        {
            // Extreme single-window moves (e.g. an intraday double on a one-day
            // window) drive the annualised compounding past decimal.MaxValue;
            // saturate the CAGR cell rather than aborting the calculation —
            // TotalReturn% / MaxDrawdown% are still meaningful.
            return decimal.MaxValue;
        }
    }

    private static decimal ComputeMaxDrawdown(IReadOnlyList<decimal> values)
    {
        decimal peak = values[0];
        decimal maxDrawdown = 0m;
        foreach (var v in values)
        {
            if (v > peak)
                peak = v;
            if (peak > 0)
            {
                var dd = (peak - v) / peak * 100m;
                if (dd > maxDrawdown)
                    maxDrawdown = dd;
            }
        }
        return maxDrawdown;
    }

    private static BacktestSecurityKey KeyOf(BacktestPosition position) =>
        new(position.CommonStockId, position.ListedTicker);

    public readonly record struct BacktestSecurityKey(Guid CommonStockId, string ListedTicker);

    /// <summary>
    /// One uncertified split a simulation would cross, and the holding that would cross it in one
    /// portfolio. The benchmark's own split belongs to no portfolio.
    /// </summary>
    private readonly record struct SplitCrossing(
        BacktestBlockingSplit Split,
        BacktestQuarterSnapshot Portfolio,
        BacktestSecurityKey Security
    );
}
