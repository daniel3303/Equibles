using System.Diagnostics;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// Reads a listing's unified holder list (Bloomberg HDS style) and ownership summary at request
/// time from every registered <see cref="IHolderSourceContributor"/>, never from a materialized
/// table. Each lane is a stock-scoped read. The summary and the first default-view rows are cached
/// in one slot per listing and quarter under an exact version of every input, so a cached read
/// answers until a committed write changes what the list would show, and never after.
/// </summary>
public class StockOwnershipReader
{
    /// <summary>How many default-view rows a cached read keeps.</summary>
    public const int CachedDefaultRows = 500;

    // Children kept per cached top row; the full read has them all.
    private const int CachedChildrenPerRow = 25;

    internal static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(30);

    // Holder-level inputs every read joins whatever its lanes: rollups and fund series links,
    // profiles, successions, and quarterly metrics (books, style bands, the measured quarter).
    private static readonly string[] HolderLevelKeys =
    [
        HolderListChangeKeys.Links,
        HolderListChangeKeys.Profiles,
        HolderListChangeKeys.Successions,
        HolderListChangeKeys.Metrics,
    ];

    // Read in the same round trip and handed to the lanes: the fund lane's version and the gates
    // of the stock-independent hashes, which enter the version by their value instead.
    private static readonly string[] DigestKeys =
    [
        .. HolderLevelKeys,
        HolderListChangeKeys.Nport,
        HolderListChangeKeys.Filings,
        HolderListChangeKeys.Holders,
    ];

    private readonly IReadOnlyList<IHolderSourceContributor> _contributors;
    private readonly IBeneficialOwnershipPurposeSource _purposeSource;
    private readonly InstitutionalHoldingRepository _holdingRepository;
    private readonly InstitutionalHolderRepository _holderRepository;
    private readonly StockSplitRepository _stockSplitRepository;
    private readonly StockCombinedQuarterService _combinedQuarterService;
    private readonly IHolderRollupReader _rollupReader;
    private readonly ISharesOutstandingProvider _sharesOutstandingProvider;
    private readonly HolderListChangeRepository _changeRepository;
    private readonly IMemoryCache _memoryCache;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<StockOwnershipReader> _logger;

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
        IBeneficialOwnershipPurposeSource purposeSource = null,
        HolderListChangeRepository changeRepository = null,
        ILogger<StockOwnershipReader> logger = null
    )
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _purposeSource = purposeSource;
        _contributors = contributors.ToList();
        _holdingRepository = holdingRepository;
        _holderRepository = holderRepository;
        _stockSplitRepository = stockSplitRepository;
        _combinedQuarterService = combinedQuarterService;
        _rollupReader = rollupReader;
        _memoryCache = memoryCache;
        _sharesOutstandingProvider = sharesOutstandingProvider;
        _changeRepository = changeRepository;
        _logger = logger ?? NullLogger<StockOwnershipReader>.Instance;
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
        var started = Stopwatch.GetTimestamp();
        var timings = new LaneTimings();
        if (complete || _changeRepository == null)
            return await ReadOnce(
                stock,
                requestedTicker,
                complete,
                cacheable: false,
                started,
                timings,
                cancellationToken
            );
        // The version and the rows it vouches for come from one snapshot. In separate statements,
        // an input that changes and changes back mid-read (a replay re-flushing an amended book,
        // original first) would leave the interim rows under a version that holds again after.
        return await _changeRepository.ReadInOneSnapshot(
            (snapshot, token) =>
                ReadOnce(
                    stock,
                    requestedTicker,
                    complete: false,
                    cacheable: snapshot,
                    started,
                    timings,
                    token
                ),
            cancellationToken
        );
    }

    private async Task<StockOwnershipRead> ReadOnce(
        EquityIssuer stock,
        string requestedTicker,
        bool complete,
        bool cacheable,
        long started,
        LaneTimings timings,
        CancellationToken cancellationToken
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

        // A complete read answers past the cached rows, so it neither reads the version nor
        // writes the slot: the slot holds only reads whose version was read before their rows.
        if (complete)
        {
            var whole = await ReadComplete(scope, new Prefetched(), timings, cancellationToken);
            LogRead(listedTicker, "complete", started, timings);
            return whole;
        }

        var (version, prefetched) = cacheable
            ? await ReadVersion(scope, timings, cancellationToken)
            : (null, new Prefetched());
        var key = SlotKey(stock.Id, listedTicker, anchor);
        if (
            version != null
            && _memoryCache.TryGetValue(key, out CachedHolderList cached)
            && cached.Version == version
        )
        {
            LogRead(listedTicker, "cached", started, timings);
            return cached.Read;
        }

        var read = await ReadComplete(scope, prefetched, timings, cancellationToken);
        if (version != null)
            _memoryCache.Set(key, new CachedHolderList(version, Trim(read)), CacheDuration);
        LogRead(listedTicker, version == null ? "unversioned" : "rebuilt", started, timings);
        return read;
    }

    /// <summary>
    /// The slot key: one per listing and presented quarters, formatted culture-invariantly so
    /// request and background threads share it. The inputs' version lives inside the slot, so a
    /// changed input overwrites the slot instead of leaving the old entry beside a new one.
    /// </summary>
    internal static string SlotKey(Guid stockId, string listedTicker, StockQuarterAnchor anchor) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"stock-ownership:v3:{stockId:N}:{listedTicker}:{anchor?.ReportDate.ToString("O", CultureInfo.InvariantCulture)}:{anchor?.PreviousReportDate?.ToString("O", CultureInfo.InvariantCulture)}:{anchor?.IsCombined}"
        );

    // Every input's exact version, or null when one cannot be had. It runs in the read's own
    // snapshot, so the signals the database moves (change log digests, the holder identity hash,
    // the versioned lanes) describe exactly the rows the rebuild reads. Unversioned lanes, which may
    // read through another connection, are read here and hashed, and their rows, purposes, the share
    // count and the class test are the ones the rebuild serves.
    private async Task<(string Version, Prefetched Prefetched)> ReadVersion(
        StockOwnershipScope scope,
        LaneTimings timings,
        CancellationToken cancellationToken
    )
    {
        var prefetched = new Prefetched();
        var digests =
            _changeRepository == null
                ? null
                : await timings.Time(
                    "changes",
                    () => _changeRepository.GetDigests(DigestKeys, cancellationToken)
                );
        if (digests == null)
            return (null, prefetched);
        scope.ChangeDigests = digests;
        var parts = new List<string>
        {
            "today=" + scope.Today.ToString("O", CultureInfo.InvariantCulture),
            "listings=" + ListingIdentity(scope.Stock),
            "splits=" + VersionHash.OfScalars(scope.Splits),
        };
        var versioned = true;
        parts.AddRange(HolderLevelKeys.Select(key => $"{key}={digests[key]}"));
        var holders = await timings.Time(
            "holders",
            () =>
                ChangeGatedMemo.Get(
                    _memoryCache,
                    "stock-ownership:holders",
                    ChangeGatedMemo.Digest(digests, HolderListChangeKeys.Holders),
                    () => _holderRepository.GetIdentityHash(cancellationToken)
                )
        );
        parts.Add("holders=" + holders.ToString(CultureInfo.InvariantCulture));
        // Successions read through the filings: a predecessor's later 13F ends one in any quarter.
        var successions = await timings.Time(
            "successions",
            () =>
                ChangeGatedMemo.Get(
                    _memoryCache,
                    "stock-ownership:successions",
                    ChangeGatedMemo.Digest(
                        digests,
                        HolderListChangeKeys.Successions,
                        HolderListChangeKeys.Filings
                    ),
                    () => _holderRepository.GetLiveSuccessionsHash(cancellationToken)
                )
        );
        parts.Add("successions=" + successions.ToString(CultureInfo.InvariantCulture));

        foreach (var contributor in _contributors.OfType<IVersionedHolderSourceContributor>())
        {
            var laneVersion = await timings.Time(
                contributor.GetType().Name + ".version",
                () => contributor.ReadVersion(scope, cancellationToken)
            );
            versioned &= laneVersion != null;
            parts.Add($"{contributor.GetType().FullName}={laneVersion}");
        }
        foreach (
            var contributor in _contributors.Where(lane =>
                lane is not IVersionedHolderSourceContributor
            )
        )
        {
            var rows = await timings.Time(
                contributor.GetType().Name,
                () => contributor.Read(scope, cancellationToken)
            );
            prefetched.Rows[contributor] = rows;
            parts.Add($"{contributor.GetType().FullName}={VersionHash.OfRows(rows)}");
        }

        // A versioned lane folds its own 13D rows' purposes into its version; the read lanes'
        // purposes are read here, onto the rows the list then serves.
        var schedules13D = prefetched
            .Rows.Values.SelectMany(rows => rows)
            .Where(row => row.Source == StockHolderSource.Schedule13D)
            .ToList();
        await ReadPurposes(
            schedules13D,
            row => row.Accession,
            (row, purpose) => row.Purpose = purpose,
            _purposeSource,
            cancellationToken
        );
        var purposes = schedules13D
            .Where(row => row.Purpose != null)
            .Select(row => row.Accession + ":" + VersionHash.OfJson(row.Purpose));
        parts.Add("purposes=" + string.Join(",", purposes.Order(StringComparer.Ordinal)));

        prefetched.SharesOutstanding = await timings.Time(
            "shares",
            () => SharesOutstanding(scope, cancellationToken)
        );
        prefetched.MultiClass =
            !scope.ExactListing && await IsMultiClass(scope.Stock, cancellationToken);
        parts.Add(
            $"shares={prefetched.SharesOutstanding.Value.Shares}|{prefetched.SharesOutstanding.Value.Unavailable}|{prefetched.MultiClass}"
        );
        return (versioned ? VersionHash.Of(parts) : null, prefetched);
    }

    // The issuer's listing structure the lanes read through the scope: the presentation listing,
    // and every security's registration and listings.
    private static string ListingIdentity(EquityIssuer stock) =>
        string.Join(
            ";",
            new[]
            {
                $"{stock.Presentation?.EquityListingId}:{stock.Presentation?.Listing?.Ticker}",
            }.Concat(
                stock
                    .Securities.OrderBy(security => security.Id)
                    .Select(security =>
                        $"{security.Id}:{security.RegistrationType}:"
                        + string.Join(
                            ",",
                            security
                                .Listings.OrderBy(listing => listing.Id)
                                .Select(listing =>
                                    $"{listing.Id}/{listing.Ticker}/{listing.MarketCountryCode}/{listing.Active}"
                                )
                        )
                    )
            )
        );

    private void LogRead(string ticker, string outcome, long started, LaneTimings timings) =>
        _logger.LogInformation(
            "Holder list {ListedTicker} read {Outcome} in {ElapsedMs} ms: {LaneTimings}",
            ticker,
            outcome,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            timings.ToString()
        );

    private async Task<StockOwnershipRead> ReadComplete(
        StockOwnershipScope scope,
        Prefetched prefetched,
        LaneTimings timings,
        CancellationToken cancellationToken
    )
    {
        var rows = new List<StockHolderRow>();
        var unread = new List<StockHolderRow>();
        foreach (var contributor in _contributors)
        {
            if (prefetched.Rows.TryGetValue(contributor, out var read))
            {
                rows.AddRange(read);
            }
            else
            {
                var laneRows = await timings.Time(
                    contributor.GetType().Name,
                    () => contributor.Read(scope, cancellationToken)
                );
                rows.AddRange(laneRows);
                unread.AddRange(laneRows);
            }
        }
        // Prefetched rows already carry the purposes their version hashed.
        await ReadPurposes(
            unread.Where(row => row.Source == StockHolderSource.Schedule13D).ToList(),
            row => row.Accession,
            (row, purpose) => row.Purpose = purpose,
            _purposeSource,
            cancellationToken
        );

        var (sharesOutstanding, percentUnavailable) =
            prefetched.SharesOutstanding
            ?? await timings.Time("shares", () => SharesOutstanding(scope, cancellationToken));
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

        var multiClass =
            prefetched.MultiClass
            ?? (!scope.ExactListing && await IsMultiClass(scope.Stock, cancellationToken));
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
        var ultimateHolders = await UltimateHolders(rollups, rows, cancellationToken);
        var ultimate = UltimateAggregation.Build(
            rows,
            rollups,
            cik => ultimateHolders.TryGetValue(cik, out var holder) ? holder : null,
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

    private async Task<Dictionary<string, (string Cik, string Name)>> UltimateHolders(
        IReadOnlyDictionary<string, HolderRollup> rollups,
        IReadOnlyList<StockHolderRow> rows,
        CancellationToken cancellationToken
    )
    {
        var presentInstitutional = rows.Where(row =>
                row.InstitutionalHolderId != null && row.Cik != null
            )
            .Select(row => row.Cik)
            .ToHashSet(StringComparer.Ordinal);
        var missing = rollups
            .Values.Select(rollup => rollup.UltimateCik)
            .Where(cik => cik != null && !presentInstitutional.Contains(cik))
            .Distinct()
            .ToList();
        if (missing.Count == 0)
            return [];
        var holders = await _holderRepository.GetByCiks(missing, cancellationToken);
        var resolved = new Dictionary<string, (string Cik, string Name)>(StringComparer.Ordinal);
        foreach (var cik in missing)
        {
            var holder = InstitutionalHolderRepository.MatchRequestedCik(holders, cik);
            if (holder != null)
                resolved[cik] = (holder.Cik, holder.Name);
        }
        return resolved;
    }

    private sealed record CachedHolderList(string Version, StockOwnershipRead Read);

    // What the version read already loaded, so a miss reads each input once.
    private sealed class Prefetched
    {
        public Dictionary<IHolderSourceContributor, IReadOnlyList<StockHolderRow>> Rows { get; } =
            new(ReferenceEqualityComparer.Instance);

        public (long? Shares, string Unavailable)? SharesOutstanding { get; set; }

        public bool? MultiClass { get; set; }
    }

    // Elapsed milliseconds per lane and version part, for the read's one log line.
    private sealed class LaneTimings
    {
        private readonly List<(string Name, long Milliseconds)> _entries = [];

        public async Task<T> Time<T>(string name, Func<Task<T>> read)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                return await read();
            }
            finally
            {
                _entries.Add((name, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds));
            }
        }

        public override string ToString() =>
            string.Join(
                ", ",
                _entries.Select(entry =>
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{entry.Name} {entry.Milliseconds}"
                    )
                )
            );
    }
}
