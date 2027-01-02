using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// Reads a listing's unified holder list (Bloomberg HDS style) and ownership summary at request
/// time from every registered <see cref="IHolderSourceContributor"/>, never from a materialized
/// table. Each lane is a stock-scoped read. The summary and the first default-view rows are cached
/// in one slot per listing and quarter under an exact version of every input, so a cached read
/// answers until a committed write changes what the list would show, and never after. Inside its
/// snapshot, a read's independent parts run side by side on up to <see cref="HolderListReadSlots"/>
/// extra connections that import that snapshot.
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

    // Read in the same round trip as the lanes' own keys: the gates of the stock-independent
    // hashes, which enter the version by their value instead.
    private static readonly string[] GateKeys =
    [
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
    private readonly HolderSourceRowsMemo _rowMemo;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<StockOwnershipReader> _logger;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly HolderListReadSlots _readSlots;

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
        ILogger<StockOwnershipReader> logger = null,
        IServiceScopeFactory scopeFactory = null,
        HolderListReadSlots readSlots = null,
        HolderSourceRowsMemo rowMemo = null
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
        _rowMemo = rowMemo;
        _sharesOutstandingProvider = sharesOutstandingProvider;
        _changeRepository = changeRepository;
        _logger = logger ?? NullLogger<StockOwnershipReader>.Instance;
        _scopeFactory = scopeFactory;
        _readSlots = readSlots;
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
        if (_changeRepository == null)
            return await ReadOnce(
                stock,
                requestedTicker,
                complete,
                snapshot: false,
                started,
                timings,
                cancellationToken
            );
        // The version and the rows it vouches for come from one snapshot. In separate statements,
        // an input that changes and changes back mid-read (a replay re-flushing an amended book,
        // original first) would leave the interim rows under a version that holds again after. A
        // complete read takes one too, so its parts can read side by side in it.
        return await _changeRepository.ReadInOneSnapshot(
            (snapshot, token) =>
                ReadOnce(stock, requestedTicker, complete, snapshot, started, timings, token),
            cancellationToken
        );
    }

    private async Task<StockOwnershipRead> ReadOnce(
        EquityIssuer stock,
        string requestedTicker,
        bool complete,
        bool snapshot,
        long started,
        LaneTimings timings,
        CancellationToken cancellationToken
    )
    {
        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        var listedTicker =
            SecondaryTickerPolicy.ResolveListedTicker(stock, requestedTicker)
            ?? UsEquityDirectory.MainLine(stock).Ticker;
        var exactListing = SecondaryTickerPolicy.RequiresExactListingScope(stock, listedTicker);
        var anchor = await timings.Time(
            "anchor",
            () => ResolveAnchor(stock, listedTicker, exactListing, today, cancellationToken)
        );
        var splits = await timings.Time(
            "splits",
            () =>
                _stockSplitRepository
                    .GetEffectiveByStock(stock.Id, today)
                    .AsNoTracking()
                    .ToListAsync(cancellationToken)
        );
        var scope = new StockOwnershipScope
        {
            Stock = stock,
            ListedTicker = listedTicker,
            ExactListing = exactListing,
            Anchor = anchor,
            Splits = splits,
            Today = today,
        };
        // Parts read side by side only in a snapshot this read owns, which they import.
        var parts = new ReadParts(this, scope, snapshot ? _changeRepository : null, timings);

        // A complete read answers past the cached rows, so it neither reads the version nor
        // writes the slot: the slot holds only reads whose version was read before their rows.
        if (complete)
        {
            var whole = await ReadComplete(scope, new Prefetched(), parts, cancellationToken);
            LogRead(listedTicker, "complete", started, "not read", timings);
            return whole;
        }

        var key = SlotKey(stock.Id, listedTicker, anchor);
        var keep = !KeepNothingRead.Active;
        var cached =
            keep && _memoryCache.TryGetValue(key, out CachedHolderList entry) ? entry : null;
        // With no list in the slot the lanes are read anyway, so they read beside the version.
        var (version, prefetched) = snapshot
            ? await ReadVersion(scope, parts, readRows: cached == null, timings, cancellationToken)
            : (null, new Prefetched());
        if (version != null && cached != null && cached.Version.Hash == version.Hash)
        {
            LogRead(listedTicker, "cached", started, "none", timings);
            return cached.Read;
        }

        var read = await ReadComplete(scope, prefetched, parts, cancellationToken);
        if (version != null && keep)
            _memoryCache.Set(key, new CachedHolderList(version, Trim(read)), CacheDuration);
        LogRead(
            listedTicker,
            version == null ? "unversioned" : "rebuilt",
            started,
            version == null ? "unknown" : version.MovedSince(cached?.Version),
            timings
        );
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
    // count and the class test are the ones the rebuild serves. With <paramref name="readRows"/>,
    // the versioned lanes' rows are read here too, beside their versions.
    private async Task<(ListVersion Version, Prefetched Prefetched)> ReadVersion(
        StockOwnershipScope scope,
        ReadParts parts,
        bool readRows,
        LaneTimings timings,
        CancellationToken cancellationToken
    )
    {
        var prefetched = new Prefetched();
        var versionedLanes = _contributors.OfType<IVersionedHolderSourceContributor>().ToList();
        var trackedLanes = _contributors.OfType<IChangeTrackedHolderSourceContributor>().ToList();
        var triggerNames = trackedLanes.SelectMany(lane => lane.ChangeTriggers).ToArray();
        var keys = HolderLevelKeys
            .Concat(GateKeys)
            .Concat(versionedLanes.SelectMany(lane => lane.ChangeKeys(scope)))
            .Concat(trackedLanes.Select(lane => lane.ChangeKey))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var digests = await timings.Time(
            "changes",
            () => _changeRepository.GetDigests(keys, cancellationToken, triggerNames)
        );
        if (digests == null)
            return (null, prefetched);
        scope.ChangeDigests = digests;
        var values = new ConcurrentDictionary<string, string>(StringComparer.Ordinal)
        {
            ["today"] = scope.Today.ToString("O", CultureInfo.InvariantCulture),
            ["listings"] = parts.ListingIdentity,
            ["splits"] = VersionHash.OfScalars(scope.Splits),
        };
        var scopeVersion = VersionHash.Of([values["today"], values["listings"], values["splits"]]);
        foreach (var key in HolderLevelKeys)
            values[key] = digests[key].ToString(CultureInfo.InvariantCulture);

        var work = new List<ReadPart>
        {
            ReadPart.OfHolders(
                "holders",
                async (reader, token) =>
                    values["holders"] = (
                        await ChangeGatedMemo.Get(
                            _memoryCache,
                            "stock-ownership:holders",
                            ChangeGatedMemo.Digest(digests, HolderListChangeKeys.Holders),
                            () => reader._holderRepository.GetIdentityHash(token)
                        )
                    ).ToString(CultureInfo.InvariantCulture)
            ),
            // Successions read through the filings: a predecessor's later 13F ends one in any quarter.
            ReadPart.OfHolders(
                "successions",
                async (reader, token) =>
                    values["successions"] = (
                        await ChangeGatedMemo.Get(
                            _memoryCache,
                            "stock-ownership:successions",
                            ChangeGatedMemo.Digest(
                                digests,
                                HolderListChangeKeys.Successions,
                                HolderListChangeKeys.Filings
                            ),
                            () => reader._holderRepository.GetLiveSuccessionsHash(token)
                        )
                    ).ToString(CultureInfo.InvariantCulture)
            ),
            SharesPart(prefetched),
        };
        work.AddRange(
            versionedLanes.Select(lane =>
                ReadPart.OfLane(
                    lane,
                    ".version",
                    async (own, partScope, token) =>
                    {
                        var name = lane.GetType().FullName;
                        if (own is IHolderSourceVersionWithRows prefetch)
                        {
                            var (version, rows) = await prefetch.ReadVersionWithRows(
                                partScope,
                                token
                            );
                            values[name] = version;
                            if (rows != null)
                                prefetched.Rows[lane] = rows;
                            return;
                        }
                        values[name] = await ((IVersionedHolderSourceContributor)own).ReadVersion(
                            partScope,
                            token
                        );
                    }
                )
            )
        );
        foreach (
            var lane in _contributors.Where(lane =>
                lane is not IHolderSourceVersionWithRows
                && (readRows || lane is not IVersionedHolderSourceContributor)
            )
        )
        {
            var name = lane.GetType().FullName;
            var memoKey = $"stock-ownership:lane:{name}:{scope.Stock.Id:N}:{scope.ListedTicker}";
            // A hit needs no fork. Use the rows only while every writer and all of the lane's
            // database, listing, date and split inputs are accounted for.
            var gate =
                lane is IChangeTrackedHolderSourceContributor tracked
                && tracked.ChangeTriggers.All(trigger => digests.ContainsKey("trigger:" + trigger))
                    ? scopeVersion + "/" + ChangeGatedMemo.Digest(digests, tracked.ChangeKey)
                    : null;
            if (_rowMemo != null && _rowMemo.TryGet(memoKey, gate, out var cachedLane))
            {
                prefetched.Rows[lane] = cachedLane.Rows;
                values[name] = cachedLane.Version;
                continue;
            }

            work.Add(
                ReadPart.OfLane(
                    lane,
                    "",
                    async (own, partScope, token) =>
                    {
                        if (lane is IVersionedHolderSourceContributor)
                        {
                            prefetched.Rows[lane] = await own.Read(partScope, token);
                            return;
                        }

                        var memo = await HolderSourceRowsMemo.Read(
                            _rowMemo,
                            memoKey,
                            gate,
                            () => own.Read(partScope, token)
                        );
                        prefetched.Rows[lane] = memo.Rows;
                        values[name] = memo.Version;
                    }
                )
            );
        }
        await parts.Run("version", work, cancellationToken);

        await timings.Time(
            "purposes",
            () =>
                ReadPurposes(
                    prefetched
                        .Rows.Values.SelectMany(rows => rows)
                        .Where(row => row.Source == StockHolderSource.Schedule13D)
                        .ToList(),
                    row => row.Accession,
                    (row, purpose) => row.Purpose = purpose,
                    _purposeSource,
                    cancellationToken
                )
        );
        // A versioned lane folds its own 13D rows' purposes into its version; the read lanes'
        // purposes enter it here, as the rows the list then serves carry them.
        var purposes = prefetched
            .Rows.Where(lane => lane.Key is not IVersionedHolderSourceContributor)
            .SelectMany(lane => lane.Value)
            .Where(row => row.Source == StockHolderSource.Schedule13D && row.Purpose != null)
            .Select(row => row.Accession + ":" + VersionHash.OfJson(row.Purpose));
        values["purposes"] = string.Join(",", purposes.Order(StringComparer.Ordinal));
        var (shares, unavailable) = prefetched.SharesOutstanding!.Value;
        values["shares"] = string.Create(
            CultureInfo.InvariantCulture,
            $"{shares}|{unavailable}|{prefetched.MultiClass}"
        );
        return (values.Values.Contains(null) ? null : new ListVersion(values), prefetched);
    }

    // The issuer-wide share count and the class test, which the summary and Own % read.
    private static ReadPart SharesPart(Prefetched prefetched) =>
        ReadPart.OfStock(
            "shares",
            async (reader, scope, token) =>
            {
                var registeredMultiClass =
                    !scope.ExactListing
                    && await reader.HasMultipleRegisteredClasses(scope.Stock, token);

                async Task<((long? Shares, string Unavailable) Shares, bool MultiClass)> Read()
                {
                    var shares = await reader.SharesOutstanding(scope, token);
                    var multiClass =
                        registeredMultiClass
                        || !scope.ExactListing
                            && reader._sharesOutstandingProvider != null
                            && await reader._sharesOutstandingProvider.GetSummedPerClassSharesOutstanding(
                                scope.Stock,
                                token
                            )
                                is > 0;
                    return (shares, multiClass);
                }

                // The dependency projection and the expensive count share the imported snapshot.
                // Keep one memo per issuer, with live split/listing inputs in its version.
                // Skip the memo when the provider uses a different UTC day for effective splits
                // than the scope, since the scope's split set cannot version it.
                string gate = null;
                if (
                    !scope.ExactListing
                    && scope.ChangeDigests != null
                    && reader._sharesOutstandingProvider is SharesOutstandingProvider provider
                    && scope.Today == provider.CurrentUtcDay()
                )
                {
                    var inputs = await provider.ReadOwnershipInputsVersion(scope.Stock, token);
                    gate = VersionHash.Of([
                        inputs,
                        ListingIdentity(scope.Stock),
                        registeredMultiClass.ToString(),
                        VersionHash.OfScalars(scope.Splits),
                        scope.Today.ToString("O", CultureInfo.InvariantCulture),
                    ]);
                }
                (prefetched.SharesOutstanding, prefetched.MultiClass) = await ChangeGatedMemo.Get(
                    reader._memoryCache,
                    $"stock-ownership:shares:{scope.Stock.Id:N}",
                    gate,
                    Read
                );
            }
        );

    // The issuer's listing structure the lanes read through the scope: the presentation listing,
    // and every security's registration, ISIN and listings.
    private static string ListingIdentity(EquityIssuer stock) =>
        string.Join(
            ";",
            new[]
            {
                $"{UsEquityDirectory.MainLine(stock)?.Id}:{UsEquityDirectory.MainLine(stock)?.Ticker}",
            }.Concat(
                stock
                    .Securities.OrderBy(security => security.Id)
                    .Select(security =>
                        $"{security.Id}:{security.RegistrationType}:{security.Isin}:"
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

    private void LogRead(
        string ticker,
        string outcome,
        long started,
        string moved,
        LaneTimings timings
    ) =>
        _logger.LogInformation(
            "Holder list {ListedTicker} read {Outcome} in {ElapsedMs} ms (moved: {MovedParts}): {LaneTimings}",
            ticker,
            outcome,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            moved,
            timings.ToString()
        );

    private async Task<StockOwnershipRead> ReadComplete(
        StockOwnershipScope scope,
        Prefetched prefetched,
        ReadParts parts,
        CancellationToken cancellationToken
    )
    {
        var unread = _contributors.Where(lane => !prefetched.Rows.ContainsKey(lane)).ToList();
        var work = unread
            .Select(lane =>
                ReadPart.OfLane(
                    lane,
                    "",
                    async (own, partScope, token) =>
                        prefetched.Rows[lane] = await own.Read(partScope, token)
                )
            )
            .ToList();
        if (prefetched.SharesOutstanding == null)
            work.Add(SharesPart(prefetched));
        await parts.Run("lanes", work, cancellationToken);

        // Lanes keep their registration order, which the arrangement's ties follow.
        var rows = _contributors
            .SelectMany(lane =>
                lane is IHolderSourceVersionWithRows or IChangeTrackedHolderSourceContributor
                    ? prefetched.Rows[lane].Select(row => row.WithFirstChildren(0))
                    : prefetched.Rows[lane]
            )
            .ToList();
        // Rows read in the version already carry the purposes it hashed.
        await ReadPurposes(
            unread
                .SelectMany(lane => prefetched.Rows[lane])
                .Where(row => row.Source == StockHolderSource.Schedule13D)
                .ToList(),
            row => row.Accession,
            (row, purpose) => row.Purpose = purpose,
            _purposeSource,
            cancellationToken
        );

        var (sharesOutstanding, percentUnavailable) = prefetched.SharesOutstanding!.Value;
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
        var ciks = rows.Select(row => row.Cik).OfType<string>().Distinct().ToList();
        // One profile read and one style-band read serve the whole list: the holder mix, the
        // type and band columns and the identifiers a notification outside the US matches on.
        // The four reads only read the rows, so they run side by side.
        Dictionary<Guid, HolderProfileFacts> profiles = null;
        DateOnly? styleAsOf = null;
        Dictionary<Guid, HolderStyleBand> styleBands = null;
        IReadOnlyDictionary<string, HolderRollup> rollups = null;
        Dictionary<string, IReadOnlyList<string>> successors = null;
        await parts.Run(
            "holders",
            [
                ReadPart.OfHolders(
                    "profiles",
                    async (reader, token) => profiles = await reader.Profiles(holderIds, token)
                ),
                ReadPart.OfHolders(
                    "styles",
                    async (reader, token) =>
                        (styleAsOf, styleBands) = await reader.StyleBands(
                            scope.Anchor,
                            holderIds,
                            token
                        )
                ),
                ReadPart.OfHolders(
                    "rollups",
                    async (reader, token) =>
                        rollups = await reader._rollupReader.GetRollups(ciks, token)
                ),
                ReadPart.OfHolders(
                    "successors",
                    async (reader, token) => successors = await reader.Successors(rows, token)
                ),
            ],
            cancellationToken
        );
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
        foreach (var row in rows)
            UltimateAggregation.Assign(row, rollups);

        HashSet<(string, DateOnly)> filedOwn = null;
        Dictionary<string, (string Cik, string Name)> ultimateHolders = null;
        await parts.Run(
            "nesting",
            [
                ReadPart.OfHolders(
                    "filed13f",
                    async (reader, token) =>
                        filedOwn = await reader.FiledOwn13F(rows, rollups, successors, token)
                ),
                ReadPart.OfHolders(
                    "ultimate-holders",
                    async (reader, token) =>
                        ultimateHolders = await reader.UltimateHolders(rollups, rows, token)
                ),
            ],
            cancellationToken
        );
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

        var summary = OwnershipSummaryCalculator.Build(
            rows,
            new OwnershipSummaryCalculator.Context
            {
                SharesOutstanding = sharesOutstanding,
                PercentUnavailableReason = percentUnavailable,
                InsidersNotSummedReason =
                    prefetched.MultiClass == true
                        ? "the issuer has more than one class of common stock and Forms 3, 4 and 5 report one issuer-wide balance across them"
                        : null,
                InstitutionalAsOf = scope.Anchor?.ReportDate,
                InstitutionalCombined = scope.Anchor?.IsCombined == true,
                MixHolder = id => mixHolders.GetValueOrDefault(id),
                StyleAsOf = styleAsOf,
            }
        );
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

    private Task<Dictionary<Guid, HolderProfileFacts>> Profiles(
        List<Guid> holderIds,
        CancellationToken cancellationToken
    ) =>
        _holderRepository
            .GetProfiles(holderIds)
            .AsNoTracking()
            .Select(profile => new HolderProfileFacts
            {
                InstitutionalHolderId = profile.InstitutionalHolderId,
                EntityType = profile.EntityType,
                ClientBase = profile.ClientBase,
                AdvisesPrivateFunds = profile.AdvisesPrivateFunds,
                PrivateFundFocus = profile.PrivateFundFocus,
                Lei = profile.Lei,
            })
            .ToDictionaryAsync(profile => profile.InstitutionalHolderId, cancellationToken);

    // The newest measured quarter on or before the presented one, and each holder's band in it.
    private async Task<(DateOnly? AsOf, Dictionary<Guid, HolderStyleBand> Bands)> StyleBands(
        StockQuarterAnchor anchor,
        List<Guid> holderIds,
        CancellationToken cancellationToken
    )
    {
        var asOf = anchor is { } presented
            ? await _holderRepository.GetLatestMetricsReportDate(
                presented.ReportDate,
                cancellationToken
            )
            : null;
        var bands = asOf is { } measured
            ? await _holderRepository.GetStyleBands(holderIds, measured, cancellationToken)
            : new Dictionary<Guid, HolderStyleBand>();
        return (asOf, bands);
    }

    // This reader's lane of the same kind as one another reader registered.
    private IHolderSourceContributor LaneLike(IHolderSourceContributor lane) =>
        _contributors.FirstOrDefault(own => ReferenceEquals(own, lane))
        ?? _contributors.FirstOrDefault(own => own.GetType() == lane.GetType());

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
        {
            var evidence = await _sharesOutstandingProvider.GetCurrentSharesEvidence(
                scope.Stock,
                cancellationToken
            );
            return (
                null,
                evidence?.Unproven == null
                    ? "no shares outstanding count is on record"
                    : "the issuer's latest report does not state a reliable count of its common shares"
            );
        }
        if (await _sharesOutstandingProvider.IsForeignPrivateIssuer(scope.Stock, cancellationToken))
            return (
                null,
                "a foreign private issuer reports ordinary shares, a different unit from the listed shares"
            );
        return (shares, null);
    }

    // A second class of common stock, seen in the issuer's 12(b) registrations or its per-class
    // cover-page counts, means Forms 3 to 5 balances cannot be summed against one class. A title that names common
    // shares, just "Common" too, counts while the security's kind is open: it may be a class until a cover of the main
    // line states the whole title or the line stops trading. The current row can also leave a class open
    // while the security carries an older title for units or preferred shares.
    private async Task<bool> HasMultipleRegisteredClasses(
        EquityIssuer stock,
        CancellationToken cancellationToken
    )
    {
        var active = stock
            .Securities.Where(security =>
                security.Listings.Any(listing =>
                    listing.MarketCountryCode == "US" && listing.Active
                )
            )
            .ToList();
        var registeredClasses = active.Count(security =>
            StoredRegistrationTitle.MayNameCommonClass(
                security.RegistrationType,
                security.RegistrationTitle
            )
        );
        if (registeredClasses > 1)
            return true;
        var candidates = active
            .Where(security =>
                StoredRegistrationTitle.CanHaveAnUnresolvedCommonClass(
                    security.RegistrationType,
                    security.SecurityType
                )
                && !StoredRegistrationTitle.MayNameCommonClass(
                    security.RegistrationType,
                    security.RegistrationTitle
                )
            )
            .ToList();
        if (registeredClasses + candidates.Count < 2)
            return false;

        var unresolved = await _holdingRepository.GetUnprovenCurrentCommonListings(
            stock.Id,
            cancellationToken
        );
        var unresolvedClasses = candidates.Count(security =>
            security.Listings.Any(listing => listing.Active && unresolved.Contains(listing.Id))
        );
        return registeredClasses + unresolvedClasses > 1;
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

    private sealed record CachedHolderList(ListVersion Version, StockOwnershipRead Read);

    // An exact version of every input, keeping each part's hash so a rebuild can name what moved.
    private sealed class ListVersion
    {
        public ListVersion(IReadOnlyDictionary<string, string> parts)
        {
            Parts = parts.ToDictionary(
                part => part.Key,
                part => VersionHash.Of([part.Value]),
                StringComparer.Ordinal
            );
            Hash = VersionHash.Of(
                Parts
                    .OrderBy(part => part.Key, StringComparer.Ordinal)
                    .Select(part => part.Key + "=" + part.Value)
            );
        }

        public string Hash { get; }

        private Dictionary<string, string> Parts { get; }

        // The parts whose hash differs from an earlier version's, by short name.
        public string MovedSince(ListVersion earlier) =>
            earlier == null
                ? "new"
                : string.Join(
                    ",",
                    Parts
                        .Keys.Union(earlier.Parts.Keys, StringComparer.Ordinal)
                        .Where(key =>
                            Parts.GetValueOrDefault(key) != earlier.Parts.GetValueOrDefault(key)
                        )
                        .Select(ShortName)
                        .Order(StringComparer.Ordinal)
                );

        // A lane's part is keyed by its full type name; a generic one's arguments carry dots too.
        private static string ShortName(string key)
        {
            var generic = key.IndexOf('[');
            var name = generic < 0 ? key : key[..generic];
            return name[(name.LastIndexOfAny(['.', '+']) + 1)..];
        }
    }

    // What the version read already loaded, so a miss reads each input once. Parts on other
    // threads fill it; the read takes it up only after every part has finished.
    private sealed class Prefetched
    {
        public ConcurrentDictionary<
            IHolderSourceContributor,
            IReadOnlyList<StockHolderRow>
        > Rows { get; } = new(ReferenceEqualityComparer.Instance);

        public (long? Shares, string Unavailable)? SharesOutstanding { get; set; }

        public bool? MultiClass { get; set; }
    }

    private sealed class HolderProfileFacts
    {
        public Guid InstitutionalHolderId { get; init; }

        public HolderEntityType EntityType { get; init; }

        public HolderClientBase ClientBase { get; init; }

        public bool? AdvisesPrivateFunds { get; init; }

        public PrivateFundFocus PrivateFundFocus { get; init; }

        public string Lei { get; init; }
    }

    // One read of the list's inputs: a lane's version or rows, the share count, or a holder-level
    // lookup. It runs on whichever reader's context takes it, through that reader's lane.
    private sealed class ReadPart
    {
        public string Name { get; private init; }

        public IHolderSourceContributor Lane { get; private init; }

        // Reads through the issuer, so a fork loads its own instance of it first.
        public bool NeedsStock { get; private init; }

        public Func<
            StockOwnershipReader,
            IHolderSourceContributor,
            StockOwnershipScope,
            CancellationToken,
            Task
        > Run { get; private init; }

        public static ReadPart OfLane(
            IHolderSourceContributor lane,
            string suffix,
            Func<IHolderSourceContributor, StockOwnershipScope, CancellationToken, Task> read
        ) =>
            new()
            {
                Name = lane.GetType().Name + suffix,
                Lane = lane,
                NeedsStock = true,
                Run = (_, own, scope, token) => read(own, scope, token),
            };

        public static ReadPart OfStock(
            string name,
            Func<StockOwnershipReader, StockOwnershipScope, CancellationToken, Task> read
        ) =>
            new()
            {
                Name = name,
                NeedsStock = true,
                Run = (reader, _, scope, token) => read(reader, scope, token),
            };

        public static ReadPart OfHolders(
            string name,
            Func<StockOwnershipReader, CancellationToken, Task> read
        ) => new() { Name = name, Run = (reader, _, _, token) => read(reader, token) };
    }

    // Forks hold one imported snapshot per phase. They claim work only after admission, while
    // the request runs the same queue on its own connection and takes any untouched parts back.
    private sealed class ReadParts
    {
        private static readonly TimeSpan ForkAdmissionBudget = TimeSpan.FromMilliseconds(40);

        // Each part's newest time, process-wide, so the costliest parts are taken first.
        private static readonly ConcurrentDictionary<string, long> LastCost = new(
            StringComparer.Ordinal
        );

        private readonly StockOwnershipReader _reader;
        private readonly StockOwnershipScope _scope;
        private readonly HolderListChangeRepository _snapshotOwner;
        private readonly LaneTimings _timings;
        private readonly Guid _stockId;
        private string _snapshotId;
        private volatile bool _forkAdmissionFailed;

        public ReadParts(
            StockOwnershipReader reader,
            StockOwnershipScope scope,
            HolderListChangeRepository snapshotOwner,
            LaneTimings timings
        )
        {
            _reader = reader;
            _scope = scope;
            _snapshotOwner = snapshotOwner;
            _timings = timings;
            // Read here, on the request's thread: forks never touch the request context's entities.
            _stockId = scope.Stock.Id;
            ListingIdentity = StockOwnershipReader.ListingIdentity(scope.Stock);
        }

        public string ListingIdentity { get; }

        private bool CanFork =>
            !_forkAdmissionFailed
            && _snapshotOwner != null
            && _reader._scopeFactory != null
            && _reader._readSlots != null;

        public async Task Run(
            string phase,
            IReadOnlyList<ReadPart> parts,
            CancellationToken cancellationToken
        )
        {
            if (parts.Count == 0)
                return;
            var started = Stopwatch.GetTimestamp();
            var queue = new ConcurrentQueue<ReadPart>(
                parts.OrderByDescending(part => LastCost.GetValueOrDefault(part.Name))
            );
            var handedBack = new ConcurrentBag<ReadPart>();
            var forks = new List<Task>();
            using var stopForks = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken
            );
            CancellationTokenSource deadline = null;
            CancellationTokenSource admission = null;
            try
            {
                while (CanFork && forks.Count < parts.Count - 1 && _reader._readSlots.TryTake())
                {
                    var slotHeld = true;
                    try
                    {
                        _snapshotId ??= await _snapshotOwner.ExportSnapshot(cancellationToken);
                        // One deadline covers every fork of the phase, so it starts with the first.
                        deadline ??= new CancellationTokenSource(
                            ForkAdmissionBudget,
                            _reader._timeProvider
                        );
                        admission ??= CancellationTokenSource.CreateLinkedTokenSource(
                            stopForks.Token,
                            deadline.Token
                        );
                        var admissionToken = admission.Token;
                        forks.Add(
                            Task.Run(
                                () => Fork(queue, handedBack, admissionToken, stopForks.Token),
                                CancellationToken.None
                            )
                        );
                        slotHeld = false;
                    }
                    finally
                    {
                        if (slotHeld)
                            _reader._readSlots.Return();
                    }
                }
                while (queue.TryDequeue(out var part))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await RunPart(part, _reader, _scope, cancellationToken);
                }
                await Task.WhenAll(forks);
            }
            catch
            {
                // The exporting transaction must outlive the forks, even if the request fails.
                await stopForks
                    .CancelAsync()
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                await Task.WhenAll(forks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
            finally
            {
                // Both paths above drained the forks, so none still holds the admission token.
                admission?.Dispose();
                deadline?.Dispose();
            }
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var part in handedBack)
                await RunPart(part, _reader, _scope, cancellationToken);
            _timings.Phase(phase, Stopwatch.GetElapsedTime(started), forks.Count);
        }

        private async Task Fork(
            ConcurrentQueue<ReadPart> queue,
            ConcurrentBag<ReadPart> handedBack,
            CancellationToken admissionToken,
            CancellationToken cancellationToken
        )
        {
            try
            {
                await using var services = _reader._scopeFactory.CreateAsyncScope();
                var reader = services.ServiceProvider.GetService<StockOwnershipReader>();
                var changes = services.ServiceProvider.GetService<HolderListChangeRepository>();
                var issuers = services.ServiceProvider.GetService<EquityIssuerRepository>();
                if (reader == null || changes == null || queue.IsEmpty)
                    return;

                var started = Stopwatch.GetTimestamp();
                var admitted = await changes.TryReadInImportedSnapshot(
                    _snapshotId,
                    async token =>
                    {
                        StockOwnershipScope scope = null;
                        var stockMoved = false;
                        while (queue.TryDequeue(out var part))
                        {
                            token.ThrowIfCancellationRequested();
                            if (
                                (part.Lane != null && reader.LaneLike(part.Lane) == null)
                                || (part.NeedsStock && (issuers == null || stockMoved))
                            )
                            {
                                handedBack.Add(part);
                                continue;
                            }
                            if (part.NeedsStock && scope == null)
                            {
                                // GetByIds includes presentation and the security/listing graph.
                                var stock = await issuers
                                    .GetByIds([_stockId])
                                    .AsSingleQuery()
                                    .FirstOrDefaultAsync(token);
                                // The request loaded its issuer before this snapshot started.
                                if (
                                    stock == null
                                    || StockOwnershipReader.ListingIdentity(stock)
                                        != ListingIdentity
                                )
                                {
                                    stockMoved = true;
                                    handedBack.Add(part);
                                    continue;
                                }
                                scope = _scope.On(stock);
                            }
                            await RunPart(part, reader, part.NeedsStock ? scope : _scope, token);
                        }
                    },
                    admissionToken,
                    cancellationToken
                );
                if (!admitted)
                {
                    // A saturated pool should not spend a new admission budget in later phases.
                    _forkAdmissionFailed = true;
                    _timings.Add("forkAdmissionFallback", Stopwatch.GetElapsedTime(started));
                }
            }
            finally
            {
                _reader._readSlots.Return();
            }
        }

        private async Task RunPart(
            ReadPart part,
            StockOwnershipReader reader,
            StockOwnershipScope scope,
            CancellationToken cancellationToken
        )
        {
            var started = Stopwatch.GetTimestamp();
            await part.Run(
                reader,
                part.Lane == null ? null : reader.LaneLike(part.Lane),
                scope,
                cancellationToken
            );
            var elapsed = Stopwatch.GetElapsedTime(started);
            LastCost[part.Name] = (long)elapsed.TotalMilliseconds;
            _timings.Add(part.Name, elapsed);
        }
    }

    // Elapsed milliseconds per part and phase, for the read's one log line; parts on other
    // threads add theirs as they finish.
    private sealed class LaneTimings
    {
        private readonly Lock _gate = new();
        private readonly List<string> _entries = [];

        public async Task<T> Time<T>(string name, Func<Task<T>> read)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                return await read();
            }
            finally
            {
                Add(name, Stopwatch.GetElapsedTime(started));
            }
        }

        public async Task Time(string name, Func<Task> read)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                await read();
            }
            finally
            {
                Add(name, Stopwatch.GetElapsedTime(started));
            }
        }

        public void Add(string name, TimeSpan elapsed) =>
            Append(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{name} {(long)elapsed.TotalMilliseconds}"
                )
            );

        public void Phase(string phase, TimeSpan elapsed, int forks) =>
            Append(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"[{phase} {(long)elapsed.TotalMilliseconds} on {forks} forks]"
                )
            );

        private void Append(string entry)
        {
            lock (_gate)
                _entries.Add(entry);
        }

        public override string ToString()
        {
            lock (_gate)
                return string.Join(", ", _entries);
        }
    }
}
