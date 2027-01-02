using System.Linq.Expressions;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Congress.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Core.Extensions;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Data.Extensions;
using Equibles.Finra.Repositories;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Extensions;
using Equibles.InsiderTrading.Data.Extensions;
using Equibles.InsiderTrading.Repositories;
using Equibles.Prices.Data.Models;
using Equibles.Prices.Repositories;
using Equibles.Sec.FinancialFacts.BusinessLogic.Comparison;
using Equibles.Sec.FinancialFacts.BusinessLogic.Splits;
using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;
using Equibles.Sec.FinancialFacts.Repositories;
using Equibles.Sec.Repositories;
using Equibles.Web.Extensions;
using Equibles.Web.ViewModels.Stocks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Web.Services;

[Service]
public class StockTabService
{
    private const int RecentRowLimit = 100;

    private readonly InstitutionalHoldingRepository _institutionalHoldingRepository;
    private readonly InstitutionalHolderRepository _institutionalHolderRepository;
    private readonly DailyShortVolumeRepository _dailyShortVolumeRepository;
    private readonly ShortInterestRepository _shortInterestRepository;
    private readonly FailToDeliverRepository _failToDeliverRepository;
    private readonly DocumentRepository _documentRepository;
    private readonly InsiderTransactionRepository _insiderTransactionRepository;
    private readonly Form144FilingRepository _form144FilingRepository;
    private readonly FormDFilingRepository _formDFilingRepository;
    private readonly NCenFilingRepository _nCenFilingRepository;
    private readonly NportFilingRepository _nportFilingRepository;
    private readonly CongressionalTradeRepository _congressionalTradeRepository;
    private readonly EquityDailyStockPriceRepository _dailyStockPriceRepository;
    private readonly FinancialFactRepository _financialFactRepository;
    private readonly FinancialConceptRepository _financialConceptRepository;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly MarketActivityShareRestater _marketActivityShareRestater;
    private readonly StockSplitRepository _stockSplitRepository;

    // Optional: without it, capital expenditures read only the lines the alias names.
    private readonly FinancialConceptAnchorRepository _financialConceptAnchorRepository;
    private readonly FinancialConceptCalculationRepository _financialConceptCalculationRepository;
    private readonly ReportedFinancialStatementRepository _reportedStatementRepository;
    private readonly RevenueTotalsOptIn _revenueTotalsOptIn;
    private readonly IReadOnlyList<IStandInFactSource> _standInSources;

    // Data before the configured sync floor is partial — the scrapers only
    // backfill from it — so historical series clamp to it rather than render
    // misleading low/zero readings. Null = no floor configured, no clamp.
    private readonly DateOnly? _minSyncDate;

    private const string UsDollarsPerShare = "USD/shares";

    private static readonly Equibles.Sec.Data.Models.DocumentType[] ForeignAnnualForms =
    [
        Equibles.Sec.Data.Models.DocumentType.TwentyF,
        Equibles.Sec.Data.Models.DocumentType.TwentyFa,
        Equibles.Sec.Data.Models.DocumentType.FortyF,
        Equibles.Sec.Data.Models.DocumentType.FortyFa,
    ];

    // Benchmark the Price tab compares each stock's returns against.
    private const string BenchmarkTicker = "SPY";

    // SPY history loaded back from the latest bar to cover every return window:
    // the 120-trading-day window (~168 calendar days) and the YTD anchor (up to a
    // full prior year). 420 days clears both with margin.
    private const int BenchmarkLookbackDays = 420;

    public StockTabService(
        InstitutionalHoldingRepository institutionalHoldingRepository,
        InstitutionalHolderRepository institutionalHolderRepository,
        DailyShortVolumeRepository dailyShortVolumeRepository,
        ShortInterestRepository shortInterestRepository,
        FailToDeliverRepository failToDeliverRepository,
        DocumentRepository documentRepository,
        InsiderTransactionRepository insiderTransactionRepository,
        Form144FilingRepository form144FilingRepository,
        FormDFilingRepository formDFilingRepository,
        NCenFilingRepository nCenFilingRepository,
        NportFilingRepository nportFilingRepository,
        CongressionalTradeRepository congressionalTradeRepository,
        EquityDailyStockPriceRepository dailyStockPriceRepository,
        FinancialFactRepository financialFactRepository,
        FinancialConceptRepository financialConceptRepository,
        EquityIssuerRepository commonStockRepository,
        IOptions<WorkerOptions> workerOptions = null,
        MarketActivityShareRestater marketActivityShareRestater = null,
        StockSplitRepository stockSplitRepository = null,
        FinancialConceptAnchorRepository financialConceptAnchorRepository = null,
        IEnumerable<IStandInFactSource> standInSources = null,
        ReportedFinancialStatementRepository reportedStatementRepository = null,
        FinancialConceptCalculationRepository financialConceptCalculationRepository = null,
        RevenueTotalsOptIn revenueTotalsOptIn = null
    )
    {
        _revenueTotalsOptIn = revenueTotalsOptIn;
        _reportedStatementRepository = reportedStatementRepository;
        _financialConceptAnchorRepository = financialConceptAnchorRepository;
        _financialConceptCalculationRepository = financialConceptCalculationRepository;
        _standInSources = [.. standInSources ?? []];
        _minSyncDate = workerOptions?.Value.MinSyncDate is { } floor
            ? DateOnly.FromDateTime(floor)
            : null;
        _institutionalHoldingRepository = institutionalHoldingRepository;
        _institutionalHolderRepository = institutionalHolderRepository;
        _dailyShortVolumeRepository = dailyShortVolumeRepository;
        _shortInterestRepository = shortInterestRepository;
        _failToDeliverRepository = failToDeliverRepository;
        _documentRepository = documentRepository;
        _insiderTransactionRepository = insiderTransactionRepository;
        _form144FilingRepository = form144FilingRepository;
        _formDFilingRepository = formDFilingRepository;
        _nCenFilingRepository = nCenFilingRepository;
        _nportFilingRepository = nportFilingRepository;
        _congressionalTradeRepository = congressionalTradeRepository;
        _dailyStockPriceRepository = dailyStockPriceRepository;
        _financialFactRepository = financialFactRepository;
        _financialConceptRepository = financialConceptRepository;
        _commonStockRepository = commonStockRepository;
        _marketActivityShareRestater = marketActivityShareRestater;
        _stockSplitRepository = stockSplitRepository;
    }

    // Every listing's splits effective as of today, for restating share balances onto today's
    // post-split basis at read time (stored rows stay as filed); consumers narrow them with
    // ShareCountSplitScope. Empty when the optional repository is absent (test constructors).
    private async Task<IReadOnlyList<StockSplit>> LoadEffectiveSplits(EquityIssuer stock)
    {
        if (_stockSplitRepository == null)
            return [];
        return await _stockSplitRepository
            .GetEffectiveByStock(stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
            .AsNoTracking()
            .ToListAsync();
    }

    // Whether the holdings tab should OPEN in the combined view: the newest quarter's filing
    // window is still open and a prior quarter exists to carry non-filers forward from.
    public async Task<bool> ShouldDefaultToCombined(EquityIssuer stock)
    {
        var reportDates = await LoadClampedReportDates(stock);
        return reportDates.Count >= 2 && CombinedQuarterHelper.IsFilingWindowOpen(reportDates[0]);
    }

    public async Task<HoldingsTabViewModel> LoadHoldingsTab(EquityIssuer stock, DateOnly? date)
    {
        var reportDates = await LoadClampedReportDates(stock);

        var isCombinedAvailable =
            reportDates.Count >= 2 && CombinedQuarterHelper.IsFilingWindowOpen(reportDates[0]);

        var selectedDate = date ?? reportDates.FirstOrDefault();

        if (selectedDate == default)
        {
            return new HoldingsTabViewModel
            {
                AvailableDates = reportDates,
                SelectedDate = selectedDate,
                Ticker = UsEquityDirectory.MainLine(stock).Ticker,
                IsCombinedAvailable = isCombinedAvailable,
            };
        }

        // Materialize the full current quarter once: drives header stats AND the
        // position-change grouping. Previously this was two round trips (sum/count
        // aggregates + a top-100 fetch); the bucketed view needs every holder anyway,
        // so the in-memory aggregates are cheaper than re-querying.
        var allCurrent = await LoadHoldingsByStockWithHolder(stock, selectedDate);

        var previousDate = reportDates.PreviousFrom(selectedDate);
        var allPrevious = previousDate.HasValue
            ? await LoadHoldingsByStockWithHolder(stock, previousDate.Value)
            : [];

        var filersWithCurrentQuarterFilings = await GetFilersWithCurrentQuarterFilings(
            allCurrent,
            allPrevious,
            selectedDate
        );

        var filersWithPreviousQuarterFilings = await GetFilersWithPreviousQuarterFilings(
            allCurrent,
            allPrevious,
            previousDate ?? selectedDate.AddDays(1).AddMonths(-3).AddDays(-1)
        );

        var effectiveSplits = await LoadEffectiveSplits(stock);
        var grouped = HoldingsPositionGrouper.Group(
            allCurrent,
            allPrevious,
            filersWithCurrentQuarterFilings,
            effectiveSplits,
            UsEquityDirectory.MainLine(stock).Ticker,
            filersWithPreviousQuarterFilings
        );

        var allChanges = grouped.SelectMany(g => g.Value).ToList();
        await ApplyQuarterFirstOwned(stock, allChanges);

        var bucketCounts = grouped.ToDictionary(g => g.Key, g => g.Value.Count);
        var (topBuyers, topSellers) = HoldingsTopMoversSelector.Select(
            grouped,
            HoldingsTabViewModel.TopMoversPreviewCount
        );

        return new HoldingsTabViewModel
        {
            AvailableDates = reportDates,
            SelectedDate = selectedDate,
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
            // Common-share legs only and restated onto today's split basis, so the header
            // stats match the ownership trend's latest point (common shares, restated by
            // MarketActivityShareRestater) and stay comparable to today's SharesOutStanding.
            TotalValue = allCurrent.Where(h => h.IsCommonShareLeg()).Sum(h => h.Value),
            TotalShares = allCurrent
                .Where(h => h.IsCommonShareLeg())
                .Sum(h =>
                    HoldingShareRestatement.RestateToToday(
                        h,
                        effectiveSplits,
                        UsEquityDirectory.MainLine(stock).Ticker
                    )
                ),
            HolderCount = allCurrent.Select(h => h.InstitutionalHolderId).Distinct().Count(),
            SharesOutstanding = UsEquityDirectory.MainLine(stock).Security.SharesOutstanding,
            OwnershipTrend = await LoadOwnershipTrend(stock),
            GroupedHolders = grouped,
            BucketCounts = bucketCounts,
            TopBuyers = topBuyers,
            TopSellers = topSellers,
            TotalBuyerCount = HoldingsTopMoversSelector.CountBuyers(grouped),
            TotalSellerCount = HoldingsTopMoversSelector.CountSellers(grouped),
            IsCombinedAvailable = isCombinedAvailable,
            HolderTypes = await LoadHolderTypes(allChanges),
        };
    }

    private Task<Dictionary<Guid, HolderEntityType>> LoadHolderTypes(
        IEnumerable<HolderPositionChange> changes
    ) =>
        _institutionalHolderRepository.GetEntityTypes(
            changes.Select(change => change.InstitutionalHolderId).Distinct().ToList()
        );

    public async Task<HoldingsTabViewModel> LoadHoldingsCombinedTab(EquityIssuer stock)
    {
        var reportDates = await LoadClampedReportDates(stock);

        if (reportDates.Count < 2)
        {
            return new HoldingsTabViewModel
            {
                AvailableDates = reportDates,
                Ticker = UsEquityDirectory.MainLine(stock).Ticker,
                IsCombinedView = true,
                IsCombinedAvailable = false,
            };
        }

        var current = reportDates[0];
        var previous = reportDates[1];

        var allCombined = await _institutionalHoldingRepository
            .GetCombinedQuarter(current, previous)
            .Where(h => h.EquityIssuerId == stock.Id)
            .Include(h => h.InstitutionalHolder)
            .ToListAsync();

        // Restate from each ROW's own report date: carried-forward rows keep the previous
        // quarter's date, so a split between the two quarters only rescales the rows that
        // actually predate it.
        var effectiveSplits = await LoadEffectiveSplits(stock);

        var holders = allCombined
            .GroupBy(h => h.InstitutionalHolderId)
            .Select(g =>
            {
                var latestDate = g.Max(h => h.ReportDate);
                return new HolderPositionChange
                {
                    InstitutionalHolderId = g.Key,
                    InstitutionalHolder = g.First().InstitutionalHolder,
                    // Prefer the primary-class row as the label-bearing representative,
                    // mirroring HoldingsPositionGrouper.AggregateByHolder.
                    CurrentHolding = g.OrderBy(h => h.ListedTicker == null ? 0 : 1)
                        .ThenByDescending(h => h.FilingDate)
                        .First(),
                    CurrentShares = g.Where(h => h.IsCommonShareLeg())
                        .Sum(h =>
                            HoldingShareRestatement.RestateToToday(
                                h,
                                effectiveSplits,
                                UsEquityDirectory.MainLine(stock).Ticker
                            )
                        ),
                    CurrentValue = g.Where(h => h.IsCommonShareLeg()).Sum(h => h.Value),
                    ChangeType = PositionChangeType.Unchanged,
                    LatestReportDate = latestDate,
                };
            })
            .ToList();

        await ApplyQuarterFirstOwned(stock, holders);

        var grouped = new Dictionary<PositionChangeType, List<HolderPositionChange>>
        {
            [PositionChangeType.Unchanged] = holders,
            [PositionChangeType.New] = [],
            [PositionChangeType.Increased] = [],
            [PositionChangeType.Reduced] = [],
            [PositionChangeType.SoldOut] = [],
            [PositionChangeType.NoPriorFiling] = [],
        };

        return new HoldingsTabViewModel
        {
            AvailableDates = reportDates,
            SelectedDate = current,
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
            TotalValue = allCombined.Where(h => h.IsCommonShareLeg()).Sum(h => h.Value),
            TotalShares = allCombined
                .Where(h => h.IsCommonShareLeg())
                .Sum(h =>
                    HoldingShareRestatement.RestateToToday(
                        h,
                        effectiveSplits,
                        UsEquityDirectory.MainLine(stock).Ticker
                    )
                ),
            HolderCount = holders.Count,
            SharesOutstanding = UsEquityDirectory.MainLine(stock).Security.SharesOutstanding,
            OwnershipTrend = await LoadOwnershipTrend(stock),
            GroupedHolders = grouped,
            BucketCounts = grouped.ToDictionary(g => g.Key, g => g.Value.Count),
            IsCombinedView = true,
            IsCombinedAvailable = true,
            HolderTypes = await LoadHolderTypes(holders),
        };
    }

    public async Task<ShortVolumeTabViewModel> LoadShortVolumeTab(EquityIssuer stock)
    {
        // AsNoTracking: the rows are mutated below for display (restated onto today's
        // split basis) and must never flush back through a tracked context.
        var shortVolumes = await FetchMostRecentAscending(
            _dailyShortVolumeRepository.GetHistoryByStock(stock).AsNoTracking(),
            d => d.Date,
            90
        );
        var primarySplits = await LoadPrimarySeriesSplits(stock);
        foreach (var row in shortVolumes)
        {
            var factor = SplitAdjustment.ShareCountFactor(row.Date, primarySplits);
            if (factor == 1m)
                continue;
            row.ShortVolume = SplitAdjustment.AdjustShareCount(row.ShortVolume, factor);
            row.ShortExemptVolume = SplitAdjustment.AdjustShareCount(row.ShortExemptVolume, factor);
            // TotalVolume restates by the same factor, so the short-of-total ratio stays
            // exactly as filed (same-observation ratios are split-invariant).
            row.TotalVolume = SplitAdjustment.AdjustShareCount(row.TotalVolume, factor);
        }
        return new ShortVolumeTabViewModel
        {
            ShortVolumes = shortVolumes,
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
        };
    }

    public async Task<ShortInterestTabViewModel> LoadShortInterestTab(EquityIssuer stock)
    {
        var shortInterests = await FetchMostRecentAscending(
            _shortInterestRepository.GetHistoryByStock(stock).AsNoTracking(),
            s => s.SettlementDate,
            24
        );
        var primarySplits = await LoadPrimarySeriesSplits(stock);
        foreach (var row in shortInterests)
        {
            var factor = SplitAdjustment.ShareCountFactor(row.SettlementDate, primarySplits);
            if (factor == 1m)
                continue;
            row.CurrentShortPosition = SplitAdjustment.AdjustShareCount(
                row.CurrentShortPosition,
                factor
            );
            row.PreviousShortPosition = SplitAdjustment.AdjustShareCount(
                row.PreviousShortPosition,
                factor
            );
            row.ChangeInShortPosition = SplitAdjustment.AdjustShareCount(
                row.ChangeInShortPosition,
                factor
            );
            // ADV restates with the position so the stored DaysToCover (position ÷ ADV, a
            // same-observation ratio) stays consistent with both printed magnitudes.
            if (row.AverageDailyVolume.HasValue)
                row.AverageDailyVolume = SplitAdjustment.AdjustShareCount(
                    row.AverageDailyVolume.Value,
                    factor
                );
        }
        return new ShortInterestTabViewModel
        {
            ShortInterests = shortInterests,
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
        };
    }

    // FINRA report magnitudes belong to the stock's PRIMARY listed series, so restatement
    // uses only splits attributed to that exact series (a sibling share class's split must
    // never rescale them).
    private async Task<List<StockSplit>> LoadPrimarySeriesSplits(EquityIssuer stock) =>
        ShareCountSplitScope.ForListedSeries(
            await LoadEffectiveSplits(stock),
            UsEquityDirectory.MainLine(stock).Ticker,
            UsEquityDirectory.MainLine(stock).Ticker
        );

    public async Task<FtdTabViewModel> LoadFtdTab(EquityIssuer stock)
    {
        var ftds = await FetchMostRecentAscending(
            _failToDeliverRepository.GetByStock(stock),
            f => f.SettlementDate,
            90
        );
        return new FtdTabViewModel
        {
            FailsToDeliver = ftds,
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
        };
    }

    // Fetch the most recent N rows from a query in descending order then re-sort
    // ascending in memory so chart consumers downstream get chronological data.
    // OrderBy(orderKey.Compile()) — not List<T>.Reverse() — so ties on the
    // order key keep deterministic ordering matching the EF-side sort.
    private async Task<List<T>> FetchMostRecentAscending<T>(
        IQueryable<T> source,
        Expression<Func<T, DateOnly>> orderKey,
        int take
    )
    {
        if (_minSyncDate is { } minDate)
        {
            var atOrAfterFloor = Expression.Lambda<Func<T, bool>>(
                Expression.GreaterThanOrEqual(orderKey.Body, Expression.Constant(minDate)),
                orderKey.Parameters
            );
            source = source.Where(atOrAfterFloor);
        }
        var rows = await source.TakeMostRecent(orderKey, take).ToListAsync();
        return rows.OrderBy(orderKey.Compile()).ToList();
    }

    // Materialize the most recent RecentRowLimit rows of a query, newest first.
    // Any Include() is applied by the caller before passing the query in.
    private static Task<List<T>> TakeMostRecent<T, TKey>(
        IQueryable<T> source,
        Expression<Func<T, TKey>> orderKey
    ) => source.TakeMostRecent(orderKey, RecentRowLimit).ToListAsync();

    public async Task<DocumentsTabViewModel> LoadDocumentsTab(EquityIssuer stock)
    {
        var documents = await TakeMostRecent(
            _documentRepository.FilterVisible(_documentRepository.GetByIssuerId(stock.Id)),
            d => d.ReportingDate
        );
        return new DocumentsTabViewModel
        {
            Documents = documents,
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
        };
    }

    public async Task<InsiderTradingTabViewModel> LoadInsiderTradingTab(EquityIssuer stock)
    {
        var transactionQuery = _insiderTransactionRepository
            .GetByIssuerIdWithOwner((stock).Id)
            .ExcludeHoldings()
            .ExcludeRepeatedReports();
        if (_minSyncDate is { } minDate)
        {
            transactionQuery = transactionQuery.Where(t => t.TransactionDate >= minDate);
        }
        var transactions = await TakeMostRecent(transactionQuery, t => t.TransactionDate);
        return new InsiderTradingTabViewModel
        {
            Transactions = transactions,
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
        };
    }

    public async Task<ProposedSalesTabViewModel> LoadProposedSalesTab(EquityIssuer stock)
    {
        var filings = await TakeMostRecent(
            _form144FilingRepository.GetByIssuerId((stock).Id),
            f => f.FilingDate
        );
        return new ProposedSalesTabViewModel
        {
            Filings = filings,
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
        };
    }

    public async Task<ExemptOfferingsTabViewModel> LoadExemptOfferingsTab(EquityIssuer stock)
    {
        var filings = await TakeMostRecent(
            _formDFilingRepository.GetByIssuerId((stock).Id),
            f => f.FilingDate
        );
        return new ExemptOfferingsTabViewModel
        {
            Filings = filings,
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
        };
    }

    // Whether the stock has any fund-only filings, used to decide if the
    // Fund Operations (N-CEN) and Fund Holdings (NPORT) tabs are shown at all.
    // Operating companies file neither, so both flags are false for them.
    public async Task<(bool HasFundHoldings, bool HasFundOperations)> LoadFundTabAvailability(
        EquityIssuer stock
    )
    {
        var hasFundHoldings = await _nportFilingRepository.GetByIssuerId(stock.Id).AnyAsync();
        var hasFundOperations = await _nCenFilingRepository.GetByIssuerId((stock).Id).AnyAsync();
        return (hasFundHoldings, hasFundOperations);
    }

    public async Task<FundOperationsTabViewModel> LoadFundOperationsTab(EquityIssuer stock)
    {
        var filings = await TakeMostRecent(
            _nCenFilingRepository.GetByIssuerId((stock).Id).Include(f => f.ServiceProviders),
            f => f.FilingDate
        );
        return new FundOperationsTabViewModel
        {
            Filings = filings,
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
        };
    }

    public async Task<FundHoldingsTabViewModel> LoadFundHoldingsTab(EquityIssuer stock)
    {
        var filing = await _nportFilingRepository
            .GetByIssuerId(stock.Id)
            .OrderByDescending(f => f.FilingDate)
            .FirstOrDefaultAsync();

        if (filing == null)
            return new FundHoldingsTabViewModel
            {
                Ticker = UsEquityDirectory.MainLine(stock).Ticker,
            };

        // NPORT-P reports can carry thousands of positions; show the largest by value and
        // report the full count rather than loading the whole schedule into the page.
        var holdings = await TakeMostRecent(
            _nportFilingRepository.GetHoldings(filing),
            h => h.ValueUsd
        );

        var totalHoldings = await _nportFilingRepository.GetHoldings(filing).CountAsync();

        return new FundHoldingsTabViewModel
        {
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
            Filing = filing,
            Holdings = holdings,
            TotalHoldings = totalHoldings,
        };
    }

    public async Task<CongressionalTradesTabViewModel> LoadCongressionalTradesTab(
        EquityIssuer stock
    )
    {
        IQueryable<Congress.Data.Models.CongressionalTrade> tradeQuery =
            _congressionalTradeRepository.GetByStock(stock).Include(t => t.CongressMember);
        if (_minSyncDate is { } minDate)
        {
            tradeQuery = tradeQuery.Where(t => t.TransactionDate >= minDate);
        }
        var trades = await TakeMostRecent(tradeQuery, t => t.TransactionDate);
        return new CongressionalTradesTabViewModel
        {
            Trades = trades,
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
        };
    }

    public Task<PriceTabViewModel> LoadPriceTab(EquityIssuer stock) =>
        LoadPriceTab(stock, UsEquityDirectory.MainLine(stock).Ticker);

    public async Task<PriceTabViewModel> LoadPriceTab(EquityIssuer stock, string listedTicker)
    {
        var resolvedTicker = SecondaryTickerPolicy.ResolveListedTicker(stock, listedTicker);
        var priceQuery = _dailyStockPriceRepository.GetTradedByStock(stock, resolvedTicker);
        if (_minSyncDate is { } minDate)
        {
            // Clamp the indicators too: derived series (SMA, RSI, MACD) over
            // partial pre-floor data would be just as misleading as the chart.
            priceQuery = priceQuery.Where(p => p.Date >= minDate);
        }
        var prices = await priceQuery.OrderBy(p => p.Date).ToListAsync();

        var closePrices = prices.Select(p => p.Close).ToList();
        var (macdLine, macdSignal, macdHistogram) = TechnicalIndicatorService.ComputeMacd(
            closePrices
        );

        var returns = PriceReturnCalculator.Compute(
            prices.Select(p => p.Date).ToList(),
            closePrices
        );

        var sma50 = TechnicalIndicatorService.ComputeSma(closePrices, 50);
        var sma200 = TechnicalIndicatorService.ComputeSma(closePrices, 200);
        var (streakDays, streakDirection) = TechnicalIndicatorService.CountConsecutiveStreak(
            closePrices
        );

        // Middle band is the 20-bar SMA (already exposed as Sma20), so discard it here.
        var (_, bollingerUpper, bollingerLower) = TechnicalIndicatorService.ComputeBollingerBands(
            closePrices
        );

        return new PriceTabViewModel
        {
            Ticker = resolvedTicker,
            Prices = prices,
            Returns = returns,
            BenchmarkTicker = BenchmarkTicker,
            BenchmarkReturns = await LoadBenchmarkReturns(stock, prices),
            Sma20 = TechnicalIndicatorService.ComputeSma(closePrices, 20),
            Sma50 = sma50,
            Sma200 = sma200,
            Rsi14 = TechnicalIndicatorService.ComputeRsi(closePrices),
            MacdLine = macdLine,
            MacdSignal = macdSignal,
            MacdHistogram = macdHistogram,
            BollingerUpper = bollingerUpper,
            BollingerLower = bollingerLower,
            MaCross = TechnicalIndicatorService.DetectMaCross(sma50, sma200),
            PriceStreakDays = streakDays,
            PriceStreakDirection = streakDirection,
        };
    }

    // Returns for the benchmark (SPY) over the same windows, so the Price tab can
    // show out/under-performance. Null when there's no benchmark to compare against:
    // the stock has no prices, the benchmark isn't tracked, this stock IS the
    // benchmark, or the benchmark has no prices in the lookback window.
    private async Task<PriceReturns> LoadBenchmarkReturns(
        EquityIssuer stock,
        List<EquityDailyStockPrice> stockPrices
    )
    {
        if (stockPrices.Count == 0)
            return null;

        EquityIssuer benchmark = await _commonStockRepository.GetPrimaryUsByTicker(BenchmarkTicker);
        if (benchmark == null || benchmark.Id == stock.Id)
            return null;

        var latestDate = stockPrices[^1].Date;
        var benchmarkPrices = await _dailyStockPriceRepository
            .GetTradedByStock(benchmark, latestDate.AddDays(-BenchmarkLookbackDays), latestDate)
            .OrderBy(p => p.Date)
            .ToListAsync();

        if (benchmarkPrices.Count == 0)
            return null;

        return PriceReturnCalculator.Compute(
            benchmarkPrices.Select(p => p.Date).ToList(),
            benchmarkPrices.Select(p => p.Close).ToList()
        );
    }

    public async Task<FinancialsTabViewModel> LoadFinancialsTab(
        EquityIssuer stock,
        FinancialStatementType statementType,
        int? year,
        SecFiscalPeriod? period
    )
    {
        var availablePeriods = await BuildAvailablePeriods(stock);

        var viewModel = new FinancialsTabViewModel
        {
            Ticker = UsEquityDirectory.MainLine(stock).Ticker,
            StatementType = statementType,
            AvailablePeriods = availablePeriods,
        };

        if (availablePeriods.Count == 0)
            return viewModel;

        // Default to the most recent period; fall back to it when the requested
        // (year, period) is not one the company actually reported.
        var selected =
            availablePeriods.FirstOrDefault(p => p.FiscalYear == year && p.FiscalPeriod == period)
            ?? availablePeriods[0];
        viewModel.SelectedYear = selected.FiscalYear;
        viewModel.SelectedPeriod = selected.FiscalPeriod;

        viewModel.Lines = await BuildStatementLines(
            stock,
            statementType,
            selected.FiscalYear,
            selected.FiscalPeriod
        );

        return viewModel;
    }

    private async Task<List<FinancialsPeriodOption>> BuildAvailablePeriods(EquityIssuer stock)
    {
        // Only periods with an actual STATEMENT fact qualify: filer-extension
        // (Custom) KPI facts also live in the consolidated context now, and a
        // KPI-only (year, period) would otherwise offer a dropdown option whose
        // statement table renders empty.
        var statementLines = Enum.GetValues<FinancialStatementType>()
            .SelectMany(FinancialStatementConcepts.For)
            .ToList();
        var (statementTaxonomies, statementTags) = StatementLineFacts.CollectConceptPairs(
            statementLines
        );
        var statementConceptIds = await _financialConceptRepository
            .GetMatching(statementTaxonomies, statementTags)
            .Select(c => c.Id)
            .ToListAsync();

        // Distinct (year, period) pairs the company actually reported. This is a
        // separate round trip from the per-period fact query below — both are
        // covered by the [CommonStockId, FiscalYear, FiscalPeriod] index, and
        // keeping them separate avoids loading every fact just to list periods.
        var periodKeys = await _financialFactRepository
            .GetConsolidatedByIssuerId(stock.Id)
            .Where(f =>
                statementConceptIds.Contains(f.FinancialConceptId)
                && (
                    f.PeriodType != FactPeriodType.Duration
                    || f.PeriodEnd >= f.PeriodStart
                        && f.PeriodEnd
                            <= f.PeriodStart.AddDays(StatementLineFacts.MaxSupportedDurationDays)
                )
            )
            .Select(f => new { f.FiscalYear, f.FiscalPeriod })
            .Distinct()
            .ToListAsync();

        // SecFiscalPeriod's enum ordinal (FullYear=0, Q1=1…Q4=4) is not
        // chronological — ordering by it would float the annual figure to the
        // wrong end. The 10-K (FullYear) is filed after Q4 and is the canonical
        // annual number, so rank it last within its year; default selection
        // (first option) is then the latest year's annual statement.
        return periodKeys
            .OrderByDescending(p => p.FiscalYear)
            .ThenByDescending(p => ChronologicalRank(p.FiscalPeriod))
            .Select(p => new FinancialsPeriodOption(
                p.FiscalYear,
                p.FiscalPeriod,
                $"FY{FiscalYearLabel.For(p.FiscalYear, stock)} {p.FiscalPeriod.NameForHumans()}"
            ))
            .ToList();
    }

    private async Task<List<FinancialsLineViewModel>> BuildStatementLines(
        EquityIssuer stock,
        FinancialStatementType statementType,
        int fiscalYear,
        SecFiscalPeriod fiscalPeriod
    )
    {
        var statementLines = FinancialStatementConcepts.For(statementType);
        var (taxonomies, tags) = StatementLineFacts.CollectConceptPairs(statementLines);

        var concepts = await _financialConceptRepository.Resolve(taxonomies, tags);
        var conceptIdByKey = concepts.ToDictionary(c => (c.Taxonomy, c.Tag), c => c.Id);
        var conceptIds = concepts.Select(c => c.Id).ToHashSet();

        // A balance sheet is dated where its period's own flows end and loaded at that
        // date from whichever bucket holds it, the same rule as the MCP statement tool;
        // its bucket's latest instant is a stray or the next year's sheet for a filer
        // whose fiscal-year name is not the year it ends in. With no flow to date it by,
        // the bucket-and-anchor path below still applies.
        var balanceSheetDate =
            statementType == FinancialStatementType.BalanceSheet
                ? await BalanceSheetDateResolver.Resolve(
                    _financialFactRepository,
                    _financialConceptRepository,
                    stock,
                    fiscalYear,
                    fiscalPeriod
                )
                : null;

        var facts = balanceSheetDate is { } statedAt
            ? await _financialFactRepository
                .GetConsolidatedByIssuerId(stock.Id)
                .Where(f =>
                    conceptIds.Contains(f.FinancialConceptId)
                    && f.PeriodEnd == statedAt
                    && f.PeriodStart == statedAt
                )
                .ToListAsync()
            : await _financialFactRepository
                .GetConsolidatedByIssuerId(stock.Id)
                .Where(f =>
                    f.FiscalYear == fiscalYear
                    && conceptIds.Contains(f.FinancialConceptId)
                    && (
                        f.PeriodType != FactPeriodType.Duration
                        || f.PeriodEnd >= f.PeriodStart
                            && f.PeriodEnd
                                <= f.PeriodStart.AddDays(
                                    StatementLineFacts.MaxSupportedDurationDays
                                )
                    )
                )
                .ToListAsync();

        var sheets = SingleFilingSheets.None;
        if (
            statementType == FinancialStatementType.BalanceSheet
            && (balanceSheetDate ?? SingleFilingSheetFacts.DateOf(facts, fiscalPeriod))
                is { } sheetDate
        )
        {
            sheets = await SingleFilingSheetFacts.Load(
                _financialFactRepository,
                _financialConceptRepository,
                [stock.Id],
                sheetDate
            );
            if (balanceSheetDate == null)
                facts = await SingleFilingSheetFacts.WithOtherStamps(
                    _financialFactRepository,
                    sheets,
                    stock.Id,
                    facts,
                    sheetDate,
                    fiscalYear,
                    fiscalPeriod,
                    conceptIds
                );
        }
        // Depreciation and amortization reads as the issuer's whole history folds it, the same
        // figure the MCP statement tool shows (DepreciationTotal).
        if (statementLines.Any(line => DepreciationTotal.IsFamily(line.Concepts)))
            facts = await DepreciationTotalFacts.ForStatement(
                _financialFactRepository,
                _financialConceptRepository,
                stock.Id,
                facts,
                fiscalYear,
                financialConceptAnchorRepository: _financialConceptAnchorRepository,
                financialConceptCalculationRepository: _financialConceptCalculationRepository
            );
        // A line with an anchored stand-in reads it, labelled, where its own concepts state nothing, the figure
        // the MCP statement tool shows (AnchoredStandIn).
        foreach (
            var standIn in AnchoredStandIns.All.Where(s =>
                statementLines.Any(line => s.IsFamily(line.Concepts))
                && AnchoredStandInFacts.CanLoad(
                    s,
                    _financialConceptAnchorRepository,
                    _standInSources
                )
            )
        )
            facts = await AnchoredStandInFacts.ForStatement(
                standIn,
                _financialFactRepository,
                _financialConceptRepository,
                _financialConceptAnchorRepository,
                stock.Id,
                facts,
                fiscalYear,
                balanceSheetDate: balanceSheetDate,
                sources: _standInSources,
                financialConceptCalculationRepository: _financialConceptCalculationRepository
            );
        // Diluted EPS reads a continuing operations' figure where its filing proves it the whole, the
        // figure the fact series shows for the period (ContinuingOperationsEps).
        if (statementLines.Any(line => ContinuingOperationsEps.IsFamily(line.Concepts)))
            facts = await ContinuingOperationsEpsFacts.ForStatement(
                _financialFactRepository,
                _financialConceptRepository,
                stock.Id,
                facts,
                fiscalYear,
                conceptIdByKey
            );
        // Revenue reads the total its filing proves where a part is tagged above it, the figure the MCP
        // statement tool shows (RevenueTotalProof).
        List<FinancialFact> bankRevenue = null;
        BankTopLineFacts.Components bank = null;
        if (statementLines.Any(line => BankTopLine.IsRevenue(line.Concepts)))
        {
            facts = (
                await RevenueTotalFacts.Load(
                    _revenueTotalsOptIn,
                    _financialFactRepository,
                    _financialConceptRepository,
                    [stock.Id]
                )
            ).Read(facts);
            bank = await BankTopLineFacts.Load(
                _financialFactRepository,
                _financialConceptRepository,
                stock.Id
            );
            if (bank.StatesBothParts || bank.Proof != BankSumProof.None)
                bankRevenue = await BankRevenueSeries.Read(
                    _financialFactRepository,
                    bank,
                    concepts,
                    await RevenueTotalFacts.LoadAlias(
                        _revenueTotalsOptIn,
                        _financialFactRepository,
                        _financialConceptRepository,
                        [stock.Id]
                    ),
                    stock.Id,
                    firstFiled: null,
                    yearsFromReports: stock.FiscalYearsFromReports
                );
        }
        // A foreign filer's owners' profit tagged with the opposite sign reads the sign its filing
        // proves, as the MCP statement tool reads it (OwnersProfitSign).
        if (
            statementLines.FirstOrDefault(line => OwnersProfitSign.IsNetIncome(line.Concepts)) is
            { } netIncomeLine
        )
            facts = (
                await OwnersProfitSignFacts.Read(
                    _financialFactRepository,
                    _financialConceptRepository,
                    [stock.Id],
                    facts,
                    netIncomeLine
                        .Concepts.Where(concept =>
                            conceptIdByKey.ContainsKey((concept.Taxonomy, concept.Tag))
                        )
                        .Select(concept => conceptIdByKey[(concept.Taxonomy, concept.Tag)])
                        .ToHashSet()
                )
            ).Facts;
        // A cost of revenue tagged below zero reads the sign its own filing proves (CostSign).
        if (
            statementLines.FirstOrDefault(line => CostSign.IsCostOfRevenue(line.Concepts)) is
            { } costLine
        )
            facts = (
                await CostSignFacts.Read(
                    _financialFactRepository,
                    _financialConceptRepository,
                    stock.Id,
                    facts,
                    costLine
                        .Concepts.Where(concept =>
                            conceptIdByKey.ContainsKey((concept.Taxonomy, concept.Tag))
                        )
                        .Select(concept => conceptIdByKey[(concept.Taxonomy, concept.Tag)])
                        .ToHashSet()
                )
            ).Facts;
        // A bank's net interest income tagged with gross interest reads the normalized figure
        // (NormalizedNetInterestIncome); reuses the already-loaded BankSumProof when available.
        var normalizedNetInterest = NormalizedNetInterestIncome.Unchanged(facts);
        if (
            statementLines.FirstOrDefault(line =>
                NormalizedNetInterestIncome.IsNetInterestIncome(line.Concepts)
            ) is
            { } netInterestLine
        )
        {
            var netInterestConceptIds = netInterestLine
                .Concepts.Where(concept =>
                    conceptIdByKey.ContainsKey((concept.Taxonomy, concept.Tag))
                )
                .Select(concept => conceptIdByKey[(concept.Taxonomy, concept.Tag)])
                .ToHashSet();
            normalizedNetInterest =
                bank != null
                    ? NormalizedNetInterestIncome.Read(facts, bank.Proof, netInterestConceptIds)
                    : await NormalizedNetInterestIncomeFacts.Read(
                        _financialFactRepository,
                        [stock.Id],
                        facts,
                        netInterestConceptIds
                    );
            facts = normalizedNetInterest.Facts;
        }

        if (statementType != FinancialStatementType.BalanceSheet)
        {
            var rejectNegativeConceptIds = StatementQuarterDerivation.GetNonNegativeConceptIds(
                statementLines,
                conceptIdByKey
            );
            var cashFlowIds = OperatingCashFlowQuarterEvidence.ConceptIds(conceptIdByKey);
            facts = normalizedNetInterest.FilterDerived(
                StatementQuarterDerivation
                    .AppendDerived(
                        facts,
                        rejectNegativeConceptIds,
                        cashFlowIds,
                        await OperatingCashFlowQuarterFacts.NextYearWitnesses(
                            _financialFactRepository,
                            stock.Id,
                            cashFlowIds,
                            fiscalYear,
                            fiscalPeriod,
                            facts
                        )
                    )
                    .ToList()
            );
        }
        if (balanceSheetDate == null)
            facts = facts.Where(f => f.FiscalPeriod == fiscalPeriod).ToList();
        // Consolidated facts only (GetConsolidatedByStock above), so the latest conforming
        // span is already the entity's own measured endpoint and no balance-sheet date can
        // move the anchor — proved in StatementLineFactsAnchorTests. A balance sheet loaded
        // by its date already shares one; the anchor is a no-op there.
        facts = StatementLineFacts.AnchorToLatestPeriodEnd(
            facts,
            fiscalPeriod,
            reportedPeriodEnds: []
        );
        // A later filing that restates some lines leaves a sheet that no longer balances, so such a date reads one
        // filing (SingleFilingSheets), judged after the folds so a figure they refuse never returns.
        var units = new SeriesUnits(facts);
        facts = sheets.ReadStatement(facts, statementLines, conceptIdByKey, units);

        // The currently-reported fact per concept: span-aware so a quarter never
        // shows the 10-Q's year-to-date figure, latest-ending so a comparative
        // column never stands in for the current one, latest-filed on
        // restatements — the same pick the MCP statement tool applies (#1546).
        var latestByConcept = StatementLineFacts.PickCurrentlyReportedByConcept(
            facts,
            fiscalPeriod,
            units
        );

        // The filer's own face lines the template has no place for (FilerStatementLines), each
        // read for the exact period the lines above show, as the MCP statement tool reads them.
        var filerStatement =
            _reportedStatementRepository == null
                ? null
                : await FilerStatementLineFacts.ForStatement(
                    _financialFactRepository,
                    _financialConceptRepository,
                    _reportedStatementRepository,
                    stock.Id,
                    statementType,
                    fiscalPeriod,
                    statementLines,
                    latestByConcept.Values
                );
        if (filerStatement != null)
        {
            statementLines = filerStatement.Lines;
            foreach (var (key, conceptId) in filerStatement.ConceptIdByKey)
            {
                conceptIdByKey.TryAdd(key, conceptId);
            }
            foreach (var (conceptId, fact) in filerStatement.Facts)
            {
                latestByConcept.TryAdd(conceptId, fact);
            }
        }

        // The catalog is deliberately broad (71 lines across sectors); lines
        // whose concepts the company has NEVER reported are hidden entirely,
        // while a line reported in other periods keeps its dash for this one.
        var everReportedConceptIds = (
            await _financialFactRepository
                .GetConsolidatedByIssuerId(stock.Id)
                .Where(f =>
                    conceptIds.Contains(f.FinancialConceptId)
                    && (
                        f.PeriodType != FactPeriodType.Duration
                        || f.PeriodEnd >= f.PeriodStart
                            && f.PeriodEnd
                                <= f.PeriodStart.AddDays(
                                    StatementLineFacts.MaxSupportedDurationDays
                                )
                    )
                )
                .Select(f => f.FinancialConceptId)
                .Distinct()
                .ToListAsync()
        ).ToHashSet();

        var statementEnd = latestByConcept
            .Values.Where(f => f.PeriodType == FactPeriodType.Duration)
            .Max(f => (DateOnly?)f.PeriodEnd);
        var resolvedRevenue = bankRevenue?.Find(f =>
            f.FiscalYear == fiscalYear
            && f.FiscalPeriod == fiscalPeriod
            && f.PeriodEnd == statementEnd
        );
        // The series can leave an exact net quarter empty beside a before-interest year.
        // Use the separately confirmed quarter only when both of its spans match the statement.
        if (resolvedRevenue == null && bankRevenue != null && statementEnd != null)
        {
            var standalone = bank.ReadQuartersOnAnotherBasis(bankRevenue)
                .Where(quarter =>
                    quarter.Revenue.FiscalYear == fiscalYear
                    && quarter.Revenue.FiscalPeriod == fiscalPeriod
                    && quarter.Revenue.PeriodEnd == statementEnd
                    && !bank.Proof.NeedsTwoReports(quarter.Revenue)
                    && MatchesStatementSpan(quarter.NetInterestIncome)
                    && MatchesStatementSpan(quarter.NoninterestIncome)
                )
                .Take(2)
                .ToList();
            if (standalone is [var quarter])
                resolvedRevenue = quarter.Revenue;
        }

        bool MatchesStatementSpan(FinancialFact part) =>
            latestByConcept.GetValueOrDefault(part.FinancialConceptId) is { } shown
            && !StatementQuarterDerivation.IsDerived(shown)
            && !NormalizedNetInterestIncome.IsDerived(shown)
            && shown.Unit == part.Unit
            && shown.PeriodStart == part.PeriodStart
            && shown.PeriodEnd == part.PeriodEnd;

        FinancialFact Pick(StatementLine line) =>
            bankRevenue != null && BankTopLine.IsRevenue(line.Concepts)
                ? resolvedRevenue
                : StatementLineFacts.PickFact(line, conceptIdByKey, latestByConcept);

        return statementLines
            // A line never reported under its own concepts still shows where its parts sum.
            .Where(line =>
                StatementLineFacts.IsEverReported(line, conceptIdByKey, everReportedConceptIds)
                || Pick(line) != null
            )
            .Select(line =>
            {
                var row = new FinancialsLineViewModel
                {
                    Label = line.Label,
                    OffStatement = line.IsOffStatement,
                };
                var fact = Pick(line);
                if (fact != null)
                {
                    row.Label = EsefLineLabels.For(line, fact, conceptIdByKey);
                    row.HasValue = true;
                    row.Value = fact.Value;
                    row.Unit = fact.Unit;
                    row.PeriodEnd = fact.PeriodEnd;
                    row.Form = fact.Form?.DisplayName;
                    row.FiledDate = fact.FiledDate;
                    row.Calculated = NormalizedNetInterestIncome.IsDerived(fact);
                    row.Derived = !row.Calculated && StatementQuarterDerivation.IsDerived(fact);
                    row.CalculationNote =
                        NormalizedNetInterestIncome.IsAnnualPartitionCalculation(fact)
                            ? NormalizedNetInterestIncome.AnnualPartitionNote
                        : row.Calculated ? NormalizedNetInterestIncome.DerivedNote
                        : null;
                    row.Summed = DepreciationTotal.IsSum(fact);
                    row.WithImpairment = DepreciationTotal.IsImpairmentInclusive(fact);
                    row.StandIn = AnchoredStandIns.LabelOf(fact);
                }
                return row;
            })
            .ToList();
    }

    // Chronological order within a fiscal year: Q1 < Q2 < Q3 < Q4 < FullYear.
    private static int ChronologicalRank(SecFiscalPeriod period) =>
        period switch
        {
            SecFiscalPeriod.Q1 => 1,
            SecFiscalPeriod.Q2 => 2,
            SecFiscalPeriod.Q3 => 3,
            SecFiscalPeriod.Q4 => 4,
            SecFiscalPeriod.FullYear => 5,
            _ => 0,
        };

    public Task<KeyMetricsViewModel> LoadKeyMetrics(EquityIssuer stock) =>
        LoadKeyMetrics(stock, UsEquityDirectory.MainLine(stock).Ticker);

    public async Task<KeyMetricsViewModel> LoadKeyMetrics(EquityIssuer stock, string listedTicker)
    {
        var vm = new KeyMetricsViewModel
        {
            MarketCapitalization = UsEquityDirectory.DollarMarketCapitalization(stock),
        };
        var resolvedTicker = SecondaryTickerPolicy.ResolveListedTicker(stock, listedTicker);

        var recentPrices = await _dailyStockPriceRepository
            .GetTradedByStock(stock, resolvedTicker)
            .OrderByDescending(p => p.Date)
            .Take(252)
            .ToListAsync();

        if (recentPrices.Count > 0)
        {
            vm.LatestClose = recentPrices[0].Close;
            vm.High52Week = recentPrices.Max(p => p.High);
            vm.Low52Week = recentPrices.Min(p => p.Low);
        }

        // SEC EPS facts belong to the filer's primary share basis. Keep the secondary listing's
        // exact price/range, but never combine it with primary-only per-share fundamentals.
        if (
            !string.Equals(
                resolvedTicker,
                UsEquityDirectory.MainLine(stock).Ticker,
                StringComparison.Ordinal
            )
        )
            return vm;

        var epsConcept = await _financialConceptRepository
            .GetMatching([FactTaxonomy.UsGaap], ["EarningsPerShareDiluted"])
            .Select(c => c.Id)
            .FirstOrDefaultAsync();

        if (epsConcept != Guid.Empty)
        {
            // The annual bucket also holds a discrete fourth quarter and comparative years under a
            // later filing's stamp, so the year is picked by its own span and end date. Only a
            // dollar figure can sit under the tile's "$" and beside a dollar close.
            var epsFact = (
                await _financialFactRepository
                    .GetConsolidatedByIssuerId(stock.Id)
                    .Where(f =>
                        f.FinancialConceptId == epsConcept
                        && f.FiscalPeriod == SecFiscalPeriod.FullYear
                        && f.Unit == UsDollarsPerShare
                    )
                    .ToListAsync()
            )
                .Where(f =>
                    f.PeriodEnd.DayNumber - f.PeriodStart.DayNumber
                        is >= FiscalPeriodSpanDays.MinAnnual
                            and <= FiscalPeriodSpanDays.MaxAnnual
                )
                .OrderByDescending(f => f.PeriodEnd)
                .ThenByDescending(f => f.FiledDate)
                .FirstOrDefault();

            if (epsFact != null)
            {
                // A filing states per-share figures on its filing date's share basis; the close is
                // on today's.
                var eps = FactSplitBasis
                    .Restate(
                        epsFact,
                        FactSplitKind.PerShare,
                        await LoadEffectiveSplits(stock),
                        UsEquityDirectory.MainLine(stock).Id
                    )
                    .Value;
                vm.EpsDiluted = eps;
                // A loss has no multiple, and a 20-F or 40-F states earnings per ordinary share
                // while the listing may be a receipt for several.
                if (
                    vm.LatestClose.HasValue
                    && eps > 0
                    && !ForeignAnnualForms.Contains(epsFact.Form)
                )
                    vm.PeRatio = Math.Round(vm.LatestClose.Value / eps, 2);
            }
        }

        return vm;
    }

    public async Task<HolderDetailViewModel> LoadHolderDetail(
        EquityIssuer stock,
        InstitutionalHolder holder
    )
    {
        // The whole 13F history, so the oldest row shown still finds its earlier quarter. A
        // Schedule 13D/G row carries an event date, not a quarter. AsNoTracking: rows are mutated
        // below for display and must never flush back.
        var history = await _institutionalHoldingRepository
            .Get13FHistoryByStock(stock)
            .Where(h => h.InstitutionalHolderId == holder.Id)
            .OrderByDescending(h => h.ReportDate)
            .ThenBy(h => h.ListedTicker)
            .ThenBy(h => h.ShareType)
            .ThenBy(h => h.OptionType)
            .AsNoTracking()
            .ToListAsync();

        // Restate every quarter's count onto today's split basis so the position-over-time
        // chart is continuous across a split and the quarter-over-quarter change compares
        // like with like (as filed, an unchanged position reads as a 10x jump across a
        // 10:1 forward split). Values stay as filed, and so does a principal amount.
        var effectiveSplits = await LoadEffectiveSplits(stock);
        if (effectiveSplits.Count > 0)
        {
            foreach (var holding in history.Where(h => h.ShareType == ShareType.Shares))
                holding.Shares = HoldingShareRestatement.RestateToToday(
                    holding,
                    effectiveSplits,
                    UsEquityDirectory.MainLine(stock).Ticker
                );
        }

        return new HolderDetailViewModel
        {
            Stock = stock,
            Holder = holder,
            HolderType = await _institutionalHolderRepository.GetEntityType(holder),
            Holdings = NewestWholeQuarters(history, HolderDetailViewModel.MaxRows),
            ChangePercent = HolderHistoryChange.PercentByRow(history),
        };
    }

    // The newest rows up to the cap, ending on a whole quarter: a quarter cut part-way would
    // show some of its lines and chart a position smaller than the one held.
    public static List<InstitutionalHolding> NewestWholeQuarters(
        List<InstitutionalHolding> newestFirst,
        int maxRows
    )
    {
        if (newestFirst.Count <= maxRows)
            return newestFirst;
        var cutQuarter = newestFirst[maxRows].ReportDate;
        var whole = newestFirst.Take(maxRows).Where(h => h.ReportDate != cutQuarter).ToList();
        // The newest quarter alone can pass the cap (a trust held across many of its funds); it
        // is shown whole rather than not at all.
        return whole.Count > 0
            ? whole
            : newestFirst.Where(h => h.ReportDate == cutQuarter).ToList();
    }

    // Stamp each holder's first-owned quarter for this stock via one batched lookup.
    private async Task ApplyQuarterFirstOwned(
        EquityIssuer stock,
        List<HolderPositionChange> changes
    )
    {
        var holderIds = changes.Select(h => h.InstitutionalHolderId).Distinct().ToList();
        var firstOwned = await _institutionalHoldingRepository
            .GetFirstOwnedQuarters(stock, holderIds)
            .ToDictionaryAsync(kv => kv.Key, kv => kv.Value);
        foreach (var change in changes)
        {
            if (firstOwned.TryGetValue(change.InstitutionalHolderId, out var quarter))
                change.QuarterFirstOwned = quarter;
        }
    }

    private Task<List<InstitutionalHolding>> LoadHoldingsByStockWithHolder(
        EquityIssuer stock,
        DateOnly reportDate
    ) => _institutionalHoldingRepository.Get13FByStockWithHolder(stock, reportDate).ToListAsync();

    // Report dates for the holdings tab, newest first, clamped to the sync
    // floor: quarters before it hold partial filings, so their dates must not
    // appear in the selector, the stats, or the combined view's quarter pair.
    private async Task<List<DateOnly>> LoadClampedReportDates(EquityIssuer stock)
    {
        IEnumerable<DateOnly> dates =
            await _institutionalHoldingRepository.Get13FReportDatesByStockSnapshotBacked(stock);
        if (_minSyncDate is { } minDate)
        {
            dates = dates.Where(d => d >= minDate);
        }
        return dates.ToList();
    }

    // Mirrors the header-stat semantics per report date: common shares summed over every
    // share class, holders counted distinct over every leg — so the trend's
    // latest point matches the stats shown for the latest quarter.
    private async Task<List<OwnershipTrendPoint>> LoadOwnershipTrend(EquityIssuer stock)
    {
        var snapshotActivity =
            await _institutionalHoldingRepository.GetStockActivitySnapshotsByStockSnapshotBacked(
                stock
            );
        if (_marketActivityShareRestater != null)
            await _marketActivityShareRestater.RestateStockActivity(stock, snapshotActivity);
        IEnumerable<StockQuarterlyActivity> activity = snapshotActivity;
        if (_minSyncDate is { } trendFloor)
        {
            activity = activity.Where(a => a.ReportDate >= trendFloor);
        }
        var points = activity
            .Where(a => a.CurrentFilerCount > 0)
            .OrderBy(a => a.ReportDate)
            .Select(a => new OwnershipTrendPoint
            {
                ReportDate = a.ReportDate,
                TotalShares = a.CurrentShares,
                HolderCount = a.CurrentFilerCount,
            })
            .ToList();

        return points;
    }

    // Narrow the Sold-Out filter to only holders who were in the previous
    // quarter but are absent from the current quarter for this stock. The
    // old query fetched ALL distinct filers market-wide for the quarter —
    // millions of rows — just to build a HashSet. We only need to know
    // whether each "gap" holder filed any 13F this quarter at all.
    private async Task<HashSet<Guid>> GetFilersWithCurrentQuarterFilings(
        List<InstitutionalHolding> allCurrent,
        List<InstitutionalHolding> allPrevious,
        DateOnly selectedDate
    )
    {
        var currentHolderIds = allCurrent.Select(h => h.InstitutionalHolderId).ToHashSet();
        var previousOnlyHolderIds = allPrevious
            .Select(h => h.InstitutionalHolderId)
            .Where(id => !currentHolderIds.Contains(id))
            .Distinct()
            .ToList();

        if (previousOnlyHolderIds.Count == 0)
            return [];

        return (
            await _institutionalHoldingRepository
                .GetFiledHolderIdsAmong(selectedDate, previousOnlyHolderIds)
                .ToListAsync()
        ).ToHashSet();
    }

    // Current holders without a prior row for this stock that filed a 13F for the prior quarter:
    // only their missing prior position proves an entry. A stock's first quarter compares against
    // the calendar quarter before it.
    private async Task<HashSet<Guid>> GetFilersWithPreviousQuarterFilings(
        List<InstitutionalHolding> allCurrent,
        List<InstitutionalHolding> allPrevious,
        DateOnly previousDate
    )
    {
        var previousHolderIds = allPrevious.Select(h => h.InstitutionalHolderId).ToHashSet();
        var currentOnlyHolderIds = allCurrent
            .Select(h => h.InstitutionalHolderId)
            .Where(id => !previousHolderIds.Contains(id))
            .Distinct()
            .ToList();

        if (currentOnlyHolderIds.Count == 0)
            return [];

        return (
            await _institutionalHoldingRepository
                .GetFiledHolderIdsAmong(previousDate, currentOnlyHolderIds)
                .ToListAsync()
        ).ToHashSet();
    }
}
