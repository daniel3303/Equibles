using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.AutoWiring;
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

    public async Task Import(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var configuredFloor = ToWeekStart(SyncDateResolver.Resolve(default, _workerOptions));
        var currentDatasetFloor = ToWeekStart(today.AddYears(-1).AddDays(7));
        var startWeek =
            configuredFloor > currentDatasetFloor ? configuredFloor : currentDatasetFloor;
        var endWeek = ToWeekStart(today);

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
        // securities' weekly volumes. The dataset-key bump above re-imports every week FINRA
        // still publishes; only weeks that have aged out of the rolling window stay corrupt.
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
        var compressedIndex = FinraClassShareSymbols.BuildCompressedIndex(
            tickerMap,
            StringComparer.Ordinal,
            secondaryListings
        );
        var scopeKey = FinraImportScope.ResolveListingImportScope(
            tickerMap,
            _workerOptions.TickersToSync
        );
        var completed = await _partitionTracker.GetCompleted(
            Dataset,
            scopeKey,
            startWeek,
            endWeek,
            cancellationToken
        );
        var weeks = CandidateWeeks(startWeek, endWeek, now.UtcDateTime, completed).ToList();

        _logger.LogInformation(
            "Reconciling {Attempted} FINRA off-exchange weekly partitions in {Start}..{End}; {Completed} already complete for scope {Scope}",
            weeks.Count,
            startWeek,
            endWeek,
            completed.Count,
            scopeKey
        );
        // A week's rows count for a listing once any of its days falls on or after the date its
        // symbol started naming the listing; earlier weeks belonged to the symbol's earlier holder.
        var symbolStarts = await _tickerMapService.LoadSymbolStarts(cancellationToken);
        // A former symbol names a renamed listing's week only when its recorded span holds every
        // day of it. Kept out of the scope hash like the starts.
        var formerSymbols = await _tickerMapService.LoadFormerSymbols(cancellationToken);
        var universe = ListingFormerSymbols.Universe(tickerMap);
        // A former symbol yields to every current line that holds it or its class-share spelling,
        // so a filtered import still leaves it to a holder outside the filter.
        var (holders, holderSecondary) =
            _workerOptions.TickersToSync?.Count > 0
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
        foreach (var week in weeks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lastDay = week.AddDays(6);
            var admitted = symbolStarts.Admitted(tickerMap, lastDay);
            await ImportWeek(
                week,
                admitted,
                symbolStarts.Admitted(compressedIndex, lastDay),
                ListingFormerSymbols.Recovered(
                    formerSymbols.Overlay(
                        admitted,
                        universe,
                        symbolStarts.Admitted(heldSpellings, lastDay),
                        week,
                        lastDay
                    ),
                    admitted
                ),
                scopeKey,
                now.UtcDateTime,
                cancellationToken
            );
        }
    }

    private static IEnumerable<DateOnly> CandidateWeeks(
        DateOnly startWeek,
        DateOnly endWeek,
        DateTime now,
        IReadOnlyDictionary<DateOnly, FinraImportPartition> completed
    )
    {
        var refreshCutoff = endWeek.AddDays(-7 * CorrectionLookbackWeeks);
        var refreshBefore = now - RecentPartitionRefreshInterval;

        for (var week = endWeek; week >= startWeek; week = week.AddDays(-7))
        {
            if (!completed.TryGetValue(week, out var partition))
            {
                yield return week;
                continue;
            }

            if (week >= refreshCutoff && partition.ImportedAt <= refreshBefore)
                yield return week;
        }
    }

    /// <param name="formerSymbols">The former symbols that name a listing of the map all week.</param>
    private async Task ImportWeek(
        DateOnly weekStartDate,
        IReadOnlyDictionary<string, EquityListingReference> tickerMap,
        IReadOnlyDictionary<string, EquityListingReference> compressedIndex,
        IReadOnlyDictionary<string, EquityListingReference> formerSymbols,
        string scopeKey,
        DateTime importedAt,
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
                return;
            }

            var publishedTiers = PublishedTiers(records);
            if (!CompletePublicationTiers.IsSubsetOf(publishedTiers))
            {
                LogMissingPublicationTiers(weekStartDate, publishedTiers);
                return;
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
            var imported = await UpsertWeek(
                merged.Values,
                recovered,
                weekStartDate,
                cancellationToken
            );
            await _partitionTracker.MarkImported(
                Dataset,
                scopeKey,
                weekStartDate,
                importedAt,
                cancellationToken
            );

            _logger.LogInformation(
                "Imported {Count} off-exchange volume records for week {Week}",
                imported,
                weekStartDate
            );
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to fetch off-exchange volume for week {Week}, leaving it retryable",
                weekStartDate
            );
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

    private async Task<int> UpsertWeek(
        IEnumerable<OffExchangeVolume> volumes,
        IEnumerable<OffExchangeVolume> recovered,
        DateOnly weekStartDate,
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
        // A current symbol map cannot prove another historical source spelling was the same instrument.
        // Validate the whole batch before changing tracked observations or marking the partition complete.
        foreach (var volume in validBatch)
            if (
                existing.TryGetValue(volume.EquityListingId, out var stored)
                && !string.Equals(
                    stored.ListedTicker,
                    volume.ListedTicker,
                    StringComparison.Ordinal
                )
            )
                throw new InvalidOperationException(
                    $"FINRA source attribution disagrees for listing {volume.EquityListingId}; original observations were retained."
                );
        // A former symbol's record never replaces a row stored under another symbol: the stored
        // row stands and the week still completes.
        var filedRecovered = validRecovered
            .Where(volume =>
                !existing.TryGetValue(volume.EquityListingId, out var stored)
                || string.Equals(stored.ListedTicker, volume.ListedTicker, StringComparison.Ordinal)
            )
            .ToList();
        foreach (var volume in validBatch.Concat(filedRecovered))
            UpsertVolume(repo, existing, volume);

        await repo.SaveChanges();
        return validBatch.Count + filedRecovered.Count;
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

    private static DateOnly ToWeekStart(DateOnly date)
    {
        var offset = ((int)date.DayOfWeek + 6) % 7;
        return date.AddDays(-offset);
    }
}
