using System.Globalization;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CorporateActions.Repositories;
using Equibles.Holdings.BusinessLogic.Intelligence.Models;
using Equibles.Holdings.BusinessLogic.Links;
using Equibles.Holdings.BusinessLogic.Models;
using Equibles.Holdings.BusinessLogic.Ownership.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Equibles.Holdings.Repositories.Models;
using Equibles.Sec.FinancialFacts.BusinessLogic;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// Reads a listing's unified holder list (Bloomberg HDS style) and ownership summary at request
/// time from every registered <see cref="IHolderSourceContributor"/>, never from a materialized
/// table. Each lane is a stock-scoped read; the summary and the first default-view rows are cached
/// per listing, keyed on a fingerprint of the 13F lane's inputs, the 13F snapshot's rebuild and
/// the holder links' refresh.
/// </summary>
public class StockOwnershipReader
{
    /// <summary>How many default-view rows a cached read keeps.</summary>
    public const int CachedDefaultRows = 500;

    // Children kept per cached top row; the full read has them all.
    private const int CachedChildrenPerRow = 25;

    internal static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(30);

    // An import commits a filing's positions before its rollup, and a quarter it touched reads
    // dirty only once the rollup lands, so while one is dirty another stock's new rows can prove
    // a holder filed before any fingerprinted input moves; this lifetime bounds that lag.
    public static readonly TimeSpan SettlingCacheDuration = TimeSpan.FromMinutes(1);

    private readonly IEnumerable<IHolderSourceContributor> _contributors;
    private readonly IBeneficialOwnershipPurposeSource _purposeSource;
    private readonly InstitutionalHoldingRepository _holdingRepository;
    private readonly InstitutionalHolderRepository _holderRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly StockCombinedQuarterService _combinedQuarterService;
    private readonly IHolderRollupReader _rollupReader;
    private readonly ISharesOutstandingProvider _sharesOutstandingProvider;
    private readonly IMemoryCache _memoryCache;
    private readonly TimeProvider _timeProvider;

    public StockOwnershipReader(
        IEnumerable<IHolderSourceContributor> contributors,
        InstitutionalHoldingRepository holdingRepository,
        InstitutionalHolderRepository holderRepository,
        StockSplitRepository stockSplitRepository,
        StockCombinedQuarterService combinedQuarterService,
        IHolderRollupReader rollupReader,
        IMemoryCache memoryCache,
        ISharesOutstandingProvider sharesOutstandingProvider = null,
        TimeProvider timeProvider = null,
        IBeneficialOwnershipPurposeSource purposeSource = null
    )
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _purposeSource = purposeSource;
        _contributors = contributors;
        _holdingRepository = holdingRepository;
        _holderRepository = holderRepository;
        _stockSplitRepository = stockSplitRepository;
        _combinedQuarterService = combinedQuarterService;
        _rollupReader = rollupReader;
        _memoryCache = memoryCache;
        _sharesOutstandingProvider = sharesOutstandingProvider;
    }

    /// <summary>
    /// The listing's holders and summary. Unless <paramref name="complete"/>, a cached read holding
    /// only the summary and the first <see cref="CachedDefaultRows"/> default-view rows may answer.
    /// </summary>
    public async Task<StockOwnershipRead> Read(
        EquityIssuer stock,
        string requestedTicker,
        bool complete = false,
        CancellationToken cancellationToken = default
    )
    {
        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        var listedTicker =
            SecondaryTickerPolicy.ResolveListedTicker(stock, requestedTicker)
            ?? stock.Presentation.Listing.Ticker;
        var exactListing = SecondaryTickerPolicy.RequiresExactListingScope(stock, listedTicker);
        var anchor = await ResolveAnchor(
            stock,
            listedTicker,
            exactListing,
            today,
            cancellationToken
        );

        var snapshot =
            anchor == null
                ? null
                : await _holdingRepository.GetMarketActivitySnapshotState(
                    anchor.ReportDate,
                    anchor.PreviousReportDate ?? anchor.ReportDate,
                    anchor.IsCombined,
                    cancellationToken
                );
        var linksComputedAt = await _rollupReader.GetComputedAt(cancellationToken);
        // The 13F lane's own inputs key the read, so a change to them is a new key the moment it
        // commits: a quarter still waiting for its snapshot rebuild is cached too, where a cache
        // bypassed while any quarter was dirty left every large stock's read cold for hours.
        DateOnly[] fingerprintDates = anchor == null ? [] : FingerprintDates(anchor);
        var fingerprint =
            anchor == null
                ? null
                : await _holdingRepository.GetHolderListFingerprint(
                    stock,
                    exactListing ? listedTicker : null,
                    fingerprintDates,
                    cancellationToken
                );
        var key = CacheKey(stock.Id, listedTicker, anchor, snapshot, linksComputedAt, fingerprint);
        if (!complete && _memoryCache.TryGetValue(key, out StockOwnershipRead cached))
            return cached;

        var splits = await _stockSplitRepository
            .GetEffectiveByStock(stock.Id, today)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var scope = new StockOwnershipScope
        {
            Stock = stock,
            ListedTicker = listedTicker,
            ExactListing = exactListing,
            Anchor = anchor,
            Splits = splits,
            Today = today,
        };
        var read = await ReadComplete(scope, cancellationToken);
        var settling =
            fingerprintDates.Length > 0
            && await _holdingRepository.HasDirtyQuarter(fingerprintDates, cancellationToken);
        _memoryCache.Set(key, Trim(read), settling ? SettlingCacheDuration : CacheDuration);
        return read;
    }

    /// <summary>
    /// The cache key: listing, presented quarters, the 13F lane's input fingerprint, 13F snapshot
    /// generation and links refresh, formatted culture-invariantly so request and background
    /// threads share entries. Successions, holder names and metrics and the other lanes are not
    /// fingerprinted and refresh within the entry's lifetime.
    /// </summary>
    internal static string CacheKey(
        Guid stockId,
        string listedTicker,
        StockQuarterAnchor anchor,
        HoldingsSnapshotState snapshot,
        DateTime? linksComputedAt,
        HolderListFingerprint fingerprint
    ) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"stock-ownership:v2:{stockId:N}:{listedTicker}:{anchor?.ReportDate.ToString("O", CultureInfo.InvariantCulture)}:{anchor?.PreviousReportDate?.ToString("O", CultureInfo.InvariantCulture)}:{anchor?.IsCombined}:{fingerprint}:{snapshot?.ComputedAt?.ToString("O", CultureInfo.InvariantCulture)}:{linksComputedAt?.ToString("O", CultureInfo.InvariantCulture)}"
        );

    // Every quarter the 13F lane reads: the presented ones (the carried quarter too in the
    // combined view) and the quarter before each, whose filings decide which filers compare.
    internal static DateOnly[] FingerprintDates(StockQuarterAnchor anchor) =>
        new[] { anchor.ReportDate }
            .Concat(anchor.IsCombined ? [anchor.PreviousReportDate!.Value] : [])
            .SelectMany(date => new[] { date, HoldingsCorpusCoverage.PreviousQuarterEnd(date) })
            .Distinct()
            .Order()
            .ToArray();

    private async Task<StockOwnershipRead> ReadComplete(
        StockOwnershipScope scope,
        CancellationToken cancellationToken
    )
    {
        var rows = new List<StockHolderRow>();
        foreach (var contributor in _contributors)
            rows.AddRange(await contributor.Read(scope, cancellationToken));
        await ReadPurposes(
            rows.Where(row => row.Source == StockHolderSource.Schedule13D).ToList(),
            row => row.Accession,
            (row, purpose) => row.Purpose = purpose,
            _purposeSource,
            cancellationToken
        );

        var (sharesOutstanding, percentUnavailable) = await SharesOutstanding(
            scope,
            cancellationToken
        );
        // A percentage of voting rights with no share count has no share of outstanding to state.
        foreach (var row in rows)
            row.PercentOutstanding =
                percentUnavailable == null
                && sharesOutstanding is > 0
                && !row.Has(StockHolderRowFlags.SplitUnresolved)
                && !StockOwnershipPrecedence.StatesOnlyAPercentage(row)
                    ? Math.Round(100m * row.Shares / sharesOutstanding.Value, 4)
                    : null;

        var holderIds = rows.Select(row => row.InstitutionalHolderId)
            .OfType<Guid>()
            .Distinct()
            .ToList();
        var styleAsOf = scope.Anchor is { } anchor
            ? await _holderRepository.GetLatestMetricsReportDate(
                anchor.ReportDate,
                cancellationToken
            )
            : null;
        // One profile read and one style-band read serve the whole list: the holder mix, the
        // type and band columns and the identifiers a notification outside the US matches on.
        var profiles = await _holderRepository
            .GetProfiles(holderIds)
            .AsNoTracking()
            .Select(profile => new
            {
                profile.InstitutionalHolderId,
                profile.EntityType,
                profile.ClientBase,
                profile.AdvisesPrivateFunds,
                profile.PrivateFundFocus,
                profile.Lei,
            })
            .ToDictionaryAsync(profile => profile.InstitutionalHolderId, cancellationToken);
        var styleBands = styleAsOf is { } measured
            ? await _holderRepository.GetStyleBands(holderIds, measured, cancellationToken)
            : new Dictionary<Guid, HolderStyleBand>();
        var mixHolders = new Dictionary<Guid, HolderMixHolder>();
        foreach (
            var row in rows.Where(row =>
                row.Source == StockHolderSource.Form13F && row.InstitutionalHolderId != null
            )
        )
        {
            var id = row.InstitutionalHolderId!.Value;
            var profile = profiles.GetValueOrDefault(id);
            mixHolders.TryAdd(
                id,
                HolderMixHolder.Of(
                    profile == null
                        ? null
                        : new HolderMixProfile(
                            profile.EntityType,
                            profile.ClientBase,
                            profile.AdvisesPrivateFunds,
                            profile.PrivateFundFocus
                        ),
                    styleBands.TryGetValue(id, out var mixBand) ? mixBand : null,
                    null,
                    null,
                    null,
                    row.Country
                )
            );
        }
        var matchesLei = rows.Any(row => row.Source == StockHolderSource.NonUs);
        foreach (var row in rows.Where(row => row.InstitutionalHolderId != null))
        {
            var id = row.InstitutionalHolderId!.Value;
            var profile = profiles.GetValueOrDefault(id);
            row.EntityType ??= profile?.EntityType;
            row.StyleBand ??= styleBands.TryGetValue(id, out var band) ? band : null;
            if (matchesLei && row.Source == StockHolderSource.Form13F)
                row.Lei ??= profile?.Lei;
        }

        var rollups = await _rollupReader.GetRollups(
            rows.Select(row => row.Cik).OfType<string>().Distinct(),
            cancellationToken
        );
        foreach (var row in rows)
            UltimateAggregation.Assign(row, rollups);
        var successors = await Successors(rows, cancellationToken);
        var filedOwn = await FiledOwn13F(rows, rollups, successors, cancellationToken);
        var tops = StockOwnershipPrecedence.Arrange(
            rows,
            new StockOwnershipPrecedence.Context
            {
                Rollups = rollups,
                FiledOwn13F = (cik, quarter) => filedOwn.Contains((cik, quarter)),
                Successors = successors,
                Today = scope.Today,
            }
        );

        var multiClass = !scope.ExactListing && await IsMultiClass(scope.Stock, cancellationToken);
        var summary = OwnershipSummaryCalculator.Build(
            rows,
            new OwnershipSummaryCalculator.Context
            {
                SharesOutstanding = sharesOutstanding,
                PercentUnavailableReason = percentUnavailable,
                InsidersNotSummedReason = multiClass
                    ? "the issuer has more than one class of common stock and Forms 3, 4 and 5 report one issuer-wide balance across them"
                    : null,
                InstitutionalAsOf = scope.Anchor?.ReportDate,
                InstitutionalCombined = scope.Anchor?.IsCombined == true,
                MixHolder = id => mixHolders.GetValueOrDefault(id),
                StyleAsOf = styleAsOf,
            }
        );
        var names = await UltimateNames(rollups, rows, cancellationToken);
        var ultimate = UltimateAggregation.Build(
            rows,
            rollups,
            cik => names.GetValueOrDefault(cik),
            percentUnavailable == null ? sharesOutstanding : null
        );
        var visible = StockOwnershipPrecedence.Visible(tops);
        return new StockOwnershipRead
        {
            ListedTicker = scope.ListedTicker,
            ExactListing = scope.ExactListing,
            Anchor = scope.Anchor,
            Summary = summary,
            DefaultRows = visible,
            DefaultRowCount = visible.Count,
            Rows = StockOwnershipPrecedence.Ordered(rows).ToList(),
            UltimateGroups = ultimate,
            Complete = true,
        };
    }

    private static StockOwnershipRead Trim(StockOwnershipRead read) =>
        new()
        {
            ListedTicker = read.ListedTicker,
            ExactListing = read.ExactListing,
            Anchor = read.Anchor,
            Summary = read.Summary,
            DefaultRows = read
                .DefaultRows.Take(CachedDefaultRows)
                .Select(row => row.WithFirstChildren(CachedChildrenPerRow))
                .ToList(),
            DefaultRowCount = read.DefaultRowCount,
            Complete = false,
        };

    // The primary stock presents its open quarter as the combined view; an exact listing (an ETF
    // series or a sibling class) reads its newest quarter as filed, since carry-forward is filer-wide.
    private async Task<StockQuarterAnchor> ResolveAnchor(
        EquityIssuer stock,
        string listedTicker,
        bool exactListing,
        DateOnly today,
        CancellationToken cancellationToken
    )
    {
        if (!exactListing)
            return await _combinedQuarterService.Resolve(stock, today, cancellationToken);
        var dates = StockCombinedQuarterService
            .UpToDelisting(
                stock,
                await _holdingRepository.Get13FReportDatesByListingSnapshotBacked(
                    stock,
                    listedTicker,
                    cancellationToken
                )
            )
            .ToList();
        return dates.Count == 0
            ? null
            : new StockQuarterAnchor
            {
                ReportDate = dates[0],
                PreviousReportDate = dates.Count > 1 ? dates[1] : null,
                FilingWindowOpen = false,
            };
    }

    /// <summary>Sets each 13D's Item 4 purpose from the deployment's source, when it has one.</summary>
    internal static async Task ReadPurposes<T>(
        IReadOnlyList<T> schedules13D,
        Func<T, string> accessionOf,
        Action<T, StatedPurpose> setPurpose,
        IBeneficialOwnershipPurposeSource purposeSource,
        CancellationToken cancellationToken
    )
    {
        var accessions = schedules13D
            .Select(accessionOf)
            .Where(accession => accession != null)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (purposeSource == null || accessions.Count == 0)
            return;
        var purposes = await purposeSource.Read(accessions, cancellationToken);
        var described = schedules13D.Where(schedule =>
            accessionOf(schedule) is { } accession && purposes.ContainsKey(accession)
        );
        foreach (var schedule in described)
            setPurpose(schedule, purposes[accessionOf(schedule)]);
    }

    private async Task<(long? Shares, string Unavailable)> SharesOutstanding(
        StockOwnershipScope scope,
        CancellationToken cancellationToken
    )
    {
        if (scope.ExactListing)
            return (null, "shares outstanding is an issuer-wide count, not one listing's");
        if (_sharesOutstandingProvider == null)
            return (null, "no shares outstanding source is configured");
        var shares = await _sharesOutstandingProvider.GetCurrentSharesOutstanding(
            scope.Stock,
            cancellationToken
        );
        if (shares is not > 0)
            return (null, "no shares outstanding count is on record");
        if (await _sharesOutstandingProvider.IsForeignPrivateIssuer(scope.Stock, cancellationToken))
            return (
                null,
                "a foreign private issuer reports ordinary shares, a different unit from the listed shares"
            );
        return (shares, null);
    }

    // A second class of common stock, seen in the issuer's 12(b) registrations or its per-class
    // cover-page counts, means Forms 3 to 5 balances cannot be summed against one class.
    private async Task<bool> IsMultiClass(EquityIssuer stock, CancellationToken cancellationToken)
    {
        var registeredClasses = stock.Securities.Count(security =>
            security.RegistrationType == ListedSecurityType.CommonShares
            && security.Listings.Any(listing => listing.MarketCountryCode == "US" && listing.Active)
        );
        if (registeredClasses > 1)
            return true;
        return _sharesOutstandingProvider != null
            && await _sharesOutstandingProvider.GetSummedPerClassSharesOutstanding(
                stock,
                cancellationToken
            )
                is > 0;
    }

    // The CIKs each holder without a 13F row of the listing continues its 13F reports under,
    // following the successors' own successions too.
    private async Task<Dictionary<string, IReadOnlyList<string>>> Successors(
        IReadOnlyList<StockHolderRow> rows,
        CancellationToken cancellationToken
    )
    {
        var filers = rows.Where(row => row.Source == StockHolderSource.Form13F && row.Cik != null)
            .Select(row => row.Cik)
            .ToHashSet(StringComparer.Ordinal);
        var pending = rows.Where(row => row.Cik != null && !filers.Contains(row.Cik))
            .Select(row => row.InstitutionalHolderId)
            .OfType<Guid>()
            .ToHashSet();
        var seen = new HashSet<Guid>(pending);
        var successors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            var pairs = await _holderRepository
                .GetSuccessionsOf(pending)
                .AsNoTracking()
                .Select(succession => new
                {
                    PredecessorCik = succession.PredecessorHolder.Cik,
                    succession.SuccessorHolderId,
                    SuccessorCik = succession.SuccessorHolder.Cik,
                })
                .ToListAsync(cancellationToken);
            pending = [];
            foreach (var pair in pairs)
            {
                var predecessor = CikNormalizer.Canonicalize(pair.PredecessorCik);
                var successor = CikNormalizer.Canonicalize(pair.SuccessorCik);
                if (predecessor == null || successor == null)
                    continue;
                if (!successors.TryGetValue(predecessor, out var list))
                    successors[predecessor] = list = [];
                list.Add(successor);
                if (seen.Add(pair.SuccessorHolderId))
                    pending.Add(pair.SuccessorHolderId);
            }
        }
        return successors.ToDictionary(
            entry => entry.Key,
            entry => (IReadOnlyList<string>)entry.Value,
            StringComparer.Ordinal
        );
    }

    // The (CIK, quarter) pairs where a holder a rollup or a succession would nest under a 13F
    // filer of the listing filed its own 13F for that filer's quarter: an edge also counts the
    // quarter after its own, so a child that has since filed a full report is its own holder.
    private async Task<HashSet<(string, DateOnly)>> FiledOwn13F(
        IReadOnlyList<StockHolderRow> rows,
        IReadOnlyDictionary<string, HolderRollup> rollups,
        IReadOnlyDictionary<string, IReadOnlyList<string>> successors,
        CancellationToken cancellationToken
    )
    {
        var quarterOf13FCik = rows.Where(row =>
                row.Source == StockHolderSource.Form13F && row.Cik != null
            )
            .GroupBy(row => row.Cik)
            .ToDictionary(group => group.Key, group => group.First().AsOf, StringComparer.Ordinal);
        var candidates = rows.Where(row =>
                row.Cik != null
                && row.Source != StockHolderSource.Form13F
                && !quarterOf13FCik.ContainsKey(row.Cik)
            )
            .SelectMany(row =>
            {
                var parent = rollups.TryGetValue(row.Cik, out var rollup)
                    ? StockOwnershipPrecedence
                        .ReportingParentCandidates(rollup)
                        .FirstOrDefault(cik => cik != row.Cik && quarterOf13FCik.ContainsKey(cik))
                    : null;
                IEnumerable<string> parents =
                    parent != null
                        ? [parent]
                        : StockOwnershipPrecedence
                            .SuccessorCiks(row.Cik, successors)
                            .Where(quarterOf13FCik.ContainsKey);
                return parents.Select(cik => (Cik: row.Cik, Quarter: quarterOf13FCik[cik]));
            })
            .Distinct()
            .ToList();
        var filed = new HashSet<(string, DateOnly)>();
        if (candidates.Count == 0)
            return filed;
        var holders = await _holderRepository.GetByCiks(
            candidates.Select(candidate => candidate.Cik).Distinct(),
            cancellationToken
        );
        var idByCik = holders
            .Where(holder => CikNormalizer.Canonicalize(holder.Cik) != null)
            .ToDictionary(
                holder => CikNormalizer.Canonicalize(holder.Cik),
                holder => holder.Id,
                StringComparer.Ordinal
            );
        foreach (var quarter in candidates.GroupBy(candidate => candidate.Quarter))
        {
            var ids = quarter
                .Select(candidate =>
                    idByCik.TryGetValue(candidate.Cik, out var id) ? id : (Guid?)null
                )
                .OfType<Guid>()
                .ToList();
            if (ids.Count == 0)
                continue;
            var filers = await _holdingRepository
                .GetFiledHolderIdsAmong(quarter.Key, ids)
                .ToListAsync(cancellationToken);
            filed.UnionWith(
                quarter
                    .Where(candidate =>
                        idByCik.TryGetValue(candidate.Cik, out var id) && filers.Contains(id)
                    )
                    .Select(candidate => (candidate.Cik, quarter.Key))
            );
        }
        return filed;
    }

    private async Task<Dictionary<string, string>> UltimateNames(
        IReadOnlyDictionary<string, HolderRollup> rollups,
        IReadOnlyList<StockHolderRow> rows,
        CancellationToken cancellationToken
    )
    {
        var present = rows.Select(row => row.Cik)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var missing = rollups
            .Values.Select(rollup => rollup.UltimateCik)
            .Where(cik => cik != null && !present.Contains(cik))
            .Distinct()
            .ToList();
        if (missing.Count == 0)
            return [];
        var holders = await _holderRepository.GetByCiks(missing, cancellationToken);
        return holders
            .Where(holder => CikNormalizer.Canonicalize(holder.Cik) != null)
            .GroupBy(holder => CikNormalizer.Canonicalize(holder.Cik))
            .ToDictionary(group => group.Key, group => group.First().Name, StringComparer.Ordinal);
    }
}
