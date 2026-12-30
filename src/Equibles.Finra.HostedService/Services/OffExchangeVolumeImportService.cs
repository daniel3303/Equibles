using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.AutoWiring;
using Equibles.Core.Calendars;
using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Finra.HostedService.Services;

[Service]
public class OffExchangeVolumeImportService
{
    // v2: v1 partitions were imported through the case-insensitive ticker map that folded
    // FINRA's lowercase sibling-security symbols onto common tickers. The bump orphans the v1
    // markers so every week still inside FINRA's rolling publication window (~1 year)
    // re-imports and the upsert replaces the corrupted totals; weeks that have aged out of the
    // window cannot be re-fetched and stay as stored.
    // v3: class-share symbol resolution (dot/compressed spellings onto stored dash tickers,
    // #4369) — the bump re-imports every week FINRA still publishes so dual-class weeks fill
    // in; weeks aged out of the ~1-year rolling window are unhealable and stay as stored.
    // v4 carries exact listing identity and replays FINRA's retained weekly window.
    public const string Dataset = "off-exchange-weekly-v4";
    private const int CorrectionLookbackWeeks = 8;
    private static readonly TimeSpan RecentPartitionRefreshInterval = TimeSpan.FromHours(24);
    private static readonly HashSet<string> CompletePublicationTiers = new(
        ["T1", "T2", "OTCE"],
        StringComparer.OrdinalIgnoreCase
    );

    private enum WeekImportOutcome
    {
        Succeeded,
        NotPublished,
        TransportError,
        Failed,
    }

    private sealed record AttributionConflict(
        Guid EquityListingId,
        string StoredTicker,
        string IncomingTicker
    );

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OffExchangeVolumeImportService> _logger;
    private readonly IFinraClient _finraClient;
    private readonly TickerMapService _tickerMapService;
    private readonly ErrorReporter _errorReporter;
    private readonly WorkerOptions _workerOptions;
    private readonly FinraImportPartitionTracker _partitionTracker;
    private readonly TimeProvider _timeProvider;

    public OffExchangeVolumeImportService(
        IServiceScopeFactory scopeFactory,
        ILogger<OffExchangeVolumeImportService> logger,
        IFinraClient finraClient,
        TickerMapService tickerMapService,
        ErrorReporter errorReporter,
        IOptions<WorkerOptions> workerOptions,
        FinraImportPartitionTracker partitionTracker,
        TimeProvider timeProvider
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _finraClient = finraClient;
        _tickerMapService = tickerMapService;
        _errorReporter = errorReporter;
        _workerOptions = workerOptions.Value;
        _partitionTracker = partitionTracker;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Adopts legacy <c>all</c> and <c>listings:*</c> partitions onto
    /// <see cref="FinraImportScope.WholeUniverseKey"/> when any remain unadopted. No-op with zero
    /// ticker-map queries once adopted.
    /// </summary>
    public async Task EnsureAdoptedIfLegacyExists(CancellationToken cancellationToken)
    {
        if (FinraImportScope.IsFiltered(_workerOptions.TickersToSync))
            return;

        var now = _timeProvider.GetUtcNow();
        var (startWeek, endWeek) = ResolveWeekBounds(now);
        if (startWeek > endWeek)
            return;

        using (var checkScope = _scopeFactory.CreateScope())
        {
            var partitionRepo =
                checkScope.ServiceProvider.GetRequiredService<FinraImportPartitionRepository>();
            if (
                !await FinraListingCoverageCoordinator.HasUnadoptedLegacyPartitions(
                    partitionRepo,
                    Dataset,
                    cancellationToken
                )
            )
                return;
        }

        var (tickerMap, _) = await BuildTickerMap(cancellationToken);
        if (tickerMap.Count == 0)
            return;

        var formerSymbols = await _tickerMapService.LoadFormerSymbols(cancellationToken);
        var activeFormerClaims = formerSymbols.ActiveClaims(
            ListingFormerSymbols.Universe(tickerMap)
        );
        await AdoptAndReconcile(
            tickerMap,
            activeFormerClaims,
            startWeek,
            endWeek,
            now.UtcDateTime,
            cancellationToken
        );
    }

    public async Task Import(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        var (startWeek, endWeek) = ResolveWeekBounds(now);

        if (startWeek > endWeek)
        {
            _logger.LogInformation(
                "Off-exchange volume sync floor {Week} is in the future; nothing to import",
                startWeek
            );
            return;
        }

        // Ordinal for the same reason as the daily lane: FINRA symbol casing is identity
        // (lowercase suffix = a different security), so a case-insensitive map merges two
        // securities' weekly volumes.
        var (tickerMap, secondaryListings) = await BuildTickerMap(cancellationToken);
        if (tickerMap.Count == 0)
        {
            _logger.LogInformation(
                "No common stocks resolved for FINRA off-exchange volume import; leaving partitions retryable"
            );
            return;
        }

        var compressedIndex = FinraClassShareSymbols.BuildCompressedIndex(
            tickerMap,
            StringComparer.Ordinal,
            secondaryListings
        );
        var isFiltered = FinraImportScope.IsFiltered(_workerOptions.TickersToSync);
        var scopeKey = isFiltered
            ? FinraImportScope.ResolveListingImportScope(tickerMap, _workerOptions.TickersToSync)
            : FinraImportScope.WholeUniverseKey;

        var universe = ListingFormerSymbols.Universe(tickerMap);
        var formerSymbols = await _tickerMapService.LoadFormerSymbols(cancellationToken);
        var activeFormerClaims = formerSymbols.ActiveClaims(universe);
        var eligibleClaimKeys = BuildEligibleClaimKeys(tickerMap, activeFormerClaims);

        if (!isFiltered)
            await AdoptAndReconcile(
                tickerMap,
                activeFormerClaims,
                startWeek,
                endWeek,
                now.UtcDateTime,
                cancellationToken
            );

        var completed = await _partitionTracker.GetCompleted(
            Dataset,
            scopeKey,
            startWeek,
            endWeek,
            cancellationToken
        );
        var owedRows = isFiltered
            ? []
            : await LoadAndPruneOwedRows(
                eligibleClaimKeys,
                startWeek,
                endWeek,
                now.UtcDateTime,
                cancellationToken
            );

        var refreshCutoff = endWeek.AddDays(-7 * CorrectionLookbackWeeks);
        var refreshBefore = now.UtcDateTime - RecentPartitionRefreshInterval;
        var weeks = CandidateWeeks(
                startWeek,
                endWeek,
                refreshCutoff,
                refreshBefore,
                completed,
                owedRows
            )
            .ToList();

        _logger.LogInformation(
            "Reconciling {Attempted} FINRA off-exchange weekly partitions in {Start}..{End}; {Completed} already complete for scope {Scope}",
            weeks.Count,
            startWeek,
            endWeek,
            completed.Count,
            scopeKey
        );
        if (weeks.Count == 0)
            return;

        // A week's rows count for a listing once any of its days falls on or after the date its
        // symbol started naming the listing; earlier weeks belonged to the symbol's earlier holder.
        var symbolStarts = await _tickerMapService.LoadSymbolStarts(cancellationToken);
        // A former symbol yields to every current line that holds it or its class-share spelling,
        // so a filtered import still leaves it to a holder outside the filter.
        var (holders, holderSecondary) = isFiltered
            ? await _tickerMapService.BuildUnfilteredNativeListed(
                cancellationToken,
                StringComparer.Ordinal
            )
            : (tickerMap, secondaryListings);
        var heldSpellings = FinraClassShareSymbols.WithCompressedSpellings(
            holders,
            StringComparer.Ordinal,
            holderSecondary
        );

        var unpublishedWeeks = new HashSet<DateOnly>();

        foreach (var week in weeks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lastDay = week.AddDays(6);
            var admitted = symbolStarts.Admitted(tickerMap, lastDay);
            var admittedCompressed = symbolStarts.Admitted(compressedIndex, lastDay);
            var recovered = ListingFormerSymbols.Recovered(
                formerSymbols.Overlay(
                    admitted,
                    universe,
                    symbolStarts.Admitted(heldSpellings, lastDay),
                    week,
                    lastDay
                ),
                admitted
            );

            var isMarked = completed.ContainsKey(week);
            var needsWholeMarket = !isMarked || isFiltered || week >= refreshCutoff;

            if (needsWholeMarket)
            {
                var outcome = await ImportWeek(
                    week,
                    admitted,
                    admittedCompressed,
                    recovered,
                    scopeKey,
                    now.UtcDateTime,
                    alreadyMarked: isMarked,
                    isUnfiltered: !isFiltered,
                    cancellationToken
                );
                if (outcome == WeekImportOutcome.NotPublished && !isMarked)
                    unpublishedWeeks.Add(week);
                else if (outcome == WeekImportOutcome.Succeeded && !isFiltered)
                    await AdvanceOwedCursorsForWholeMarketWeek(
                        eligibleClaimKeys,
                        unpublishedWeeks,
                        week,
                        startWeek,
                        now.UtcDateTime,
                        cancellationToken
                    );
            }
            else
            {
                var outcome = await ImportWeekDelta(
                    week,
                    admitted,
                    admittedCompressed,
                    recovered,
                    eligibleClaimKeys,
                    unpublishedWeeks,
                    startWeek,
                    now.UtcDateTime,
                    cancellationToken
                );
                if (outcome == WeekImportOutcome.TransportError)
                    return;
            }
        }
    }

    private (DateOnly StartWeek, DateOnly EndWeek) ResolveWeekBounds(DateTimeOffset now)
    {
        var today = UsMarketCalendar.EasternDate(now);
        var configuredFloor = ToWeekStart(SyncDateResolver.Resolve(default, _workerOptions));
        var currentDatasetFloor = ToWeekStart(today.AddYears(-1).AddDays(7));
        var startWeek =
            configuredFloor > currentDatasetFloor ? configuredFloor : currentDatasetFloor;
        var endWeek = ToWeekStart(today);
        return (startWeek, endWeek);
    }

    private async Task<(
        Dictionary<string, EquityListingReference> TickerMap,
        Dictionary<string, EquityListingReference> SecondaryListings
    )> BuildTickerMap(CancellationToken cancellationToken)
    {
        var tickerMap = await _tickerMapService.BuildNativeListed(
            _workerOptions.TickersToSync,
            cancellationToken,
            StringComparer.Ordinal
        );
        var secondaryListings = await _tickerMapService.BuildSecondaryNativeListed(
            tickerMap.Keys,
            _workerOptions.TickersToSync,
            cancellationToken,
            StringComparer.Ordinal
        );
        foreach (var (ticker, listing) in secondaryListings)
            tickerMap.TryAdd(ticker, listing);
        return (tickerMap, secondaryListings);
    }

    private static HashSet<(Guid EquityListingId, string SourceTicker)> BuildEligibleClaimKeys(
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> activeFormerClaims
    )
    {
        var keys = new HashSet<(Guid, string)>(tickerMap.Count + activeFormerClaims.Count);
        foreach (var (ticker, listing) in tickerMap)
            keys.Add((listing.EquityListingId, ticker));
        foreach (var claim in activeFormerClaims)
            keys.Add(claim);
        return keys;
    }

    private async Task AdoptAndReconcile(
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> activeFormerClaims,
        DateOnly startWeek,
        DateOnly endWeek,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var coverageRepo =
            scope.ServiceProvider.GetRequiredService<FinraListingCoverageRepository>();
        var partitionRepo =
            scope.ServiceProvider.GetRequiredService<FinraImportPartitionRepository>();
        var volumeRepo = scope.ServiceProvider.GetRequiredService<OffExchangeVolumeRepository>();
        await FinraListingCoverageCoordinator.AdoptAndReconcile(
            coverageRepo,
            partitionRepo,
            Dataset,
            tickerMap,
            activeFormerClaims,
            async ct =>
                (
                    await volumeRepo
                        .GetAll()
                        .Select(row => row.EquityListingId)
                        .Distinct()
                        .ToListAsync(ct)
                ).ToHashSet(),
            startWeek,
            endWeek,
            now,
            isWeekly: true,
            cancellationToken
        );
    }

    private async Task<List<FinraListingCoverage>> LoadAndPruneOwedRows(
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> eligibleClaimKeys,
        DateOnly startWeek,
        DateOnly endWeek,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var coverageRepo =
            scope.ServiceProvider.GetRequiredService<FinraListingCoverageRepository>();
        var rows = await coverageRepo.GetOwed(Dataset).ToListAsync(cancellationToken);
        var pruned = false;
        var remaining = new List<FinraListingCoverage>(rows.Count);
        foreach (
            var row in rows.Where(row =>
                eligibleClaimKeys.Contains((row.EquityListingId, row.SourceTicker))
            )
        )
        {
            if (FinraListingCoverageCoordinator.PruneEmptyWeeklyRange(row, startWeek, endWeek, now))
                pruned = true;
            else
                remaining.Add(row);
        }

        if (pruned)
            await coverageRepo.SaveChanges();
        return remaining;
    }

    private async Task AdvanceOwedCursorsForWholeMarketWeek(
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> eligibleClaimKeys,
        IReadOnlySet<DateOnly> unpublishedWeeks,
        DateOnly week,
        DateOnly startWeek,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var coverageRepo =
            scope.ServiceProvider.GetRequiredService<FinraListingCoverageRepository>();
        var owedRows = await coverageRepo
            .GetOwed(Dataset)
            .Where(row => row.OwedFrom <= week && row.OwedThrough >= week)
            .ToListAsync(cancellationToken);
        var changed = false;
        foreach (
            var row in owedRows.Where(row =>
                eligibleClaimKeys.Contains((row.EquityListingId, row.SourceTicker))
            )
        )
        {
            if (
                FinraListingCoverageCoordinator.AdvanceWeeklyCursor(
                    row,
                    week,
                    startWeek,
                    now,
                    unpublishedWeeks
                )
            )
                changed = true;
        }
        if (changed)
            await coverageRepo.SaveChanges();
    }

    // Weekly off-exchange always drains owed weeks immediately on normal cycles: FINRA's ~1-year
    // rolling window drops old weeks, so holding them back risks permanently losing them.
    private static IEnumerable<DateOnly> CandidateWeeks(
        DateOnly startWeek,
        DateOnly endWeek,
        DateOnly refreshCutoff,
        DateTime refreshBefore,
        IReadOnlyDictionary<DateOnly, FinraImportPartition> completed,
        IReadOnlyCollection<FinraListingCoverage> owedRows
    )
    {
        for (var week = endWeek; week >= startWeek; week = week.AddDays(-7))
        {
            if (!completed.TryGetValue(week, out var partition))
            {
                yield return week;
                continue;
            }

            if (week >= refreshCutoff && partition.ImportedAt <= refreshBefore)
            {
                yield return week;
                continue;
            }

            if (
                owedRows.Any(row =>
                    row.OwedFrom is { } from
                    && row.OwedThrough is { } through
                    && from <= week
                    && week <= through
                )
            )
                yield return week;
        }
    }

    /// <param name="formerSymbols">The former symbols that name a listing of the map all week.</param>
    private async Task<WeekImportOutcome> ImportWeek(
        DateOnly weekStartDate,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlyDictionary<string, EquityListingReference> compressedIndex,
        IReadOnlyDictionary<string, EquityListingReference> formerSymbols,
        string scopeKey,
        DateTime importedAt,
        bool alreadyMarked,
        bool isUnfiltered,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var records = await _finraClient.GetWeeklyOffExchangeVolume(weekStartDate);
            if (records.Count == 0)
            {
                _logger.LogDebug(
                    "No off-exchange volume data for week {Week}, leaving it retryable",
                    weekStartDate
                );
                return WeekImportOutcome.NotPublished;
            }

            var publishedTiers = PublishedTiers(records);
            if (!CompletePublicationTiers.IsSubsetOf(publishedTiers))
            {
                LogMissingPublicationTiers(weekStartDate, publishedTiers);
                return WeekImportOutcome.NotPublished;
            }

            var merged = OffExchangeVolumeMerger.Merge(
                records,
                tickerMap,
                compressedIndex,
                weekStartDate
            );
            // A former symbol sees only the records no current symbol resolved, class-share
            // spellings included, and files only where its listing's current symbol traded nothing
            // that week. Its symbols carry no separator, so no class-share bridge applies.
            var recovered = OffExchangeVolumeMerger
                .Merge(
                    records.Where(record =>
                        !FinraClassShareSymbols.TryResolve(
                            tickerMap,
                            compressedIndex,
                            record.Symbol,
                            out _
                        )
                    ),
                    formerSymbols,
                    new Dictionary<string, EquityListingReference>(),
                    weekStartDate
                )
                .Values.Where(volume => !merged.ContainsKey(volume.EquityListingId))
                .ToList();
            var (imported, newConflicts) = await UpsertWeek(
                merged.Values,
                recovered,
                weekStartDate,
                isolateConflicts: alreadyMarked && isUnfiltered,
                importedAt,
                cancellationToken
            );
            await _partitionTracker.MarkImported(
                Dataset,
                scopeKey,
                weekStartDate,
                importedAt,
                cancellationToken
            );
            await ReportAttributionConflicts(weekStartDate, newConflicts);

            _logger.LogInformation(
                "Imported {Count} off-exchange volume records for week {Week}",
                imported,
                weekStartDate
            );
            return WeekImportOutcome.Succeeded;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to fetch off-exchange volume for week {Week}, leaving it retryable",
                weekStartDate
            );
            return WeekImportOutcome.TransportError;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error importing off-exchange volume for week {Week}",
                weekStartDate
            );
            await _errorReporter.Report(
                ErrorSource.FinraScraper,
                "OffExchangeVolume.ImportWeek",
                ex,
                $"week: {weekStartDate}"
            );
            return WeekImportOutcome.Failed;
        }
    }

    private async Task<WeekImportOutcome> ImportWeekDelta(
        DateOnly weekStartDate,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlyDictionary<string, EquityListingReference> compressedIndex,
        IReadOnlyDictionary<string, EquityListingReference> formerSymbols,
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> eligibleClaimKeys,
        IReadOnlySet<DateOnly> unpublishedWeeks,
        DateOnly startWeek,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var records = await _finraClient.GetWeeklyOffExchangeVolume(weekStartDate);
            if (records.Count == 0)
            {
                _logger.LogDebug(
                    "No off-exchange volume data for owed backfill week {Week}, leaving it retryable",
                    weekStartDate
                );
                return WeekImportOutcome.NotPublished;
            }

            var publishedTiers = PublishedTiers(records);
            if (!CompletePublicationTiers.IsSubsetOf(publishedTiers))
            {
                LogMissingPublicationTiers(weekStartDate, publishedTiers);
                return WeekImportOutcome.NotPublished;
            }

            var merged = OffExchangeVolumeMerger.Merge(
                records,
                tickerMap,
                compressedIndex,
                weekStartDate
            );
            var recovered = OffExchangeVolumeMerger
                .Merge(
                    records.Where(record =>
                        !FinraClassShareSymbols.TryResolve(
                            tickerMap,
                            compressedIndex,
                            record.Symbol,
                            out _
                        )
                    ),
                    formerSymbols,
                    new Dictionary<string, EquityListingReference>(),
                    weekStartDate
                )
                .Values.Where(volume => !merged.ContainsKey(volume.EquityListingId))
                .ToList();
            var (imported, newConflicts) = await UpsertWeekDelta(
                merged.Values,
                recovered,
                eligibleClaimKeys,
                unpublishedWeeks,
                weekStartDate,
                startWeek,
                now,
                cancellationToken
            );
            await ReportAttributionConflicts(weekStartDate, newConflicts);

            _logger.LogInformation(
                "Backfilled {Count} owed off-exchange volume records for week {Week}",
                imported,
                weekStartDate
            );
            return WeekImportOutcome.Succeeded;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to fetch off-exchange volume for owed backfill week {Week}; stopping drain",
                weekStartDate
            );
            return WeekImportOutcome.TransportError;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error backfilling owed off-exchange volume for week {Week}",
                weekStartDate
            );
            await _errorReporter.Report(
                ErrorSource.FinraScraper,
                "OffExchangeVolume.BackfillOwedWeek",
                ex,
                $"week: {weekStartDate}"
            );
            return WeekImportOutcome.Failed;
        }
    }

    private static HashSet<string> PublishedTiers(List<OffExchangeWeeklyRecord> records)
    {
        return records
            .Where(record => !string.IsNullOrWhiteSpace(record.TierIdentifier))
            .Select(record => record.TierIdentifier)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private void LogMissingPublicationTiers(
        DateOnly weekStartDate,
        IReadOnlySet<string> publishedTiers
    )
    {
        var missing = CompletePublicationTiers
            .Where(tier => !publishedTiers.Contains(tier))
            .OrderBy(tier => tier, StringComparer.Ordinal)
            .ToList();
        _logger.LogInformation(
            "Off-exchange week {Week} is still awaiting FINRA tiers {MissingTiers}",
            weekStartDate,
            string.Join(", ", missing)
        );
    }

    private async Task<(int Imported, List<AttributionConflict> NewConflicts)> UpsertWeek(
        IEnumerable<OffExchangeVolume> volumes,
        IEnumerable<OffExchangeVolume> recovered,
        DateOnly weekStartDate,
        bool isolateConflicts,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var listingRepo = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var repo = scope.ServiceProvider.GetRequiredService<OffExchangeVolumeRepository>();

        var batch = volumes.ToList();
        var recoveredBatch = recovered.ToList();
        var listingIds = batch
            .Concat(recoveredBatch)
            .Select(row => row.EquityListingId)
            .Distinct()
            .ToList();
        var retainedIds = (
            await listingRepo
                .GetAll()
                .Where(row => listingIds.Contains(row.Id))
                .Select(row => row.Id)
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        var validBatch = batch.Where(row => retainedIds.Contains(row.EquityListingId)).ToList();
        var validRecovered = recoveredBatch
            .Where(row => retainedIds.Contains(row.EquityListingId))
            .ToList();
        LogDroppedRows(
            batch.Count + recoveredBatch.Count - validBatch.Count - validRecovered.Count,
            weekStartDate
        );

        var existing = await repo.GetByWeek(weekStartDate)
            .ToDictionaryAsync(volume => volume.EquityListingId, cancellationToken);
        var newConflicts = new List<AttributionConflict>();
        var writableBatch = new List<OffExchangeVolume>(validBatch.Count);
        var conflictedVolumes = new List<(OffExchangeVolume Volume, string StoredTicker)>();

        foreach (var volume in validBatch)
        {
            if (
                existing.TryGetValue(volume.EquityListingId, out var stored)
                && !string.Equals(
                    stored.ListedTicker,
                    volume.ListedTicker,
                    StringComparison.Ordinal
                )
            )
            {
                if (!isolateConflicts)
                    throw new InvalidOperationException(
                        $"FINRA source attribution disagrees for listing {volume.EquityListingId}; original observations were retained."
                    );
                conflictedVolumes.Add((volume, stored.ListedTicker));
                continue;
            }
            writableBatch.Add(volume);
        }

        if (conflictedVolumes.Count > 0)
        {
            var coverageRepo =
                scope.ServiceProvider.GetRequiredService<FinraListingCoverageRepository>();
            var conflictIds = conflictedVolumes
                .Select(entry => entry.Volume.EquityListingId)
                .Distinct()
                .ToList();
            var coverageRows = await coverageRepo
                .GetByDataset(Dataset)
                .Where(row => conflictIds.Contains(row.EquityListingId))
                .ToListAsync(cancellationToken);
            RecordConflictsOnCoverage(
                coverageRows,
                conflictedVolumes,
                weekStartDate,
                now,
                newConflicts
            );
        }

        // A former symbol's record never replaces a row stored under another symbol: the stored
        // row stands and the week still completes.
        var filedRecovered = validRecovered
            .Where(volume =>
                !existing.TryGetValue(volume.EquityListingId, out var stored)
                || string.Equals(stored.ListedTicker, volume.ListedTicker, StringComparison.Ordinal)
            )
            .ToList();
        foreach (var volume in writableBatch.Concat(filedRecovered))
            UpsertVolume(repo, existing, volume);

        await repo.SaveChanges();
        return (writableBatch.Count + filedRecovered.Count, newConflicts);
    }

    private async Task<(int Imported, List<AttributionConflict> NewConflicts)> UpsertWeekDelta(
        IEnumerable<OffExchangeVolume> volumes,
        IEnumerable<OffExchangeVolume> recovered,
        IReadOnlySet<(Guid EquityListingId, string SourceTicker)> eligibleClaimKeys,
        IReadOnlySet<DateOnly> unpublishedWeeks,
        DateOnly weekStartDate,
        DateOnly startWeek,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var listingRepo = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var repo = scope.ServiceProvider.GetRequiredService<OffExchangeVolumeRepository>();
        var coverageRepo =
            scope.ServiceProvider.GetRequiredService<FinraListingCoverageRepository>();

        var owedRows = (
            await coverageRepo
                .GetOwed(Dataset)
                .Where(row => row.OwedFrom <= weekStartDate && row.OwedThrough >= weekStartDate)
                .ToListAsync(cancellationToken)
        )
            .Where(row => eligibleClaimKeys.Contains((row.EquityListingId, row.SourceTicker)))
            .ToList();
        if (owedRows.Count == 0)
            return (0, []);

        var owedListingIds = owedRows.Select(row => row.EquityListingId).ToHashSet();
        var batch = volumes.Where(row => owedListingIds.Contains(row.EquityListingId)).ToList();
        var recoveredBatch = recovered
            .Where(row => owedListingIds.Contains(row.EquityListingId))
            .ToList();
        var listingIds = batch
            .Concat(recoveredBatch)
            .Select(row => row.EquityListingId)
            .Distinct()
            .ToList();
        var retainedIds =
            listingIds.Count == 0
                ? new HashSet<Guid>()
                : (
                    await listingRepo
                        .GetAll()
                        .Where(row => listingIds.Contains(row.Id))
                        .Select(row => row.Id)
                        .ToListAsync(cancellationToken)
                ).ToHashSet();
        var validBatch = batch.Where(row => retainedIds.Contains(row.EquityListingId)).ToList();
        var validRecovered = recoveredBatch
            .Where(row => retainedIds.Contains(row.EquityListingId))
            .ToList();
        LogDroppedRows(
            batch.Count + recoveredBatch.Count - validBatch.Count - validRecovered.Count,
            weekStartDate
        );

        var existing = await repo.GetByWeek(weekStartDate)
            .Where(volume => owedListingIds.Contains(volume.EquityListingId))
            .ToDictionaryAsync(volume => volume.EquityListingId, cancellationToken);

        var newConflicts = new List<AttributionConflict>();
        var writableBatch = new List<OffExchangeVolume>(validBatch.Count);
        var conflictedVolumes = new List<(OffExchangeVolume Volume, string StoredTicker)>();
        foreach (var volume in validBatch)
        {
            if (
                existing.TryGetValue(volume.EquityListingId, out var stored)
                && !string.Equals(
                    stored.ListedTicker,
                    volume.ListedTicker,
                    StringComparison.Ordinal
                )
            )
            {
                conflictedVolumes.Add((volume, stored.ListedTicker));
                continue;
            }
            writableBatch.Add(volume);
        }

        if (conflictedVolumes.Count > 0)
            RecordConflictsOnCoverage(
                owedRows,
                conflictedVolumes,
                weekStartDate,
                now,
                newConflicts
            );

        var filedRecovered = validRecovered
            .Where(volume =>
                !existing.TryGetValue(volume.EquityListingId, out var stored)
                || string.Equals(stored.ListedTicker, volume.ListedTicker, StringComparison.Ordinal)
            )
            .ToList();
        foreach (var volume in writableBatch.Concat(filedRecovered))
            UpsertVolume(repo, existing, volume);

        foreach (var row in owedRows)
            FinraListingCoverageCoordinator.AdvanceWeeklyCursor(
                row,
                weekStartDate,
                startWeek,
                now,
                unpublishedWeeks
            );

        // Upserts and cursor advances share the same scoped DbContext and commit atomically.
        await repo.SaveChanges();
        return (writableBatch.Count + filedRecovered.Count, newConflicts);
    }

    private static void RecordConflictsOnCoverage(
        List<FinraListingCoverage> coverageRows,
        List<(OffExchangeVolume Volume, string StoredTicker)> conflicts,
        DateOnly weekStartDate,
        DateTime now,
        List<AttributionConflict> newConflicts
    )
    {
        foreach (var (volume, storedTicker) in conflicts)
        {
            var matching = coverageRows
                .Where(row =>
                    row.EquityListingId == volume.EquityListingId
                    && string.Equals(
                        row.SourceTicker,
                        volume.ListedTicker,
                        StringComparison.Ordinal
                    )
                )
                .ToList();
            if (matching.Count == 0)
                matching = coverageRows
                    .Where(row => row.EquityListingId == volume.EquityListingId)
                    .ToList();

            var alreadyRecorded =
                matching.Count > 0 && matching.All(row => row.LastConflictDate == weekStartDate);
            foreach (var row in matching)
            {
                row.LastConflictDate = weekStartDate;
                row.UpdatedAt = now;
            }

            if (!alreadyRecorded)
                newConflicts.Add(
                    new AttributionConflict(
                        volume.EquityListingId,
                        storedTicker,
                        volume.ListedTicker
                    )
                );
        }
    }

    private async Task ReportAttributionConflicts(
        DateOnly weekStartDate,
        List<AttributionConflict> conflicts
    )
    {
        foreach (var conflict in conflicts)
        {
            var message =
                $"FINRA source attribution disagrees for listing {conflict.EquityListingId} on week {weekStartDate}: stored {conflict.StoredTicker}, incoming {conflict.IncomingTicker}; original observations were retained.";
            _logger.LogWarning(
                "FINRA source attribution disagrees for listing {ListingId} on week {Week}: stored {StoredTicker}, incoming {IncomingTicker}; original observations were retained",
                conflict.EquityListingId,
                weekStartDate,
                conflict.StoredTicker,
                conflict.IncomingTicker
            );
            await _errorReporter.Report(
                ErrorSource.FinraScraper,
                "OffExchangeVolume.AttributionConflict",
                message,
                stackTrace: null,
                requestSummary: $"week: {weekStartDate}, listing: {conflict.EquityListingId}"
            );
        }
    }

    private void LogDroppedRows(int dropped, DateOnly weekStartDate)
    {
        if (dropped == 0)
            return;

        _logger.LogWarning(
            "Dropped {Dropped} off-exchange volume rows for week {Week} referencing listing IDs no longer in the database",
            dropped,
            weekStartDate
        );
    }

    private static void UpsertVolume(
        OffExchangeVolumeRepository repository,
        IReadOnlyDictionary<Guid, OffExchangeVolume> existing,
        OffExchangeVolume volume
    )
    {
        var key = volume.EquityListingId;
        if (!existing.TryGetValue(key, out var current))
        {
            repository.Add(volume);
            return;
        }

        current.AtsVolume = volume.AtsVolume;
        current.AtsTradeCount = volume.AtsTradeCount;
        current.NonAtsOtcVolume = volume.NonAtsOtcVolume;
        current.NonAtsOtcTradeCount = volume.NonAtsOtcTradeCount;
    }

    private static DateOnly ToWeekStart(DateOnly date) =>
        FinraListingCoverageCoordinator.ToWeekStart(date);
}
