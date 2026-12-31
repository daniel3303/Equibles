using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.EquityMarkets.Data.Catalog;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Finra.BusinessLogic;
using Equibles.Finra.BusinessLogic.Models;
using Equibles.Finra.Data.Models;
using Equibles.Finra.Repositories;
using Equibles.Integrations.Finra.Contracts;
using Equibles.Integrations.Finra.Models;
using Equibles.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Finra.HostedService.Services;

[Service]
public class ShortInterestImportService
{
    private const int InsertBatchSize = 1000;
    private const int FilteredSymbolLimit = 5000;
    private const int CorrectionLookbackDays = 45;

    // FINRA's market class of the lines quoted over the counter, SEC filers' and foreign companies' alike.
    private const string OverTheCounterClass = "OTC";

    // FINRA's flag on a row whose settlement cycle holds a split of the security; it is null otherwise.
    private const string SplitFlag = "S";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ShortInterestImportService> _logger;
    private readonly IFinraClient _finraClient;
    private readonly TickerMapService _tickerMapService;
    private readonly ErrorReporter _errorReporter;
    private readonly WorkerOptions _workerOptions;
    private readonly OverTheCounterUnlistedLines _unlistedLines;

    public ShortInterestImportService(
        IServiceScopeFactory scopeFactory,
        ILogger<ShortInterestImportService> logger,
        IFinraClient finraClient,
        TickerMapService tickerMapService,
        ErrorReporter errorReporter,
        IOptions<WorkerOptions> workerOptions,
        OverTheCounterUnlistedLines unlistedLines
    )
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _finraClient = finraClient;
        _tickerMapService = tickerMapService;
        _errorReporter = errorReporter;
        _workerOptions = workerOptions.Value;
        _unlistedLines = unlistedLines;
    }

    public async Task Import(CancellationToken cancellationToken)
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
        var overTheCounter = await LoadOverTheCounterLines(cancellationToken);
        var requested = _workerOptions.TickersToSync;
        var overTheCounterClaims = overTheCounter
            .Claims.Where(line =>
                line.Active
                && (
                    requested is not { Count: > 0 } || requested.Contains(line.Listing.ListedTicker)
                )
            )
            .ToList();
        if (tickerMap.Count == 0 && overTheCounterClaims.Count == 0)
        {
            _logger.LogInformation("No stocks to track for short interest import");
            return;
        }

        var trackedListings = tickerMap.Values.Select(row => row.EquityListingId).ToHashSet();
        var reverseMap = tickerMap
            .GroupBy(kvp => kvp.Value.EquityListingId)
            .ToDictionary(
                group => group.Key,
                group => group.Select(kvp => kvp.Key).Distinct(StringComparer.Ordinal).ToList()
            );
        // FINRA's consolidated short-interest API spells class shares compressed ("BRKB" for
        // BRK-B), so a raw ticker lookup dropped every class-share record — whole issuers had
        // zero rows across all history (#4369). The per-date missing-stock check below makes
        // the heal automatic once resolution works: every stored date re-fetches its missing
        // stocks on the next cycle.
        var compressedIndex = FinraClassShareSymbols.BuildCompressedIndex(
            tickerMap,
            StringComparer.Ordinal,
            secondaryListings
        );

        HashSet<DateOnly> knownDates;
        using (var scope = _scopeFactory.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<ShortInterestRepository>();
            var dates = await repo.GetAllSettlementDates().ToListAsync(cancellationToken);
            knownDates = dates.ToHashSet();
        }

        // Only the stored dates bound what is asked for next; the recorded ones are added below.
        var minKnownDate = knownDates.Count > 0 ? knownDates.Min() : default;
        var maxKnownDate = knownDates.Count > 0 ? knownDates.Max() : default;
        var minDate = SyncDateResolver.Resolve(default, _workerOptions);

        List<DateOnly> newDates;
        try
        {
            if (knownDates.Count == 0)
            {
                // Empty store: discover every settlement date; the floor filter below bounds it.
                newDates = await _finraClient.GetShortInterestSettlementDates();
            }
            else
            {
                // Forward: settlement dates published since the newest stored one.
                newDates = await _finraClient.GetShortInterestSettlementDatesAfter(maxKnownDate);

                // Backfill: settlement dates between the floor and the oldest stored one. A
                // fresh deployment starts with only recent data, so without this the years of
                // FINRA history below the earliest stored date could never be filled. Each
                // cycle the window shrinks as older dates import; once it bottoms out at
                // FINRA's earliest available date this is a single empty discovery call
                // (the date-range filter matches no rows, so paging stops on the first page).
                if (minKnownDate > minDate)
                {
                    var backfillDates = await _finraClient.GetShortInterestSettlementDatesBetween(
                        minDate,
                        minKnownDate.AddDays(-1)
                    );
                    if (backfillDates is { Count: > 0 })
                    {
                        newDates.AddRange(backfillDates);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to discover settlement dates from FINRA");
            await _errorReporter.Report(
                ErrorSource.FinraScraper,
                "ShortInterest.DiscoverDates",
                ex
            );
            return;
        }

        var allDates = new HashSet<DateOnly>(knownDates);
        allDates.UnionWith(newDates);
        if (ReconcilesReusedSymbols)
            allDates.UnionWith(await RecordSettlements(newDates, cancellationToken));

        var datesToProcess = allDates.Where(d => d >= minDate).OrderByDescending(d => d).ToList();

        if (datesToProcess.Count == 0)
        {
            _logger.LogInformation("No settlement dates to process");
            return;
        }

        _logger.LogInformation(
            "Processing {Total} settlement dates ({New} new, checking {Known} existing for gaps)",
            datesToProcess.Count,
            newDates.Count,
            datesToProcess.Count - newDates.Count
        );

        var totalImported = 0;
        var datesSkipped = 0;

        var correctionFloor = DateOnly
            .FromDateTime(DateTime.UtcNow)
            .AddDays(-CorrectionLookbackDays);
        // A settlement before the date a listing's symbol started naming it reports the symbol's
        // earlier holder: the listing is neither imported nor counted missing on that date, so the
        // gap retry never asks for it again.
        var symbolStarts = await _tickerMapService.LoadSymbolStarts(cancellationToken);
        // A settlement within a former symbol's recorded span reports the renamed listing under
        // that symbol: the listing is tracked on it and its gap retry asks for the symbol too.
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
        // The newest stored date dates every market-wide read, so a date without another listing's row
        // takes these lines only in a deployment that tracks no US listing and never stored one.
        var linesMayOpenDates =
            overTheCounterClaims.Count > 0
            && tickerMap.Count == 0
            && !await HoldsOtherListings(cancellationToken);
        foreach (var date in datesToProcess)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var admittedMap = symbolStarts.Admitted(tickerMap, date);
            var overlaid = formerSymbols.Overlay(
                admittedMap,
                universe,
                symbolStarts.Admitted(heldSpellings, date),
                date
            );
            var recovered = ListingFormerSymbols.Recovered(overlaid, admittedMap);
            var imported = await ImportDate(
                date,
                admittedMap,
                symbolStarts.Admitted(compressedIndex, date),
                recovered,
                recovered.Count == 0 ? reverseMap : WithFormerSymbols(reverseMap, recovered),
                ReferenceEquals(overlaid, tickerMap)
                    ? trackedListings
                    : overlaid.Values.Select(row => row.EquityListingId).ToHashSet(),
                overTheCounterClaims
                    .Where(line => line.Takes(date))
                    .ToDictionary(line => line.Listing.ListedTicker, line => line.Listing),
                overTheCounter.ListingIds,
                linesMayOpenDates,
                correctionFloor,
                cancellationToken
            );

            if (imported < 0)
                datesSkipped++;
            else
                totalImported += imported;
        }

        _logger.LogInformation(
            "Short interest import complete: {Imported} records imported, {Skipped} dates skipped (already complete)",
            totalImported,
            datesSkipped
        );
    }

    private bool ReconcilesReusedSymbols =>
        _workerOptions.ReconcileReusedFundSymbols || _workerOptions.ReconcileReusedCompanySymbols;

    // Recorded before any row is refused: a settlement left without a row between stored ones is found
    // by no later request.
    private async Task<List<DateOnly>> RecordSettlements(
        IReadOnlyCollection<DateOnly> published,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var repository =
            scope.ServiceProvider.GetRequiredService<ShortInterestSettlementRepository>();
        await repository.Record(published, cancellationToken);
        return await repository
            .GetAll()
            .Select(row => row.SettlementDate)
            .ToListAsync(cancellationToken);
    }

    private async Task<OverTheCounterLines> LoadOverTheCounterLines(
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<OverTheCounterLineRule>()
            .Load(cancellationToken);
    }

    // The request spellings of each listing plus the former symbols that name it on the date.
    private static Dictionary<Guid, List<string>> WithFormerSymbols(
        Dictionary<Guid, List<string>> reverseMap,
        Dictionary<string, EquityListingReference> formerSymbols
    )
    {
        var extended = new Dictionary<Guid, List<string>>(reverseMap);
        foreach (var (symbol, listing) in formerSymbols)
        {
            extended[listing.EquityListingId] =
            [
                .. extended.GetValueOrDefault(listing.EquityListingId, []),
                symbol,
            ];
        }
        return extended;
    }

    /// <returns>Number of records imported, or -1 if the date was already complete.</returns>
    /// <param name="formerSymbols">The former symbols that name a listing of the map that day.</param>
    /// <param name="overTheCounter">
    /// The foreign companies' over-the-counter lines that may take the date's rows, by symbol.
    /// </param>
    /// <param name="overTheCounterIds">Every such line, whether or not it may take a row.</param>
    /// <param name="linesMayOpenDates">Whether these lines may be a date's only rows.</param>
    private async Task<int> ImportDate(
        DateOnly date,
        Dictionary<string, EquityListingReference> tickerMap,
        Dictionary<string, EquityListingReference> compressedIndex,
        Dictionary<string, EquityListingReference> formerSymbols,
        Dictionary<Guid, List<string>> reverseMap,
        HashSet<Guid> trackedListings,
        Dictionary<string, EquityListingReference> overTheCounter,
        IReadOnlySet<Guid> overTheCounterIds,
        bool linesMayOpenDates,
        DateOnly correctionFloor,
        CancellationToken cancellationToken
    )
    {
        try
        {
            HashSet<Guid> existingListings;
            using (var scope = _scopeFactory.CreateScope())
            {
                var repo = scope.ServiceProvider.GetRequiredService<ShortInterestRepository>();
                var ids = await repo.GetListingIdsBySettlementDate(date)
                    .ToListAsync(cancellationToken);
                existingListings = ids.ToHashSet();
            }

            var refreshCorrections = date >= correctionFloor;
            var missingListings = trackedListings.Except(existingListings).ToHashSet();
            var unlisted = _unlistedLines.On(date, overTheCounter.Values);
            var missingOverTheCounter = overTheCounter
                .Values.Where(line =>
                    !existingListings.Contains(line.EquityListingId) && !unlisted.Contains(line)
                )
                .ToList();
            var missingCount = missingListings.Count + missingOverTheCounter.Count;

            if (missingCount == 0 && !refreshCorrections)
                return -1;

            var wholeDate =
                refreshCorrections || missingCount == trackedListings.Count + overTheCounter.Count;
            var (records, bySymbol) = wholeDate
                ? (await _finraClient.GetShortInterest(date), false)
                : await FetchMissingRecords(
                    date,
                    missingListings,
                    missingOverTheCounter.ConvertAll(line => line.ListedTicker),
                    reverseMap
                );

            // The request read its last page, or it would have thrown, so a line without a record is one
            // FINRA does not list that day. A record that came and was not filed says nothing of the
            // kind, and neither does an empty whole date.
            if (!refreshCorrections && (bySymbol || records.Count > 0))
            {
                var answered = records.Select(r => r.Symbol).ToHashSet(StringComparer.Ordinal);
                _unlistedLines.Add(
                    date,
                    overTheCounter.Values,
                    missingOverTheCounter.Where(line => !answered.Contains(line.ListedTicker))
                );
            }

            if (records.Count == 0)
            {
                _logger.LogDebug("No short interest data from FINRA for {Date}", date);
                return 0;
            }

            // A former symbol matches only its exact spelling, and its record files only where no
            // record of the listing's current symbol came for the date.
            var current = records
                .Select(r =>
                    (
                        Record: r,
                        Resolved: FinraClassShareSymbols.TryResolve(
                            tickerMap,
                            compressedIndex,
                            r.Symbol,
                            out var listing
                        ),
                        Listing: listing
                    )
                )
                .ToList();
            var currentListings = current
                .Where(x => x.Resolved)
                .Select(x => x.Listing.EquityListingId)
                .ToHashSet();
            var former = current
                .Where(x => !x.Resolved && !string.IsNullOrEmpty(x.Record.Symbol))
                .Select(x =>
                    (
                        x.Record,
                        Resolved: formerSymbols.TryGetValue(x.Record.Symbol, out var listing),
                        Listing: listing
                    )
                )
                .Where(x => x.Resolved && !currentListings.Contains(x.Listing.EquityListingId))
                .ToList();
            var guardedListings = former
                .Select(x => x.Listing.EquityListingId)
                .Where(trackedListings.Contains)
                .ToHashSet();
            guardedListings.UnionWith(overTheCounterIds);
            // An over-the-counter line takes only what no current or former symbol resolved, by its
            // exact spelling. The class alone never tells it apart: SEC filers' lines carry it too.
            var foreignLines = current
                .Where(x =>
                    !x.Resolved
                    && !string.IsNullOrEmpty(x.Record.Symbol)
                    && !formerSymbols.ContainsKey(x.Record.Symbol)
                    && string.Equals(
                        x.Record.MarketClassCode,
                        OverTheCounterClass,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                .Select(x =>
                    (
                        x.Record,
                        Resolved: overTheCounter.TryGetValue(x.Record.Symbol, out var listing),
                        Listing: listing
                    )
                )
                .Where(x => x.Resolved)
                .ToList();
            var usRows = current
                .Where(x => x.Resolved)
                .Concat(former)
                .Where(x => trackedListings.Contains(x.Listing.EquityListingId))
                .ToList();
            if (
                !linesMayOpenDates
                && foreignLines.Count > 0
                && usRows.Count == 0
                && existingListings.IsSubsetOf(overTheCounterIds)
            )
            {
                _logger.LogInformation(
                    "Left {Count} over-the-counter short interest records for {Date} unfiled: no other listing has a row for it yet",
                    foreignLines.Count,
                    date
                );
                foreignLines.Clear();
            }

            var items = usRows
                .Concat(foreignLines)
                .Select(x => new ShortInterest
                {
                    EquityListingId = x.Listing.EquityListingId,
                    ListedTicker = x.Listing.ListedTicker,
                    SettlementDate = date,
                    CurrentShortPosition = x.Record.CurrentShortPosition ?? 0,
                    PreviousShortPosition = x.Record.PreviousShortPosition ?? 0,
                    ChangeInShortPosition = x.Record.ChangeInShortPosition ?? 0,
                    AverageDailyVolume = x.Record.AverageDailyVolume,
                    DaysToCover = x.Record.DaysToCover,
                    SplitInCycle = x.Record.StockSplitFlag == SplitFlag,
                });

            var inserted = await BatchPersister.Persist(
                items,
                InsertBatchSize,
                batch => ValidateAndPersistBatch(batch, guardedListings, date, cancellationToken)
            );

            _logger.LogInformation(
                "Imported {Count} short interest records for {Date} ({Missing} stocks were missing)",
                inserted,
                date,
                missingCount
            );

            return inserted;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Failed to fetch short interest for {Date}, skipping", date);
            return 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error importing short interest for {Date}", date);
            await _errorReporter.Report(
                ErrorSource.FinraScraper,
                "ShortInterest.ImportDate",
                ex,
                $"date: {date}"
            );
            return 0;
        }
    }

    // Whether any date holds a row of a listing that is not one of the over-the-counter lines.
    private async Task<bool> HoldsOtherListings(CancellationToken cancellationToken)
    {
        var codes = EquityMarketCatalog.UsOverTheCounterCodes;
        using var scope = _scopeFactory.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<ShortInterestRepository>()
            .GetAll()
            .AnyAsync(row => !codes.Contains(row.Listing.MarketIdentifierCode), cancellationToken);
    }

    // Fetch this date's rows for the listings that miss one: symbol-filtered while the filter
    // holds them, the whole date past that.
    private async Task<(List<ShortInterestRecord> Records, bool BySymbol)> FetchMissingRecords(
        DateOnly date,
        HashSet<Guid> missingListings,
        List<string> missingOverTheCounter,
        Dictionary<Guid, List<string>> reverseMap
    )
    {
        // Request every spelling FINRA may use for a class share ("BRK-B" is "BRKB" in this
        // API) — an unmatched filter returns nothing, and responses map back through the
        // compressed index, so over-asking is harmless while under-asking silently returns
        // zero rows for exactly the stocks being healed.
        var missingSymbols = missingListings
            .Where(listing => reverseMap.ContainsKey(listing))
            .SelectMany(listing => reverseMap[listing])
            .SelectMany(FinraClassShareSymbols.RequestSpellings)
            .Distinct()
            .ToList();
        // Bound the actual filter, including class-share aliases, rather than listing count.
        if (missingSymbols.Count > FilteredSymbolLimit)
            return (await _finraClient.GetShortInterest(date), false);

        // The over-the-counter lines never push a date past the limit: when they do not fit beside
        // the rest they are asked for on their own.
        var symbols = missingSymbols.Concat(missingOverTheCounter).Distinct().ToList();
        if (symbols.Count <= FilteredSymbolLimit)
            return (await _finraClient.GetShortInterest(date, symbols), true);
        List<ShortInterestRecord> records =
        [
            .. await _finraClient.GetShortInterest(date, missingSymbols),
            .. await _finraClient.GetShortInterest(date, missingOverTheCounter),
        ];
        return (records, true);
    }

    // Revalidate captured listing IDs before writing a batch from the source snapshot.
    // OTC lines and former-symbol recoveries retain their exact filed spelling.
    private async Task ValidateAndPersistBatch(
        List<ShortInterest> batch,
        IReadOnlySet<Guid> guardedListings,
        DateOnly date,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var listingRepo = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var repo = scope.ServiceProvider.GetRequiredService<ShortInterestRepository>();

        var listingIds = batch.Select(row => row.EquityListingId).Distinct().ToList();
        var retainedIds = (
            await listingRepo
                .GetAll()
                .Where(row => listingIds.Contains(row.Id))
                .Select(row => row.Id)
                .ToListAsync(cancellationToken)
        ).ToHashSet();
        var validBatch = batch.Where(row => retainedIds.Contains(row.EquityListingId)).ToList();
        var dropped = batch.Count - validBatch.Count;
        if (dropped > 0)
        {
            _logger.LogWarning(
                "Dropped {Dropped} short interest rows for {Date} referencing listing IDs no longer in the database",
                dropped,
                date
            );
        }

        if (validBatch.Count == 0)
            return;

        var existing = await repo.GetBySettlementDate(date)
            .Where(row => listingIds.Contains(row.EquityListingId))
            .ToDictionaryAsync(row => row.EquityListingId, cancellationToken);
        // A proved extension belongs to the writer that owns its dated evidence. With reused symbols
        // reconciled, reopened dates meet rows under a listing's former symbol, and none of those may
        // take another security's figures.
        var filed = validBatch
            .Where(row =>
                !existing.TryGetValue(row.EquityListingId, out var stored)
                || (
                    stored.OtcExtensionId == null
                    && (
                        (!ReconcilesReusedSymbols && !guardedListings.Contains(row.EquityListingId))
                        || string.Equals(
                            stored.ListedTicker,
                            row.ListedTicker,
                            StringComparison.Ordinal
                        )
                    )
                )
            )
            .ToList();
        foreach (var row in filed)
        {
            if (!existing.TryGetValue(row.EquityListingId, out var current))
            {
                repo.Add(row);
                existing.Add(row.EquityListingId, row);
                continue;
            }

            current.CurrentShortPosition = row.CurrentShortPosition;
            current.PreviousShortPosition = row.PreviousShortPosition;
            current.ChangeInShortPosition = row.ChangeInShortPosition;
            current.AverageDailyVolume = row.AverageDailyVolume;
            current.DaysToCover = row.DaysToCover;
            current.SplitInCycle = row.SplitInCycle;
        }
        await repo.SaveChanges();
    }
}
