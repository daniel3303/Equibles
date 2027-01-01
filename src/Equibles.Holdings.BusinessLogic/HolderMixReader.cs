using System.Globalization;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories.Models;
using Equibles.Core.AutoWiring;
using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Holdings.BusinessLogic.Advisers;
using Equibles.Holdings.BusinessLogic.Intelligence;
using Equibles.Holdings.BusinessLogic.Intelligence.Models;
using Equibles.Holdings.BusinessLogic.Signals;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>
/// Reads a stock's holder mix from its 13F rows: one stock-scoped read of the quarters, the same
/// like-for-like comparison the ownership history uses, and each holder's profile and measurements.
/// </summary>
[Service]
public class HolderMixReader
{
    public const int DefaultPeriods = 4;
    public const int MaxPeriods = 12;

    private readonly InstitutionalHoldingRepository _holdingRepository;
    private readonly InstitutionalHolderRepository _holderRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly StockCombinedQuarterService _combinedQuarterService;
    private readonly HoldingsCorpusCoverage _corpusCoverage;
    private readonly IMemoryCache _memoryCache;
    private readonly QuarterFilersReader _quarterFilers;

    public HolderMixReader(
        InstitutionalHoldingRepository holdingRepository,
        InstitutionalHolderRepository holderRepository,
        StockSplitRepository stockSplitRepository,
        StockCombinedQuarterService combinedQuarterService,
        HoldingsCorpusCoverage corpusCoverage,
        IMemoryCache memoryCache = null,
        QuarterFilersReader quarterFilers = null
    )
    {
        _holdingRepository = holdingRepository;
        _holderRepository = holderRepository;
        _stockSplitRepository = stockSplitRepository;
        _combinedQuarterService = combinedQuarterService;
        _corpusCoverage = corpusCoverage;
        _memoryCache = memoryCache;
        _quarterFilers = quarterFilers ?? new QuarterFilersReader(holdingRepository);
    }

    /// <summary>
    /// The mix of the listing's last <paramref name="periods"/> calendar quarters ending at its
    /// newest 13F report date, each compared with the quarter before. An ETF series or sibling
    /// class reads its exact listing; a primary stock's open quarter reads as the combined view.
    /// A <paramref name="line"/> named by its ID keeps to its own quarters.
    /// </summary>
    public async Task<HolderMixHistory> ReadRecent(
        EquityIssuer stock,
        string requestedTicker,
        int periods = DefaultPeriods,
        CancellationToken cancellationToken = default,
        NamedUsLine line = null
    )
    {
        var listedTicker = SecondaryTickerPolicy.ResolveListedTicker(stock, requestedTicker);
        var exactListing = SecondaryTickerPolicy.RequiresExactListingScope(stock, listedTicker);
        line = HoldingsLineScope.Bounding(line, listedTicker, exactListing);
        var reportDates = exactListing
            ? await _holdingRepository.Get13FReportDatesByListingSnapshotBacked(
                stock,
                listedTicker,
                cancellationToken
            )
            : await _holdingRepository.Get13FReportDatesByStockSnapshotBacked(
                stock,
                cancellationToken
            );
        reportDates = HoldingsLineScope.Dates(line, reportDates);
        if (reportDates.Count == 0)
            return new HolderMixHistory
            {
                ListedTicker = listedTicker,
                ExactListing = exactListing,
                Unavailable = $"No institutional holdings data available for {requestedTicker}.",
            };

        var eligibleDates = (
            line == null
                ? StockCombinedQuarterService.UpToDelisting(stock, reportDates)
                : reportDates
        )
            .OrderByDescending(date => date)
            .ToList();
        var newest = eligibleDates[0];
        var dates = new List<DateOnly> { newest };
        while (
            dates.Count <= Math.Clamp(periods, 1, MaxPeriods)
            && HoldingsCorpusCoverage.PreviousQuarterEnd(dates[^1])
                >= _corpusCoverage.CoverageStartDate
            && line?.Days.HoldsAlone(HoldingsCorpusCoverage.PreviousQuarterEnd(dates[^1])) != false
        )
            dates.Add(HoldingsCorpusCoverage.PreviousQuarterEnd(dates[^1]));
        if (dates.Count < 2)
            return new HolderMixHistory
            {
                ListedTicker = listedTicker,
                ExactListing = exactListing,
                Unavailable =
                    $"No quarter of {requestedTicker} before {newest:yyyy-MM-dd} is covered, so its holder mix has no comparison yet.",
            };

        // Carry-forward is filer-wide, so only a company's primary stock reads the combined view.
        // Resolve the filing window directly from the report-date spine already loaded above
        // instead of re-querying Get13FReportDatesByStockSnapshotBacked through _combinedQuarterService.
        var isPrimary = string.Equals(
            listedTicker,
            UsEquityDirectory.MainLine(stock).Ticker,
            StringComparison.OrdinalIgnoreCase
        );
        var combinedDate =
            isPrimary
            && !exactListing
            && eligibleDates.Count >= 2
            && CombinedQuarterHelper.IsFilingWindowOpen(newest)
                ? newest
                : (DateOnly?)null;
        var splits = HoldingsLineScope.Splits(
            line,
            await _stockSplitRepository
                .GetEffectiveByStock(stock.Id, DateOnly.FromDateTime(DateTime.UtcNow))
                .AsNoTracking()
                .ToListAsync(cancellationToken)
        );
        var quarters = await Read(
            stock,
            dates,
            splits,
            exactListing ? listedTicker : null,
            combinedDate,
            cancellationToken
        );
        return new HolderMixHistory
        {
            ListedTicker = listedTicker,
            ExactListing = exactListing,
            Quarters = quarters,
            CarriedFrom = quarters.LastOrDefault() is { IsCombined: true } latest
                ? HoldingsCorpusCoverage.PreviousQuarterEnd(latest.ReportDate)
                : null,
        };
    }

    /// <summary>
    /// The mix of every date but the oldest, which serves only as the first comparison. Share
    /// counts are restated to today's split basis per listing.
    /// </summary>
    /// <param name="listedTicker">An exact listing to read, or null for every class of the stock.</param>
    /// <param name="combinedReportDate">The open quarter shown as the combined view, if any.</param>
    public async Task<List<HolderMixQuarter>> Read(
        EquityIssuer stock,
        IReadOnlyList<DateOnly> dates,
        IReadOnlyList<StockSplit> splits,
        string listedTicker = null,
        DateOnly? combinedReportDate = null,
        CancellationToken cancellationToken = default
    )
    {
        var ordered = dates.Distinct().Order().ToArray();
        if (ordered.Length < 2)
            return [];
        var holdings =
            listedTicker == null
                ? _holdingRepository.Get13FHistoryByStock(stock)
                : _holdingRepository.Get13FHistoryByListing(stock, listedTicker);
        var rows = await holdings
            .Where(h => ordered.Contains(h.ReportDate))
            .GroupBy(h => new
            {
                h.ReportDate,
                h.InstitutionalHolderId,
                h.ListedTicker,
                h.ShareType,
                h.OptionType,
            })
            .Select(g => new
            {
                g.Key.ReportDate,
                g.Key.InstitutionalHolderId,
                g.Key.ListedTicker,
                g.Key.ShareType,
                g.Key.OptionType,
                Shares = g.Sum(h => h.Shares),
                Value = g.Sum(h => h.Value),
            })
            .ToListAsync(cancellationToken);

        // Every row proves its filer held something, as the ownership history counts presence.
        var holdersByDate = rows.GroupBy(row => row.ReportDate)
            .ToDictionary(
                group => group.Key,
                group => group.Select(row => row.InstitutionalHolderId).ToHashSet()
            );
        var comparisons = await HoldingsComparisonCoverage.CompareQuarters(
            _holdingRepository,
            ordered,
            holdersByDate,
            cancellationToken,
            _quarterFilers.Read
        );

        var primaryTicker = UsEquityDirectory.MainLine(stock).Ticker;
        var scopes = rows.Select(row => row.ListedTicker ?? primaryTicker)
            .Distinct()
            .ToDictionary(
                series => series,
                series => ShareCountSplitScope.ForListedSeries(splits, primaryTicker, series)
            );
        // Principal amounts are not shares, so the mix leaves them out.
        var positions = rows.Where(row => row.ShareType == ShareType.Shares)
            .GroupBy(row => (row.ReportDate, row.InstitutionalHolderId))
            .Select(group =>
            {
                long Restated(OptionType? option) =>
                    group
                        .Where(row => row.OptionType == option)
                        .Sum(row =>
                            SplitAdjustment.AdjustShareCount(
                                row.Shares,
                                row.ReportDate,
                                scopes[row.ListedTicker ?? primaryTicker]
                            )
                        );
                long ValueOf(OptionType? option) =>
                    group.Where(row => row.OptionType == option).Sum(row => row.Value);
                return new HolderMixPosition
                {
                    ReportDate = group.Key.ReportDate,
                    InstitutionalHolderId = group.Key.InstitutionalHolderId,
                    Shares = Restated(null),
                    Value = ValueOf(null),
                    CallShares = Restated(OptionType.Call),
                    CallValue = ValueOf(OptionType.Call),
                    PutShares = Restated(OptionType.Put),
                    PutValue = ValueOf(OptionType.Put),
                };
            })
            .ToList();

        // Read the tiny computed-quarter state table once instead of one MAX per quarter; fall
        // back to per-date MAX when no state row exists (e.g. unit tests seeding metrics directly).
        var computedDates = await _holderRepository
            .GetComputedIntelligenceQuarters()
            .AsNoTracking()
            .Select(state => state.ReportDate)
            .OrderByDescending(date => date)
            .ToListAsync(cancellationToken);
        var measuredQuarters = new Dictionary<DateOnly, DateOnly?>();
        foreach (var date in ordered.Skip(1))
        {
            DateOnly? match = null;
            foreach (var computed in computedDates)
            {
                if (computed <= date)
                {
                    match = computed;
                    break;
                }
            }
            measuredQuarters[date] =
                match
                ?? await _holderRepository.GetLatestMetricsReportDate(date, cancellationToken);
        }
        // A successor across a CIK change can hold none of the stock and still take its
        // predecessor's position, so every succession member needs its profile too.
        var holderIds = rows.Select(row => row.InstitutionalHolderId)
            .Concat(
                comparisons.Values.SelectMany(comparison =>
                    comparison.Successions.SelectMany(group =>
                        group.Predecessors.Keys.Concat(group.Successors.Keys)
                    )
                )
            )
            .Distinct()
            .ToList();
        var holderAt = await LoadHolders(
            holderIds,
            ordered.Skip(1).ToList(),
            measuredQuarters.Values.OfType<DateOnly>().Distinct().ToList(),
            cancellationToken
        );

        return HolderMixCalculator.Build(
            ordered,
            positions,
            comparisons,
            measuredQuarters,
            holderAt,
            combinedReportDate
        );
    }

    // Each filer's entity type is current; its client base and private funds come from the Form
    // ADV roster current at each report date, so no quarter borrows a later roster.
    private async Task<Func<Guid, DateOnly, DateOnly?, HolderMixHolder>> LoadHolders(
        List<Guid> holderIds,
        List<DateOnly> reportDates,
        List<DateOnly> measured,
        CancellationToken cancellationToken
    )
    {
        var profiles = await _holderRepository
            .GetProfiles(holderIds)
            .AsNoTracking()
            .Select(profile => new
            {
                profile.InstitutionalHolderId,
                profile.EntityType,
                profile.AdviserCrd,
            })
            .ToDictionaryAsync(profile => profile.InstitutionalHolderId, cancellationToken);
        var crds = AdviserHistory.Crds(profiles.Values.Select(profile => profile.AdviserCrd));
        var adviserLookup = await LoadAdviserMixFacts(crds, reportDates, cancellationToken);
        var metrics = await HolderQuarterlyMetricsCache.LoadByQuarters(
            _holderRepository,
            _memoryCache,
            holderIds,
            measured,
            cancellationToken
        );
        var locations = await _holderRepository
            .GetAll()
            .AsNoTracking()
            .Where(holder => holderIds.Contains(holder.Id))
            .Select(holder => new { holder.Id, holder.StateOrCountry })
            .ToDictionaryAsync(
                holder => holder.Id,
                holder => holder.StateOrCountry,
                cancellationToken
            );

        return (holderId, reportDate, quarter) =>
        {
            var profile = profiles.GetValueOrDefault(holderId);
            HolderQuarterMetricsSummary? measurement =
                quarter is { } date
                && metrics.TryGetValue(date, out var quarterMetrics)
                && quarterMetrics.TryGetValue(holderId, out var found)
                    ? found
                    : null;
            return HolderMixHolder.Of(
                profile == null
                    ? null
                    : ToHolderMixProfile(
                        profile.EntityType,
                        profile.AdviserCrd is { } crd ? adviserLookup(crd, reportDate) : null
                    ),
                measurement?.StyleBand,
                measurement?.TurnoverBand,
                measurement?.HorizonBand,
                measurement?.EquityAum,
                locations.GetValueOrDefault(holderId)
            );
        };
    }

    private static HolderMixProfile ToHolderMixProfile(
        HolderEntityType entityType,
        AdviserMixSnapshot? adviser
    ) =>
        adviser is { } facts
            ? new HolderMixProfile(
                entityType,
                facts.ClientBase,
                facts.AdvisesPrivateFunds,
                facts.PrivateFundFocus
            )
            : new HolderMixProfile(
                entityType,
                HolderClientBase.Unknown,
                null,
                PrivateFundFocus.None
            );

    private async Task<Func<int, DateOnly, AdviserMixSnapshot?>> LoadAdviserMixFacts(
        List<int> crds,
        List<DateOnly> reportDates,
        CancellationToken cancellationToken
    )
    {
        if (crds.Count == 0 || reportDates.Count == 0)
            return (_, _) => null;

        if (_memoryCache == null)
        {
            var direct = await AdviserHistory.FactsAt(
                _holderRepository,
                crds,
                reportDates,
                cancellationToken
            );
            return (crd, date) =>
                direct.TryGetValue((crd, date), out var facts)
                    ? new AdviserMixSnapshot(
                        facts.ClientBase,
                        facts.AdvisesPrivateFunds,
                        facts.PrivateFundFocus
                    )
                    : null;
        }

        var stamp = await _holderRepository.GetFormAdvStamp(cancellationToken);
        var distinctDates = reportDates.Distinct().ToList();
        var byDate = new Dictionary<DateOnly, CachedAdviserMixDate>(distinctDates.Count);
        var missingDates = new List<DateOnly>();
        foreach (var date in distinctDates)
        {
            var key = AdviserMixCacheKey(date, stamp);
            if (_memoryCache.TryGetValue(key, out CachedAdviserMixDate cached))
                byDate[date] = cached;
            else
                missingDates.Add(date);
        }

        if (missingDates.Count > 0)
        {
            var (profiledCrds, loaded) = await AdviserHistory.LoadAllProfiledMixFactsAt(
                _holderRepository,
                missingDates,
                cancellationToken
            );
            foreach (var date in missingDates)
            {
                var entry = new CachedAdviserMixDate(
                    profiledCrds,
                    loaded.GetValueOrDefault(date) ?? []
                );
                _memoryCache.Set(
                    AdviserMixCacheKey(date, stamp),
                    entry,
                    HolderSignalsReader.CacheDuration
                );
                byDate[date] = entry;
            }
        }

        // If a holder's profile was created after a date's cached snapshot, load only those few
        // missing CRDs directly so no newly profiled adviser ever falls back to Unknown.
        Dictionary<(int Crd, DateOnly Date), AdviserMixSnapshot> extras = null;
        foreach (var date in distinctDates)
        {
            var entry = byDate[date];
            var unprofiledInCache = crds.Where(crd => !entry.ProfiledCrds.Contains(crd)).ToList();
            if (unprofiledInCache.Count == 0)
                continue;
            var fallback = await AdviserHistory.FactsAt(
                _holderRepository,
                unprofiledInCache,
                [date],
                cancellationToken
            );
            extras ??= new Dictionary<(int, DateOnly), AdviserMixSnapshot>();
            foreach (var pair in fallback)
            {
                extras[pair.Key] = new AdviserMixSnapshot(
                    pair.Value.ClientBase,
                    pair.Value.AdvisesPrivateFunds,
                    pair.Value.PrivateFundFocus
                );
            }
        }

        return (crd, date) =>
        {
            if (
                byDate.TryGetValue(date, out var entry)
                && entry.Facts.TryGetValue(crd, out var found)
            )
                return found;
            if (extras != null && extras.TryGetValue((crd, date), out var extra))
                return extra;
            return null;
        };
    }

    private static string AdviserMixCacheKey(DateOnly date, string stamp) =>
        string.Create(CultureInfo.InvariantCulture, $"holdings:adviser-mix:{date:O}:{stamp}");

    private sealed record CachedAdviserMixDate(
        HashSet<int> ProfiledCrds,
        Dictionary<int, AdviserMixSnapshot> Facts
    );
}
