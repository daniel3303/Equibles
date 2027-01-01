using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Extensions;
using Equibles.Holdings.Repositories.Models;
using Equibles.Web.Controllers.Abstract;
using Equibles.Web.Extensions;
using Equibles.Web.Services;
using Equibles.Web.ViewModels.Holdings;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Web.Controllers;

public class HoldingsActivityController : BaseController
{
    // A stock needs at least this many current 13F filers to earn a heat-map
    // bubble — fewer than three is noise, not a conviction signal.
    private const int MinHeatMapFilers = 3;

    private readonly InstitutionalHoldingRepository _holdingRepository;
    private readonly AumQuarterlySnapshotRepository _aumSnapshotRepository;
    private readonly SectorQuarterlySnapshotRepository _sectorSnapshotRepository;
    private readonly MarketActivityLoader _marketActivityLoader;
    private readonly DoubleDownBoardLoader _doubleDownBoardLoader;

    public HoldingsActivityController(
        InstitutionalHoldingRepository holdingRepository,
        AumQuarterlySnapshotRepository aumSnapshotRepository,
        SectorQuarterlySnapshotRepository sectorSnapshotRepository,
        MarketActivityLoader marketActivityLoader,
        DoubleDownBoardLoader doubleDownBoardLoader,
        ILogger<HoldingsActivityController> logger
    )
        : base(logger)
    {
        _holdingRepository = holdingRepository;
        _aumSnapshotRepository = aumSnapshotRepository;
        _sectorSnapshotRepository = sectorSnapshotRepository;
        _marketActivityLoader = marketActivityLoader;
        _doubleDownBoardLoader = doubleDownBoardLoader;
    }

    [HttpGet("~/holdings/activity")]
    public async Task<IActionResult> Activity(DateOnly? date, bool combined = false)
    {
        var viewModel = new HoldingsActivityViewModel();
        await LoadRankingQuarters(viewModel, date);
        if (viewModel.IsPendingSelected || viewModel.AvailableDates.Count == 0)
            return View(viewModel);

        ApplyDateSelection(viewModel, date, combined);

        if (!viewModel.PreviousDate.HasValue)
            return View(viewModel);

        var selectedDate = viewModel.SelectedDate;
        var previousDate = viewModel.PreviousDate.Value;

        // Stored rows for a closed quarter or the open window's lane; the live two-quarter
        // aggregation (~30s cold) only runs where nobody ranked yet. Buckets and caps then
        // apply in memory, keeping the shared bucket definitions.
        var (activityRows, churnRows) = await _marketActivityLoader.Load(
            selectedDate,
            previousDate,
            viewModel.IsCombinedSelected
        );
        var movers = activityRows.Where(a => a.DeltaShares != 0);

        var topBuysAgg = movers.TopBuyers().Take(HoldingsActivityViewModel.RowCap).ToList();
        var topSellsAgg = movers.TopSellers().Take(HoldingsActivityViewModel.RowCap).ToList();

        var newPositionsAgg = churnRows
            .NewPositions()
            .Take(HoldingsActivityViewModel.RowCap)
            .ToList();
        var soldOutPositionsAgg = churnRows
            .SoldOutPositions()
            .Take(HoldingsActivityViewModel.RowCap)
            .ToList();

        var labels = await _marketActivityLoader.Label(
            topBuysAgg
                .Concat(topSellsAgg)
                .Select(a => a.Security)
                .Concat(newPositionsAgg.Concat(soldOutPositionsAgg).Select(c => c.Security))
        );

        viewModel.TopBuys = topBuysAgg.Select(a => MapRow(a, labels)).ToList();
        viewModel.TopSells = topSellsAgg.Select(a => MapRow(a, labels)).ToList();
        viewModel.NewPositions = newPositionsAgg.Select(c => MapChurnRow(c, labels)).ToList();
        viewModel.SoldOutPositions = soldOutPositionsAgg
            .Select(c => MapChurnRow(c, labels))
            .ToList();

        return View(viewModel);
    }

    [HttpGet("~/holdings/latest-13f-filings")]
    public async Task<IActionResult> LatestFilings(int page = 1)
    {
        page = Pagination.ClampPage(page);

        var query = _holdingRepository
            .GetRecentFilings()
            .OrderByDescending(f => f.FilingDate)
            .ThenByDescending(f => f.AccessionNumber);

        var totalCount = await query.CountAsync();

        var filings = await query.Page(page, LatestFilingsViewModel.PageSize).ToListAsync();

        // Flag first-time filers for just this page, off the holdings table's
        // (InstitutionalHolderId, ReportDate) index — see MarkNewFilers (#3474).
        await _holdingRepository.MarkNewFilers(filings);

        return View(
            new LatestFilingsViewModel
            {
                Filings = filings,
                Page = page,
                TotalCount = totalCount,
            }
        );
    }

    [HttpGet("~/holdings/13f-statistics")]
    public async Task<IActionResult> Stats()
    {
        // Reads the per-quarter snapshot table that the worker rebuilds on
        // every 13F import (with a daily safety-net pass). The legacy live
        // multi-distinct GROUP BY on InstitutionalHoldings could not finish
        // inside the 30s Npgsql command timeout at production scale.
        var snapshots = await _aumSnapshotRepository
            .GetAll()
            .OrderByDescending(a => a.ReportDate)
            .ToListAsync();

        return View(new StatsDashboardViewModel { Snapshots = snapshots });
    }

    [HttpGet("~/holdings/double-down-report")]
    public async Task<IActionResult> DoubleDown(
        DateOnly? date,
        double? minPct,
        int page = 1,
        bool combined = false
    )
    {
        var reportDates = await LoadAvailableReportDates();

        var threshold = minPct ?? DoubleDownViewModel.DefaultMinPct;
        if (threshold < 0)
            threshold = 0;
        var viewModel = new DoubleDownViewModel
        {
            AvailableDates = reportDates,
            MinPctIncrease = threshold,
            Page = Pagination.ClampPage(page),
        };
        if (reportDates.Count < 2)
            return View(viewModel);

        ApplyDateSelection(viewModel, date, combined);

        if (!viewModel.PreviousDate.HasValue)
            return View(viewModel);

        var selectedDate = viewModel.SelectedDate;
        var previousDate = viewModel.PreviousDate.Value;

        (viewModel.Positions, viewModel.TotalCount) = await _doubleDownBoardLoader.LoadPage(
            selectedDate,
            previousDate,
            threshold,
            viewModel.IsCombinedSelected,
            viewModel.Page,
            DoubleDownViewModel.PageSize
        );

        return View(viewModel);
    }

    [HttpGet("~/holdings/13f-trends")]
    public async Task<IActionResult> Trends()
    {
        // Same snapshot-table reads as /holdings/stats; the legacy live
        // aggregates timed out at production scale.
        var aumSnapshots = await _aumSnapshotRepository
            .GetAll()
            .OrderBy(a => a.ReportDate)
            .ToListAsync();

        var sectorAllocations = await _sectorSnapshotRepository
            .GetAll()
            .OrderBy(s => s.ReportDate)
            .ThenBy(s => s.SectorName)
            .ToListAsync();

        return View(
            new TrendChartsViewModel
            {
                AumSnapshots = aumSnapshots,
                SectorAllocations = sectorAllocations,
            }
        );
    }

    [HttpGet("~/holdings/most-held")]
    public async Task<IActionResult> MostHeld(
        DateOnly? date,
        string sort,
        int page = 1,
        bool combined = false
    )
    {
        var normalizedSort = sort switch
        {
            HoldingsMostHeldViewModel.SortFilersDelta => HoldingsMostHeldViewModel.SortFilersDelta,
            HoldingsMostHeldViewModel.SortValue => HoldingsMostHeldViewModel.SortValue,
            _ => HoldingsMostHeldViewModel.SortFilers,
        };
        var viewModel = new HoldingsMostHeldViewModel
        {
            Sort = normalizedSort,
            Page = Pagination.ClampPage(page),
        };
        await LoadRankingQuarters(viewModel, date);
        if (viewModel.IsPendingSelected || viewModel.AvailableDates.Count == 0)
            return View(viewModel);

        ApplyDateSelection(viewModel, date, combined);

        var selectedDate = viewModel.SelectedDate;

        var (activityRows, _) = await _marketActivityLoader.Load(
            selectedDate,
            viewModel.PreviousDate,
            viewModel.IsCombinedSelected
        );
        var ranking = activityRows.Where(a => a.CurrentFilerCount > 0).ToList();

        viewModel.TotalRows = ranking.Count;
        viewModel.TotalUniverseFilers = await _holdingRepository.Get13FUniverseFilerCount(
            selectedDate,
            viewModel.PreviousDate ?? selectedDate,
            viewModel.IsCombinedSelected
        );

        var ordered = normalizedSort switch
        {
            HoldingsMostHeldViewModel.SortFilersDelta => ranking
                .OrderByDescending(a => a.CurrentFilerCount - a.PreviousFilerCount)
                .ThenByDescending(a => a.CurrentFilerCount),
            HoldingsMostHeldViewModel.SortValue => ranking
                .OrderByDescending(a => a.CurrentValue)
                .ThenByDescending(a => a.CurrentFilerCount),
            _ => ranking
                .OrderByDescending(a => a.CurrentFilerCount)
                .ThenByDescending(a => a.CurrentValue),
        };

        // Funds of one trust tie often, so the order settles before the page is cut.
        var pageRows = ordered
            .ThenBy(a => a.CommonStockId)
            .ThenBy(a => a.EquityListingId)
            .Skip((viewModel.Page - 1) * HoldingsMostHeldViewModel.PageSize)
            .Take(HoldingsMostHeldViewModel.PageSize)
            .ToList();

        var labels = await _marketActivityLoader.Label(pageRows.Select(r => r.Security));

        var universe = viewModel.TotalUniverseFilers;
        viewModel.Rows = pageRows
            .Select(r =>
            {
                var (ticker, name) = ResolveCells(labels, r.Security);
                return new HoldingsMostHeldRow
                {
                    CommonStockId = r.CommonStockId,
                    EquityListingId = r.EquityListingId,
                    Ticker = ticker,
                    Name = name,
                    CurrentFilerCount = r.CurrentFilerCount,
                    PreviousFilerCount = r.PreviousFilerCount,
                    CurrentValue = r.CurrentValue,
                    PreviousValue = r.PreviousValue,
                    PercentOfUniverse = Percentage.Of(r.CurrentFilerCount, universe),
                };
            })
            .ToList();

        return View(viewModel);
    }

    private static HoldingsActivityRow MapChurnRow(
        MarketWideStockChurn churn,
        IReadOnlyDictionary<RankedSecurity, RankedSecurityLabel> labels
    )
    {
        var (ticker, name) = ResolveCells(labels, churn.Security);
        return new HoldingsActivityRow
        {
            CommonStockId = churn.CommonStockId,
            EquityListingId = churn.EquityListingId,
            Ticker = ticker,
            Name = name,
            NewFilerCount = churn.NewFilerCount,
            SoldOutFilerCount = churn.SoldOutFilerCount,
        };
    }

    private static HoldingsActivityRow MapRow(
        MarketWideStockActivity activity,
        IReadOnlyDictionary<RankedSecurity, RankedSecurityLabel> labels
    )
    {
        var (ticker, name) = ResolveCells(labels, activity.Security);
        return new HoldingsActivityRow
        {
            CommonStockId = activity.CommonStockId,
            EquityListingId = activity.EquityListingId,
            Ticker = ticker,
            Name = name,
            DeltaShares = activity.DeltaShares,
            DeltaValue = activity.DeltaValue,
            CurrentFilerCount = activity.CurrentFilerCount,
            PreviousFilerCount = activity.PreviousFilerCount,
        };
    }

    [HttpGet("~/holdings/conviction-heat-map")]
    public async Task<IActionResult> HeatMap(DateOnly? date, bool combined = false)
    {
        var viewModel = new HoldingsHeatMapViewModel();
        await LoadRankingQuarters(viewModel, date);
        if (viewModel.IsPendingSelected || viewModel.AvailableDates.Count < 2)
            return View(viewModel);

        ApplyDateSelection(viewModel, date, combined);

        if (!viewModel.PreviousDate.HasValue)
            return View(viewModel);

        var selectedDate = viewModel.SelectedDate;
        var previousDate = viewModel.PreviousDate.Value;

        var totalFilers = await _holdingRepository.Get13FUniverseFilerCount(
            selectedDate,
            previousDate,
            viewModel.IsCombinedSelected
        );
        viewModel.TotalUniverseFilers = totalFilers;

        var (allActivity, churnRows) = await _marketActivityLoader.Load(
            selectedDate,
            previousDate,
            viewModel.IsCombinedSelected
        );
        var activity = allActivity.Where(a => a.CurrentFilerCount >= MinHeatMapFilers).ToList();
        var churnLookup = churnRows.ToDictionary(c => c.Security);
        var labels = await _marketActivityLoader.Label(activity.Select(a => a.Security));
        var points = activity
            .Select(a =>
            {
                churnLookup.TryGetValue(a.Security, out var churn);
                return BuildHeatMapPoint(a, churn, totalFilers, labels);
            })
            .ToList();

        viewModel.Points = points
            .OrderByDescending(p => p.ConvictionScore)
            .ThenBy(p => p.CommonStockId)
            .ThenBy(p => p.EquityListingId)
            .Take(HoldingsHeatMapViewModel.MaxPoints)
            .ToList();

        return View(viewModel);
    }

    // 13F quarter ends only: including Schedule 13D/G event dates makes the
    // newest "quarter" an arbitrary business day where almost nothing has a
    // holding, so the default selection (and the quarter-over-quarter compare)
    // silently degrades to quarter-vs-single-day.
    private Task<List<DateOnly>> LoadAvailableReportDates() =>
        _holdingRepository.Get13FAvailableReportDatesCached();

    // The quarters the ranking pages offer: a new one joins them once the worker has ranked it.
    private async Task LoadRankingQuarters(QuarterlySelectionViewModel viewModel, DateOnly? date)
    {
        var (dates, pending) = await _holdingRepository.Get13FRankingQuarters();
        viewModel.AvailableDates = dates.ToList();
        viewModel.PendingDate = pending;
        viewModel.IsPendingSelected = pending != null && date == pending;
    }

    private static void ApplyDateSelection(
        QuarterlySelectionViewModel viewModel,
        DateOnly? date,
        bool combined
    )
    {
        var selection = ResolveCombinedDateSelection(date, combined, viewModel.AvailableDates);
        viewModel.IsCombinedAvailable = selection.IsCombinedAvailable;
        viewModel.IsCombinedSelected = selection.IsCombinedSelected;
        viewModel.SelectedDate = selection.SelectedDate;
        viewModel.PreviousDate = selection.PreviousDate;
    }

    private static (
        bool IsCombinedAvailable,
        bool IsCombinedSelected,
        DateOnly SelectedDate,
        DateOnly? PreviousDate
    ) ResolveCombinedDateSelection(DateOnly? date, bool combined, List<DateOnly> reportDates)
    {
        var isCombinedAvailable =
            reportDates.Count >= 2 && CombinedQuarterHelper.IsFilingWindowOpen(reportDates[0]);

        if (combined && isCombinedAvailable)
            return (true, true, reportDates[0], reportDates[1]);

        var (sel, prev) = ResolveSelectedAndPriorDate(date, reportDates);
        return (isCombinedAvailable, false, sel, prev);
    }

    private static (DateOnly Selected, DateOnly? Previous) ResolveSelectedAndPriorDate(
        DateOnly? requested,
        List<DateOnly> reportDates
    )
    {
        var selected = reportDates.ResolveSelectedDateOrFirst(requested);
        return (selected, reportDates.PreviousFrom(selected));
    }

    // A product nothing names shows a dash, never its trust's name.
    private static (string Ticker, string Name) ResolveCells(
        IReadOnlyDictionary<RankedSecurity, RankedSecurityLabel> labels,
        RankedSecurity security
    )
    {
        var label = labels.GetValueOrDefault(security);
        return (label?.Ticker ?? "—", label?.Name ?? "—");
    }

    // The conviction score is the sum of the three component percentages, rounded for display.
    private static HeatMapPoint BuildHeatMapPoint(
        MarketWideStockActivity activity,
        MarketWideStockChurn churn,
        int totalFilers,
        IReadOnlyDictionary<RankedSecurity, RankedSecurityLabel> labels
    )
    {
        var newFilers = churn?.NewFilerCount ?? 0;
        var soldOut = churn?.SoldOutFilerCount ?? 0;

        var netConviction = Percentage.Of(newFilers - soldOut, activity.CurrentFilerCount);
        var retention =
            activity.PreviousFilerCount > 0
                ? (1.0 - (double)soldOut / activity.PreviousFilerCount) * 100.0
                : 0;
        var universePct = Percentage.Of(activity.CurrentFilerCount, totalFilers);
        var score = netConviction + retention + universePct;

        var (ticker, name) = ResolveCells(labels, activity.Security);
        return new HeatMapPoint
        {
            CommonStockId = activity.CommonStockId,
            EquityListingId = activity.EquityListingId,
            Ticker = ticker,
            Name = name,
            CurrentFilerCount = activity.CurrentFilerCount,
            CurrentValue = activity.CurrentValue,
            ConvictionScore = Math.Round(score, 1),
            NetConvictionPct = Math.Round(netConviction, 1),
            RetentionPct = Math.Round(retention, 1),
            UniversePct = Math.Round(universePct, 2),
        };
    }
}
