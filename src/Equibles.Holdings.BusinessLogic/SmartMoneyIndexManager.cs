using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>
/// Builds a "smart-money index": takes the top-scoring funds for a window/benchmark (ranked by
/// alpha via <see cref="FundScoreRepository"/>), draws their highest-conviction common holdings
/// into an equal-weighted basket through <see cref="SmartMoneyIndexCalculator"/>, and tracks that
/// basket's forward performance against the benchmark with the look-ahead-safe
/// <see cref="HoldingsBacktestCalculator"/>.
/// <para>
/// The basket is constructed point-in-time from each fund's latest 13F portfolio and tracked
/// forward from the rebalance date (45 days after the freshest report date). The price loading
/// and forward-fill mirror <see cref="FundScoringManager"/>, kept self-contained so the index
/// has no dependency on the web host.
/// </para>
/// </summary>
[Service]
public class SmartMoneyIndexManager
{
    public const string DefaultBenchmark = FundScoringManager.DefaultBenchmark;
    public const int DefaultWindowYears = FundScoringManager.DefaultWindowYears;

    // Equal-weighted basket: every constituent gets the same nominal value so the backtest's
    // value-weighting collapses to equal weighting.
    private const long EqualWeightValue = 1;

    private readonly FundScoreRepository _fundScoreRepository;
    private readonly FundScoringStatus _scoringStatus;
    private readonly InstitutionalHolderRepository _holderRepository;
    private readonly InstitutionalHoldingRepository _holdingRepository;
    private readonly EquityIssuerRepository _stockRepository;
    private readonly BacktestPriceLoader _priceLoader;

    public SmartMoneyIndexManager(
        FundScoreRepository fundScoreRepository,
        FundScoringStatus scoringStatus,
        InstitutionalHolderRepository holderRepository,
        InstitutionalHoldingRepository holdingRepository,
        EquityIssuerRepository stockRepository,
        BacktestPriceLoader priceLoader
    )
    {
        _fundScoreRepository = fundScoreRepository;
        _scoringStatus = scoringStatus;
        _holderRepository = holderRepository;
        _holdingRepository = holdingRepository;
        _stockRepository = stockRepository;
        _priceLoader = priceLoader;
    }

    public async Task<SmartMoneyIndexResult> Build(
        DateOnly asOf,
        int topFunds = SmartMoneyIndexCalculator.DefaultTopFunds,
        int maxConstituents = SmartMoneyIndexCalculator.DefaultMaxConstituents,
        int minConsensus = SmartMoneyIndexCalculator.DefaultMinConsensus,
        int windowYears = DefaultWindowYears,
        string benchmarkTicker = DefaultBenchmark
    )
    {
        topFunds = Math.Max(1, topFunds);
        benchmarkTicker = TickerNormalizer.NormalizeDashListed(benchmarkTicker);

        var result = new SmartMoneyIndexResult
        {
            RequestedTopFunds = topFunds,
            MaxConstituents = maxConstituents,
            MinConsensus = minConsensus,
            WindowYears = windowYears,
            BenchmarkTicker = benchmarkTicker,
            AsOf = asOf,
        };

        if (benchmarkTicker == null)
        {
            result.Reason = "Benchmark ticker is invalid.";
            return result;
        }

        EquityIssuer benchmarkStock = await _stockRepository.GetUsByTicker(benchmarkTicker);
        if (benchmarkStock == null)
        {
            result.Reason = $"Benchmark ticker '{benchmarkTicker}' is not known.";
            return result;
        }
        result.BenchmarkName = benchmarkStock.Name;

        // A ranking of part of the filers has another top, so the index waits for the whole.
        if (
            !await _scoringStatus.IsAlive(windowYears, benchmarkTicker)
            && await _fundScoreRepository
                .GetLatestRankedByAlpha(windowYears, benchmarkTicker)
                .AnyAsync()
        )
        {
            result.Reason =
                "The index is not available until the fund scores it is built from are complete again.";
            return result;
        }

        var topScores = await _fundScoreRepository
            .GetRankedByAlpha(windowYears, benchmarkTicker)
            .Take(topFunds)
            .ToListAsync();
        if (topScores.Count == 0)
        {
            result.Reason =
                "No fund scores are available for this window and benchmark yet — run the scoring worker first.";
            return result;
        }

        var holderIds = topScores.Select(s => s.InstitutionalHolderId).ToList();
        var holdersById = await _holderRepository
            .GetAll()
            .Where(h => holderIds.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id);

        var fundPortfolios = new List<BacktestQuarterSnapshot>();
        DateOnly? constructionDate = null;
        foreach (var score in topScores)
        {
            if (!holdersById.TryGetValue(score.InstitutionalHolderId, out var holder))
                continue;

            var snapshot = await LoadLatestPortfolio(holder);
            if (snapshot == null)
                continue;

            fundPortfolios.Add(snapshot);
            if (constructionDate == null || snapshot.ReportDate > constructionDate.Value)
                constructionDate = snapshot.ReportDate;
        }

        result.FundCount = fundPortfolios.Count;
        if (fundPortfolios.Count == 0)
        {
            result.Reason = "The top-scoring funds have no holdings on file.";
            return result;
        }

        var constituents = SmartMoneyIndexCalculator.Compose(
            fundPortfolios,
            maxConstituents,
            minConsensus
        );
        if (constituents.Count == 0)
        {
            result.Reason =
                $"No stock was held by at least {Math.Max(1, minConsensus)} of the top {fundPortfolios.Count} funds.";
            return result;
        }

        await PopulateConstituentDetails(constituents);
        result.Constituents = constituents;
        result.ConstructionDate = constructionDate;

        await RunBacktest(result, constituents, constructionDate.Value, asOf, benchmarkStock);
        return result;
    }

    private async Task<BacktestQuarterSnapshot> LoadLatestPortfolio(InstitutionalHolder holder)
    {
        // 13F dates only: a fund's latest filing can be a Schedule 13D/G event date, whose single
        // disclosed stake would otherwise replace the real portfolio as a 100%-weight "holding".
        var reportDates = await _holdingRepository.Get13FReportDatesByHolderSnapshotBacked(holder);
        if (reportDates.Count == 0)
            return null;

        // Get13FReportDatesByHolder returns latest-first; the index reflects each fund's freshest 13F.
        var latest = reportDates[0];

        var positions = await _holdingRepository
            .Get13FHistoryByHolder(holder)
            // Common shares only: a principal-amount (bond) row is not a stock holding.
            .Where(h =>
                h.ReportDate == latest
                && h.OptionType == null
                && h.ShareType == ShareType.Shares
                && h.Value > 0
            )
            // Legacy null attribution means the issuer's primary listing. Canonicalize it before
            // composing consensus so null and an explicit primary ticker cannot count twice.
            .GroupBy(h => new
            {
                h.EquityIssuerId,
                ListedTicker = h.ListedTicker ?? UsEquityDirectory.MainLine(h.Issuer).Ticker,
            })
            .Select(g => new
            {
                StockId = g.Key.EquityIssuerId,
                g.Key.ListedTicker,
                Value = g.Sum(h => h.Value),
            })
            .ToListAsync();
        if (positions.Count == 0)
            return null;

        return new BacktestQuarterSnapshot
        {
            ReportDate = latest,
            Positions = positions
                .Select(p => new BacktestPosition
                {
                    CommonStockId = p.StockId,
                    ListedTicker = p.ListedTicker,
                    Value = p.Value,
                    IsOption = false,
                })
                .ToList(),
        };
    }

    private async Task PopulateConstituentDetails(
        IReadOnlyList<SmartMoneyIndexConstituent> constituents
    )
    {
        var stockIds = constituents.Select(c => c.CommonStockId).Distinct().ToList();
        var stocksById = await _stockRepository
            .GetCurrentUsDirectoryByIds(stockIds)
            .Select(s => new
            {
                s.Id,
                Ticker = UsEquityDirectory.MainLine(s).Ticker,
                s.Name,
            })
            .ToDictionaryAsync(s => s.Id);

        foreach (var constituent in constituents)
        {
            if (stocksById.TryGetValue(constituent.CommonStockId, out var stock))
            {
                constituent.Ticker = constituent.ListedTicker ?? stock.Ticker;
                constituent.Name = stock.Name;
            }
        }
    }

    private async Task RunBacktest(
        SmartMoneyIndexResult result,
        IReadOnlyList<SmartMoneyIndexConstituent> constituents,
        DateOnly constructionDate,
        DateOnly asOf,
        EquityIssuer benchmarkStock
    )
    {
        var snapshot = new BacktestQuarterSnapshot
        {
            ReportDate = constructionDate,
            Positions = constituents
                .Select(c => new BacktestPosition
                {
                    CommonStockId = c.CommonStockId,
                    ListedTicker = c.ListedTicker,
                    Value = EqualWeightValue,
                    IsOption = false,
                })
                .ToList(),
        };

        var from = HoldingsBacktestCalculator.RebalanceDateOf(constructionDate);

        var backtest = await _priceLoader.RunBacktest(
            [snapshot],
            benchmarkStock,
            result.BenchmarkTicker,
            from,
            asOf
        );
        if (backtest == null)
        {
            result.Backtest.Reason =
                $"No price data available for benchmark {result.BenchmarkTicker} in the tracked window.";
            return;
        }

        result.Backtest = backtest;
    }
}
