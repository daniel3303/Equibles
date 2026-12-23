using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>
/// Computes a filer's fund score: the hypothetical buy-and-hold return of its reported 13F
/// portfolio over a rolling window, against a benchmark. Reuses
/// <see cref="HoldingsBacktestCalculator"/> (same look-ahead-safe rebalancing the on-demand
/// institution backtest uses) and persists the result as a <see cref="FundScore"/>.
/// <para>
/// The snapshot-building and price forward-fill mirror the on-demand backtest in the web
/// portal's HoldingsBacktestService; kept self-contained here so the scoring worker has no
/// dependency on the web host.
/// </para>
/// </summary>
[Service]
public class FundScoringManager
{
    public const string DefaultBenchmark = "SPY";
    public const int DefaultWindowYears = 3;

    /// <summary>
    /// The worker cycle that records when a scoring round last went through its whole list and
    /// scored somebody. A new calculation version starts without one: its first round can take
    /// many cycles, and until it is through the scores of that version are only a part.
    /// </summary>
    public static string RoundName(int windowYears, string benchmarkTicker) =>
        $"Fund scoring v{FundScore.CurrentCalculationVersion} {TickerNormalizer.NormalizeDashListed(benchmarkTicker)} {windowYears}y";

    // Annualised compounding can saturate to decimal.MaxValue on degenerate inputs; numeric(18,4)
    // tops out far below that, so anything past this magnitude isn't a storable (or meaningful) score.
    private const decimal MaxStorableMagnitude = 9_999_999_999_999m;

    private readonly InstitutionalHoldingRepository _holdingRepository;
    private readonly EquityIssuerRepository _stockRepository;
    private readonly BacktestPriceLoader _priceLoader;
    private readonly FundScoreRepository _fundScoreRepository;

    public FundScoringManager(
        InstitutionalHoldingRepository holdingRepository,
        EquityIssuerRepository stockRepository,
        BacktestPriceLoader priceLoader,
        FundScoreRepository fundScoreRepository
    )
    {
        _holdingRepository = holdingRepository;
        _stockRepository = stockRepository;
        _priceLoader = priceLoader;
        _fundScoreRepository = fundScoreRepository;
    }

    /// <summary>
    /// Computes and persists the rolling-window fund score for one filer, measured against
    /// <paramref name="benchmarkTicker"/>. Returns the saved score, or null when there isn't
    /// enough data to simulate (unknown benchmark, no 13F snapshots in range, missing benchmark
    /// prices, or a non-finite result). Recomputes in place — an existing score for the same
    /// (holder, window, benchmark) is updated rather than duplicated. A visit without a score
    /// deletes the stored one when the filer has no 13F snapshots left to score (e.g. a Schedule
    /// 13D/G-only filer) or when that score no longer holds; any other failure keeps it.
    /// </summary>
    public async Task<FundScore> ScoreHolder(
        InstitutionalHolder holder,
        DateOnly asOf,
        int windowYears = DefaultWindowYears,
        string benchmarkTicker = DefaultBenchmark
    )
    {
        benchmarkTicker = TickerNormalizer.NormalizeDashListed(benchmarkTicker);

        if (benchmarkTicker == null)
            return null;

        EquityIssuer benchmarkStock = await _stockRepository.GetUsByTicker(benchmarkTicker);
        if (benchmarkStock == null)
            return null;

        var (result, has13FSnapshots) = await RunBacktest(
            holder,
            asOf,
            windowYears,
            benchmarkStock,
            benchmarkTicker
        );
        if (result == null || result.Points.Count == 0 || !IsStorable(result))
        {
            // Prune the stored score when the filer structurally can't be scored: it has no
            // 13F snapshots for the window (e.g. a Schedule 13D/G-only filer), or its window
            // is below the annualization floor so CAGR is null — leaving that stale row lets a
            // pre-floor artifact (a ~19-day window annualized to +96,699%) dominate the alpha
            // leaderboard (#3407). Transient failures (a benchmark price gap, a non-finite /
            // out-of-range simulation, an unconfirmed split) keep the previous score while it
            // holds: deleting on those would wipe the whole leaderboard over a one-cycle data hiccup.
            if (ShouldDeleteStaleScore(result, has13FSnapshots))
                await DeleteExistingScore(holder, windowYears, benchmarkTicker);
            else
                await DeleteScoreThatNoLongerHolds(
                    holder,
                    asOf,
                    windowYears,
                    benchmarkTicker,
                    benchmarkStock,
                    result
                );
            return null;
        }

        if (!IsRankable(result))
        {
            await DeleteExistingScore(holder, windowYears, benchmarkTicker);
            return null;
        }

        return await Upsert(holder, windowYears, benchmarkTicker, result);
    }

    /// <summary>
    /// Whether any filer can be scored against <paramref name="benchmarkTicker"/> at all: its
    /// issuer is known and it has prices in the window. A cycle checks this once, since without
    /// it every visit would come back unscored.
    /// </summary>
    public async Task<bool> CanScoreAgainst(
        DateOnly asOf,
        int windowYears = DefaultWindowYears,
        string benchmarkTicker = DefaultBenchmark
    )
    {
        benchmarkTicker = TickerNormalizer.NormalizeDashListed(benchmarkTicker);
        if (benchmarkTicker == null)
            return false;
        var benchmarkStock = await _stockRepository.GetUsByTicker(benchmarkTicker);
        if (benchmarkStock == null)
            return false;
        return await _priceLoader.HasPrices(
            benchmarkStock,
            benchmarkTicker,
            WindowStart(asOf, windowYears),
            asOf
        );
    }

    /// <summary>
    /// What a page can show in place of <paramref name="refused"/>, the filer's backtest over the
    /// same trailing window that unconfirmed splits refuse today: the stored score, as long as none
    /// of those splits reaches into what it measured. Null for any other refusal and without a
    /// current score; a reader states the dates of the score's own window.
    /// </summary>
    public async Task<FundScore> GetLastConfirmed(
        InstitutionalHolder holder,
        BacktestResult refused,
        int windowYears = DefaultWindowYears,
        string benchmarkTicker = DefaultBenchmark
    )
    {
        if (!refused.HasUncertifiedSplitPrices)
            return null;
        benchmarkTicker = TickerNormalizer.NormalizeDashListed(benchmarkTicker);
        var score = await _fundScoreRepository.GetByHolder(holder, windowYears, benchmarkTicker);
        if (score == null)
            return null;
        var benchmarkStock = await _stockRepository.GetUsByTicker(benchmarkTicker);
        return
            benchmarkStock != null && await PrecedesSplits(score, holder, benchmarkStock, refused)
            ? score
            : null;
    }

    private static DateOnly WindowStart(DateOnly asOf, int windowYears) =>
        asOf.Year > windowYears ? asOf.AddYears(-windowYears) : DateOnly.MinValue;

    private async Task<(BacktestResult Result, bool Has13FSnapshots)> RunBacktest(
        InstitutionalHolder holder,
        DateOnly asOf,
        int windowYears,
        EquityIssuer benchmarkStock,
        string benchmarkListedTicker
    )
    {
        var reportDates = await _holdingRepository.Get13FReportDatesByHolder(holder).ToListAsync();
        if (reportDates.Count == 0)
            return (null, false);
        // Get13FReportDatesByHolder returns latest-first; SelectRelevantSnapshotDates needs
        // earliest-first so the "last snapshot before the window" lands on the most recent one.
        reportDates.Sort();

        var to = asOf;
        var from = WindowStart(asOf, windowYears);

        var relevant = SelectRelevantSnapshotDates(reportDates, from, to);
        if (relevant.Count == 0)
            return (null, false);

        var holdings = await _holdingRepository
            .Get13FHistoryByHolder(holder)
            .Where(h => relevant.Contains(h.ReportDate))
            .Select(h => new HoldingRow(
                h.ReportDate,
                h.EquityIssuerId,
                h.ListedTicker,
                h.Shares,
                h.Value,
                h.OptionType
            ))
            .ToListAsync();

        var snapshots = BuildSnapshots(holdings);

        var backtest = await _priceLoader.RunBacktest(
            snapshots,
            benchmarkStock,
            benchmarkListedTicker,
            from,
            to
        );
        return (backtest, true);
    }

    private async Task<FundScore> Upsert(
        InstitutionalHolder holder,
        int windowYears,
        string benchmarkTicker,
        BacktestResult result
    )
    {
        var score = await _fundScoreRepository.GetByHolderForUpdate(
            holder,
            windowYears,
            benchmarkTicker
        );
        if (score == null)
        {
            score = new FundScore
            {
                InstitutionalHolderId = holder.Id,
                WindowYears = windowYears,
                BenchmarkTicker = benchmarkTicker,
            };
            _fundScoreRepository.Add(score);
        }

        score.WindowStart = result.StartDate;
        score.WindowEnd = result.EndDate;
        // IsStorable gated both CAGRs as non-null before Upsert is reached.
        score.PortfolioTotalReturnPercent = result.PortfolioSummary.TotalReturnPercent;
        score.PortfolioCagrPercent = result.PortfolioSummary.CagrPercent.Value;
        score.BenchmarkTotalReturnPercent = result.BenchmarkSummary.TotalReturnPercent;
        score.BenchmarkCagrPercent = result.BenchmarkSummary.CagrPercent.Value;
        score.AlphaPercent = score.PortfolioCagrPercent - score.BenchmarkCagrPercent;
        score.MaxDrawdownPercent = result.PortfolioSummary.MaxDrawdownPercent;
        score.CalculationVersion = FundScore.CurrentCalculationVersion;
        score.CreationTime = DateTime.UtcNow;

        await _fundScoreRepository.SaveChanges();
        return score;
    }

    private async Task DeleteExistingScore(
        InstitutionalHolder holder,
        int windowYears,
        string benchmarkTicker
    )
    {
        var existing = await _fundScoreRepository.GetByHolderForUpdate(
            holder,
            windowYears,
            benchmarkTicker
        );
        if (existing == null)
            return;

        _fundScoreRepository.Delete(existing);
        await _fundScoreRepository.SaveChanges();
    }

    private async Task DeleteScoreThatNoLongerHolds(
        InstitutionalHolder holder,
        DateOnly asOf,
        int windowYears,
        string benchmarkTicker,
        EquityIssuer benchmarkStock,
        BacktestResult result
    )
    {
        var score = await _fundScoreRepository.GetByHolderForUpdate(
            holder,
            windowYears,
            benchmarkTicker
        );
        // No reader sees a score of an older version, and the filer's next one overwrites it.
        if (score?.CalculationVersion != FundScore.CurrentCalculationVersion)
            return;

        var holds =
            score.WindowEnd >= asOf.AddDays(-FundScoreRepository.MaxAgeDays)
            && (
                result?.HasUncertifiedSplitPrices != true
                || await PrecedesSplits(score, holder, benchmarkStock, result)
            );
        if (holds)
            return;

        _fundScoreRepository.Delete(score);
        await _fundScoreRepository.SaveChanges();
    }

    // An unconfirmed split refuses today's window, not the one the stored score measured, as long
    // as that window ended before the split and its own closes are still the ones it was measured on.
    private async Task<bool> PrecedesSplits(
        FundScore score,
        InstitutionalHolder holder,
        EquityIssuer benchmarkStock,
        BacktestResult result
    )
    {
        if (result.BlockingSplits.Any(split => split.EffectiveDate <= score.WindowEnd))
            return false;

        var from = WindowStart(score.WindowEnd, score.WindowYears);
        var reportDates = await _holdingRepository.Get13FReportDatesByHolder(holder).ToListAsync();
        reportDates.Sort();
        var relevant = SelectRelevantSnapshotDates(reportDates, from, score.WindowEnd);
        var stockIds = await _holdingRepository
            .Get13FHistoryByHolder(holder)
            .Where(h => relevant.Contains(h.ReportDate) && h.OptionType == null && h.Value > 0)
            .Select(h => h.EquityIssuerId)
            .Distinct()
            .ToListAsync();
        stockIds.Add(benchmarkStock.Id);
        return !await _priceLoader.RestatedSince(
            stockIds,
            from,
            score.WindowEnd,
            score.CreationTime
        );
    }

    // All snapshots whose rebalance date falls in [from, to], plus the latest one whose rebalance
    // precedes `from` so the simulation can open with an already-held portfolio.
    private static List<DateOnly> SelectRelevantSnapshotDates(
        IReadOnlyList<DateOnly> reportDates,
        DateOnly from,
        DateOnly to
    )
    {
        var relevant = new List<DateOnly>();
        DateOnly? lastBeforeWindow = null;
        foreach (var date in reportDates)
        {
            var rebalance = HoldingsBacktestCalculator.RebalanceDateOf(date);
            if (rebalance < from)
                lastBeforeWindow = date;
            else if (rebalance <= to)
                relevant.Add(date);
        }
        if (lastBeforeWindow.HasValue && !relevant.Contains(lastBeforeWindow.Value))
            relevant.Insert(0, lastBeforeWindow.Value);
        return relevant;
    }

    private static List<BacktestQuarterSnapshot> BuildSnapshots(
        IReadOnlyList<HoldingRow> holdings
    ) =>
        holdings
            .GroupBy(h => h.ReportDate)
            .OrderBy(g => g.Key)
            .Select(g => new BacktestQuarterSnapshot
            {
                ReportDate = g.Key,
                Positions = g.Select(h => new BacktestPosition
                    {
                        CommonStockId = h.CommonStockId,
                        ListedTicker = h.ListedTicker,
                        Shares = h.Shares,
                        Value = h.Value,
                        IsOption = h.OptionType != null,
                    })
                    .ToList(),
            })
            .ToList();

    /// <summary>Shortest simulated window a score annualises; the backtest itself answers from 90 days.</summary>
    public const int MinScoreWindowDays = 365;

    // The ranking compares annualised alpha and shows neither coverage nor window, so a score is
    // stored only when it can stand there: the clone tracks enough of the reported book (options
    // and holdings without a price are the rest), the window spans a year (five months of +530%
    // annualise to +8,480%), and the filer still files (a window the stale-tail cut ended is a
    // past book nobody can clone today).
    private static bool IsRankable(BacktestResult result) =>
        result.Coverage is not { IsRepresentative: false }
        && result.TruncatedAt == null
        && result.EndDate.DayNumber - result.StartDate.DayNumber >= MinScoreWindowDays;

    // Whether an unstorable result should also evict the existing stored score, whatever that one
    // measured. Prune when the filer has no 13F snapshots to score, OR the window is too short to
    // annualize (CAGR null) — both are structural and won't recompute into a real score, so a
    // stale annualized artifact must not linger on the leaderboard (#3407). An out-of-range /
    // non-finite result and an unconfirmed split are transient and leave it to what the score measured.
    private static bool ShouldDeleteStaleScore(BacktestResult result, bool has13FSnapshots) =>
        !has13FSnapshots || IsTooShortToAnnualize(result);

    // The backtest ran (produced points) but the scored portfolio's own series was below
    // HoldingsBacktestCalculator.MinAnnualizationDays, so its CAGR could not be computed.
    // Keyed on the PORTFOLIO CAGR only: a null benchmark CAGR with a real portfolio CAGR is a
    // benchmark price gap (transient), which must keep the previous score, not prune it.
    private static bool IsTooShortToAnnualize(BacktestResult result) =>
        result is { Points.Count: > 0 } && result.PortfolioSummary.CagrPercent is null;

    // A null CAGR means the simulated window was too short to annualize
    // (HoldingsBacktestCalculator.MinAnnualizationDays) — such a score is not meaningful.
    private static bool IsStorable(BacktestResult result) =>
        result.PortfolioSummary.CagrPercent is decimal portfolioCagr
        && result.BenchmarkSummary.CagrPercent is decimal benchmarkCagr
        && InRange(result.PortfolioSummary.TotalReturnPercent)
        && InRange(portfolioCagr)
        && InRange(result.PortfolioSummary.MaxDrawdownPercent)
        && InRange(result.BenchmarkSummary.TotalReturnPercent)
        && InRange(benchmarkCagr);

    private static bool InRange(decimal value) => Math.Abs(value) < MaxStorableMagnitude;

    private readonly record struct HoldingRow(
        DateOnly ReportDate,
        Guid CommonStockId,
        string ListedTicker,
        long Shares,
        long Value,
        OptionType? OptionType
    );
}
