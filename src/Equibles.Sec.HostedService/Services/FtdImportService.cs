using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using Equibles.CommonStocks.BusinessLogic;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.AutoWiring;
using Equibles.Core.Configuration;
using Equibles.Data;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Registrations;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Equibles.Worker;
using FlexLabs.EntityFrameworkCore.Upsert;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.HostedService.Services;

[Service]
public class FtdImportService
{
    private const string BaseUrl = "https://www.sec.gov/files/data/fails-deliver-data";
    private const int InsertBatchSize = 1000;
    private const int LiveRecheckMonths = 1;

    // Pairs already warned about, for the life of the process: the service itself is scoped.
    private static readonly ConcurrentDictionary<
        (Guid EquityIssuerId, string Cusip),
        byte
    > WarnedRefusals = new();

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISecEdgarClient _secEdgarClient;
    private readonly ILogger<FtdImportService> _logger;
    private readonly ErrorReporter _errorReporter;
    private readonly WorkerOptions _workerOptions;

    public FtdImportService(
        IServiceScopeFactory scopeFactory,
        ISecEdgarClient secEdgarClient,
        ILogger<FtdImportService> logger,
        ErrorReporter errorReporter,
        IOptions<WorkerOptions> workerOptions
    )
    {
        _scopeFactory = scopeFactory;
        _secEdgarClient = secEdgarClient;
        _logger = logger;
        _errorReporter = errorReporter;
        _workerOptions = workerOptions.Value;
    }

    public async Task Import(CancellationToken cancellationToken)
    {
        var asOf = DateOnly.FromDateTime(DateTime.UtcNow);
        var importStartDate = await SyncStartDate.Resolve<FailToDeliverRepository>(
            _scopeFactory,
            _workerOptions,
            repo => repo.GetLatestDate(),
            cancellationToken
        );

        var minimumStartDate = SyncDateResolver.Resolve(default, _workerOptions);
        var replayStartDate = ApplyLiveRecheckWindow(importStartDate, minimumStartDate);
        var replayMonth = asOf.AddMonths(-LiveRecheckMonths)
            .ToString("yyyyMM", CultureInfo.InvariantCulture);
        var replayFiles = GetFileNames(replayStartDate, asOf)
            .Where(fileName => FtdMonthOf(fileName) == replayMonth)
            .ToList();
        var importFiles = GetFileNames(importStartDate, asOf);

        if (replayFiles.Count == 0 && importFiles.Count == 0)
        {
            _logger.LogInformation("FTD data is up to date");
            return;
        }

        _logger.LogInformation(
            "Downloading {ReplayCount} FTD identity replay files and {ImportCount} new-data files from {ImportStart}",
            replayFiles.Count,
            importFiles.Count,
            importStartDate
        );

        var tickerMap = await BuildTickerMap(cancellationToken);
        var replayRecords = new Dictionary<string, List<FtdRecord>>(StringComparer.Ordinal);
        var cusipsSeeded = await ReplayLiveIdentity(
            replayFiles,
            replayRecords,
            tickerMap,
            cancellationToken
        );
        if (cusipsSeeded > 0)
        {
            _logger.LogInformation("Seeded or updated {Count} CUSIPs from FTD data", cusipsSeeded);
        }

        var (listedTickerMap, exactOnlyTickers) = await BuildListedTickerMap(cancellationToken);
        await ImportNewRecords(
            importFiles,
            importStartDate,
            replayRecords,
            listedTickerMap,
            exactOnlyTickers,
            cancellationToken
        );
    }

    private async Task<int> ReplayLiveIdentity(
        List<string> replayFiles,
        Dictionary<string, List<FtdRecord>> replayRecords,
        Dictionary<string, Guid> tickerMap,
        CancellationToken cancellationToken
    )
    {
        if (replayFiles.Count == 0)
            return 0;

        foreach (var fileName in replayFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var records = await TryDownload(fileName, cancellationToken);
            if (records == null)
                continue;

            replayRecords[fileName] = records;
        }

        if (!replayFiles.All(replayRecords.ContainsKey))
            return 0;

        try
        {
            var secondaryMap = await BuildSecondaryTickerMap(tickerMap, cancellationToken);
            var liveIdentityEvidence = new Dictionary<string, LiveIdentityEvidence>(
                StringComparer.OrdinalIgnoreCase
            );
            foreach (var fileName in replayFiles)
            {
                var records = replayRecords[fileName];
                AccumulateLiveIdentityEvidence(
                    fileName,
                    records,
                    tickerMap,
                    secondaryMap,
                    liveIdentityEvidence
                );
                _logger.LogInformation(
                    "FTD {File}: scanned {Count} records for identity",
                    fileName,
                    records.Count
                );
            }

            if (liveIdentityEvidence.Count == 0)
                return 0;

            var identityRecords = liveIdentityEvidence
                .Values.SelectMany(evidence => evidence.Records)
                .ToList();
            return await SeedCusipsWithSecondaryMap(
                identityRecords,
                tickerMap,
                secondaryMap,
                cancellationToken
            );
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reconciling CUSIPs from live FTD evidence");
            await _errorReporter.Report(
                ErrorSource.FtdScraper,
                "FtdImport.SeedCusips",
                ex,
                $"files: {replayFiles.Count}"
            );
            return 0;
        }
    }

    private async Task ImportNewRecords(
        List<string> importFiles,
        DateOnly importStartDate,
        Dictionary<string, List<FtdRecord>> replayRecords,
        Dictionary<string, ListedSecurityKey> tickerMap,
        HashSet<string> exactOnlyTickers,
        CancellationToken cancellationToken
    )
    {
        foreach (var fileName in importFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var records = replayRecords.TryGetValue(fileName, out var replayed)
                ? replayed
                : await TryDownload(fileName, cancellationToken);
            if (records == null)
                continue;

            var newRecords = records
                .Where(record => record.SettlementDate >= importStartDate)
                .ToList();
            if (newRecords.Count == 0)
            {
                _logger.LogInformation("FTD {File}: no new records to import", fileName);
                continue;
            }

            try
            {
                var imported = await ImportRecords(
                    fileName,
                    newRecords,
                    tickerMap,
                    exactOnlyTickers,
                    cancellationToken
                );
                _logger.LogInformation("FTD {File}: imported {Count} records", fileName, imported);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing FTD file {File}", fileName);
                await _errorReporter.Report(
                    ErrorSource.FtdScraper,
                    "FtdImport.ProcessFile",
                    ex,
                    $"file: {fileName}"
                );
            }
        }
    }

    private async Task<List<FtdRecord>> TryDownload(
        string fileName,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await DownloadAndParse(fileName, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            LogMissingFile(fileName);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Failed to download FTD file {File}, skipping", fileName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing FTD file {File}", fileName);
            await _errorReporter.Report(
                ErrorSource.FtdScraper,
                "FtdImport.ProcessFile",
                ex,
                $"file: {fileName}"
            );
        }

        return null;
    }

    private void LogMissingFile(string fileName)
    {
        if (IsRecentFtdFile(fileName))
        {
            _logger.LogInformation("FTD file {File} not yet available (404), skipping", fileName);
            return;
        }

        // Pre-2021 FTD ZIPs (cnsfails20*) routinely return 404 — SEC moved their archive.
        _logger.LogWarning(
            "FTD file {File} returned 404 but is older than 2 months — possible URL change",
            fileName
        );
    }

    /// <summary>
    /// Walks the FTD archive backwards in time recording the CUSIPs each tracked symbol
    /// USED to trade under, as <see cref="EquityIssuerCusipAlias"/> rows.
    /// <para>
    /// <see cref="SeedCusips"/> only captures a retirement it witnesses live, so every
    /// CUSIP change that predates this pipeline left no alias — and the 13F lines filed
    /// under those values never map. AMC's holders for 2022-12-31 read 4 institutions /
    /// 845 shares because its pre-reverse-split 00165C104 was unmapped; a year later the
    /// same stock shows 274 / 102M.
    /// </para>
    /// <para>
    /// The CNS fails file is the authority: the SEC itself publishes SYMBOL and CUSIP on
    /// one row, so no name matching or guessing is involved. Two guards keep it honest —
    /// the symbol must be a tracked stock's PRIMARY ticker (sibling securities file under
    /// their own symbols, so AMC's preferred units at 00165C203 land on APE, not AMC),
    /// and the CUSIP must share the stock's current ISSUER prefix, which is what stops a
    /// recycled ticker from importing a dead issuer's identity. A merger that changes the
    /// issuer prefix (Merck's 589331107 → 58933Y105) is deliberately NOT recovered:
    /// coverage loss over a wrong link.
    /// </para>
    /// <para>
    /// Bounded per cycle (<see cref="AliasSweepFilesPerCycle"/>) with the frontier in
    /// <see cref="BackfillState"/>, so it never blocks the daily import; one
    /// <see cref="StockCusipChanged"/> per stock that recorded anything names the recorded
    /// CUSIPs, and the Holdings worker rescans its processed archives for the history that can
    /// now resolve.
    /// </para>
    /// </summary>
    public async Task BackfillRetiredCusips(CancellationToken cancellationToken)
    {
        var fileNames = await NextSweepFiles(AliasSweepCursorName);
        if (fileNames == null || fileNames.Count == 0)
        {
            return;
        }

        var tickerMap = await BuildTickerMap(cancellationToken);
        if (tickerMap.Count == 0)
        {
            return;
        }

        var strippedAliases = BuildStrippedTickerAliases(tickerMap);
        var cusipsByTicker = new Dictionary<string, HashSet<string>>(
            StringComparer.OrdinalIgnoreCase
        );

        foreach (var fileName in fileNames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var records = await DownloadAndParse(fileName, cancellationToken);
                foreach (var record in records)
                {
                    if (string.IsNullOrEmpty(record.Cusip) || string.IsNullOrEmpty(record.Symbol))
                        continue;
                    if (
                        !TryResolveSymbol(record.Symbol, tickerMap, strippedAliases, out var ticker)
                    )
                        continue;

                    if (!cusipsByTicker.TryGetValue(ticker, out var cusips))
                    {
                        cusips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        cusipsByTicker[ticker] = cusips;
                    }
                    cusips.Add(record.Cusip);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException)
            {
                // A missing archive file costs coverage for that fortnight only; the
                // frontier still advances so the sweep cannot wedge on one bad file.
                _logger.LogWarning(
                    ex,
                    "Retired-CUSIP sweep: failed to download {File}, skipping",
                    fileName
                );
            }
        }

        var recorded = await RecordRetiredCusips(cusipsByTicker, cancellationToken);
        await AdvanceSweepFrontier(AliasSweepCursorName, fileNames[^1]);

        if (recorded > 0)
        {
            _logger.LogInformation(
                "Retired-CUSIP sweep: recorded {Count} alias(es) across {Files} FTD file(s)",
                recorded,
                fileNames.Count
            );
        }
    }

    /// <summary>
    /// Recovers the primary CUSIP for retained inactive identities from the SEC CNS fails
    /// archive. Files are scanned newest-first and a row is admitted only when its settlement
    /// date is on or before that identity's inclusive delisting cutoff. For recycled symbols,
    /// the earliest cutoff covering the row wins; equal cutoffs are ambiguous and refused.
    /// </summary>
    public async Task BackfillInactiveCusips(CancellationToken cancellationToken)
    {
        var sweep = await NextInactiveCusipSweepFiles(cancellationToken);
        if (sweep.StartedAt == null)
        {
            return;
        }
        if (sweep.FileNames.Count == 0)
        {
            await FinalizeInactiveCusips(sweep.StartedAt.Value, cancellationToken);
            return;
        }

        var tickerMap = await BuildInactiveTickerMap(sweep.StartedAt.Value, cancellationToken);
        if (tickerMap.Count == 0)
        {
            await AdvanceSweepFrontier(InactiveCusipSweepCursorName, sweep.FileNames[^1]);
            return;
        }

        var strippedAliases = BuildStrippedTickerAliases(tickerMap.Keys);
        var candidates = new List<HistoricalCusipCandidate>();
        string lastCompletedFile = null;

        foreach (var fileName in sweep.FileNames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var records = await DownloadAndParse(fileName, cancellationToken);
                foreach (var record in records)
                {
                    if (
                        string.IsNullOrEmpty(record.Cusip)
                        || string.IsNullOrEmpty(record.Symbol)
                        || !TryResolveHistoricalIdentity(
                            record.Symbol,
                            record.SettlementDate,
                            tickerMap,
                            strippedAliases,
                            out var listingId
                        )
                    )
                    {
                        continue;
                    }

                    candidates.Add(
                        new HistoricalCusipCandidate(listingId, record.Cusip, record.SettlementDate)
                    );
                }
                lastCompletedFile = fileName;
            }
            catch (HttpRequestException ex)
                when (ex.StatusCode == System.Net.HttpStatusCode.NotFound
                    && !IsRecentFtdFile(fileName)
                )
            {
                // SEC permanently omits a few old fortnight files. A confirmed old 404 has no
                // rows to recover, so it is a completed gap rather than a transient response.
                _logger.LogWarning(
                    "Inactive-CUSIP sweep: archive file {File} is unavailable (404), advancing",
                    fileName
                );
                lastCompletedFile = fileName;
            }
            catch (HttpRequestException ex) when (IsUnpublished(ex, fileName))
            {
                _logger.LogInformation(
                    "Inactive-CUSIP sweep: archive file {File} is not published yet (404), retrying next cycle",
                    fileName
                );
                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException)
            {
                // Stop at the gap and retry it next cycle. Evidence from completed newer files
                // stays staged, but nothing is seeded until the full archive pass completes.
                _logger.LogWarning(
                    ex,
                    "Inactive-CUSIP sweep: failed to read {File}; leaving it retryable",
                    fileName
                );
                break;
            }
        }

        await StageInactiveCusipEvidence(candidates, sweep.StartedAt.Value, cancellationToken);
        if (lastCompletedFile != null)
        {
            await AdvanceSweepFrontier(InactiveCusipSweepCursorName, lastCompletedFile);
        }

        if (IsOldestArchiveFile(lastCompletedFile))
        {
            await FinalizeInactiveCusips(sweep.StartedAt.Value, cancellationToken);
        }
    }

    /// <summary>
    /// Walks the FTD archive recording the CUSIPs of tracked stocks' SECONDARY listings —
    /// sibling share classes, units, fund series — as <see cref="EquityListingCusipEvidence"/> rows.
    /// <para>
    /// The retired-CUSIP sweep above deliberately admits only PRIMARY symbols, so a sibling
    /// class's CUSIP (Alphabet Class C, 02079K107 under symbol GOOG) was never captured and
    /// every 13F line filed under it dropped at import. This sweep resolves the CNS feed's
    /// symbol against the secondary-ticker space instead, pairing each hit's CUSIP with the
    /// exact listed ticker so the holdings lane can key the class's positions separately.
    /// </para>
    /// <para>
    /// Same authority and guards as the alias sweep: the SEC publishes SYMBOL and CUSIP on one
    /// row (no name matching); a symbol that is any stock's PRIMARY ticker is left to the alias
    /// sweep; a symbol two stocks' secondary lists collapse onto is dropped rather than guessed;
    /// and an ordinary secondary symbol's CUSIP must share the stock's issuer prefix, which blocks
    /// recycled symbols. An exact authoritative ReferenceTicker does not require that prefix:
    /// separate ETF fund series under one filer can have unrelated six-digit CUSIP prefixes.
    /// </para>
    /// <para>
    /// Own frontier (<see cref="ListedCusipSweepCursorName"/>) starting at the archive origin:
    /// the alias sweep's cursor has already consumed the archive on long-running deployments,
    /// and these rows were never collected on that pass.
    /// </para>
    /// </summary>
    public async Task<bool> BackfillListedTickerCusips(CancellationToken cancellationToken)
    {
        var fileNames = await NextSweepFiles(ListedCusipSweepCursorName);
        if (fileNames == null || fileNames.Count == 0)
            return false;

        var primaryMap = await BuildTickerMap(cancellationToken);
        var secondaryMap = await BuildSecondaryTickerMap(primaryMap, cancellationToken);
        if (secondaryMap.Count == 0)
            return false;

        var strippedAliases = BuildStrippedSecondaryAliases(secondaryMap, primaryMap);
        var byStock = new Dictionary<Guid, Dictionary<string, HashSet<string>>>();
        var spans = new Dictionary<(string Cusip, string Symbol), FailToDeliverCusipSpan>();
        var (lastCompletedFile, _) = await ReadListedCusipFiles(
            fileNames,
            records =>
            {
                foreach (var record in records)
                {
                    if (string.IsNullOrEmpty(record.Cusip) || string.IsNullOrEmpty(record.Symbol))
                        continue;
                    // A primary symbol is the alias sweep's business, and letting it
                    // through here would record the primary's own CUSIP as a listing.
                    if (primaryMap.ContainsKey(record.Symbol))
                        continue;
                    if (
                        !secondaryMap.TryGetValue(record.Symbol, out var listing)
                        && !(
                            strippedAliases.TryGetValue(record.Symbol, out var spelled)
                            && secondaryMap.TryGetValue(spelled, out listing)
                        )
                    )
                        continue;

                    if (!byStock.TryGetValue(listing.StockId, out var byTicker))
                    {
                        byTicker = new Dictionary<string, HashSet<string>>(
                            StringComparer.OrdinalIgnoreCase
                        );
                        byStock[listing.StockId] = byTicker;
                    }
                    if (!byTicker.TryGetValue(listing.Ticker, out var cusips))
                    {
                        cusips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        byTicker[listing.Ticker] = cusips;
                    }
                    cusips.Add(record.Cusip);
                    WidenSpan(spans, record);
                }
            },
            cancellationToken
        );

        // The settlement sweep reads these files later, and a pair is judged by when it last
        // settled: without these rows a number still trading could look long gone.
        await WidenSpans(spans.Values, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var recorded = await RecordListedCusips(byStock, cancellationToken);
        if (lastCompletedFile != null)
            await AdvanceSweepFrontier(ListedCusipSweepCursorName, lastCompletedFile);
        if (recorded > 0)
            _logger.LogInformation(
                "Listed-CUSIP sweep: recorded {Count} listing CUSIP(s) across {Files} FTD file(s)",
                recorded,
                fileNames.Count
            );

        return SweepHasBacklog(fileNames, lastCompletedFile);
    }

    /// <summary>
    /// Dates existing claims from the full archive without consulting today's symbol map.
    /// A recycled symbol can carry an earlier security no issuer has claimed.
    /// </summary>
    public async Task<bool> BackfillListedCusipSettlementDates(CancellationToken cancellationToken)
    {
        var fileNames = await NextSweepFiles(ListedCusipSettlementCursorName);
        if (fileNames == null)
            return false;
        if (fileNames.Count == 0)
        {
            await DateListedCusipClaims(cancellationToken);
            return false;
        }

        var spans = new Dictionary<(string Cusip, string Symbol), FailToDeliverCusipSpan>();
        var (lastCompletedFile, reachedUnpublishedFile) = await ReadListedCusipFiles(
            fileNames,
            records =>
            {
                foreach (var record in records)
                {
                    if (string.IsNullOrEmpty(record.Cusip) || string.IsNullOrEmpty(record.Symbol))
                        continue;
                    WidenSpan(spans, record);
                }
            },
            cancellationToken
        );

        // Persist observations before advancing the cursor, so a failed batch can be replayed.
        await WidenSpans(spans.Values, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (lastCompletedFile != null)
            await AdvanceSweepFrontier(ListedCusipSettlementCursorName, lastCompletedFile);

        var backlog = SweepHasBacklog(fileNames, lastCompletedFile);
        // A recent file that returned a transient error can already have settlement rows.
        if (reachedUnpublishedFile || (!backlog && lastCompletedFile == fileNames[^1]))
            await DateListedCusipClaims(cancellationToken);

        return backlog;
    }

    private async Task<(string LastCompleted, bool Unpublished)> ReadListedCusipFiles(
        IReadOnlyList<string> fileNames,
        Action<List<FtdRecord>> collect,
        CancellationToken cancellationToken
    )
    {
        string lastCompletedFile = null;
        var reachedUnpublishedFile = false;

        foreach (var fileName in fileNames)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                collect(await DownloadAndParse(fileName, cancellationToken));
                lastCompletedFile = fileName;
            }
            catch (HttpRequestException ex)
                when (ex.StatusCode == System.Net.HttpStatusCode.NotFound
                    && !IsRecentFtdFile(fileName)
                )
            {
                _logger.LogWarning(
                    "Listed-CUSIP sweep: archive file {File} is unavailable (404), advancing",
                    fileName
                );
                lastCompletedFile = fileName;
            }
            catch (HttpRequestException ex) when (IsUnpublished(ex, fileName))
            {
                reachedUnpublishedFile = true;
                _logger.LogInformation(
                    "Listed-CUSIP sweep: archive file {File} is not published yet (404), retrying next cycle",
                    fileName
                );
                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException)
            {
                _logger.LogWarning(
                    ex,
                    "Listed-CUSIP sweep: failed to process {File}; retrying from this file",
                    fileName
                );
                break;
            }
        }

        return (lastCompletedFile, reachedUnpublishedFile);
    }

    /// <summary>
    /// Replays the SEC archive into the exact-listing FTD key. The former importer admitted only
    /// primary tickers, so a schema backfill cannot recover secondary ETF rows that were skipped.
    /// A durable oldest-first frontier makes the repair bounded and restart-safe.
    /// </summary>
    public async Task<bool> BackfillListedRecords(CancellationToken cancellationToken)
    {
        await RewindToSkippedFiles(cancellationToken);
        var place = await LoadSweepState(ListedRecordSweepCursorName);
        var fileNames = FilesAfter(place?.Floor);
        if (fileNames == null || fileNames.Count == 0)
            return false;

        var (tickerMap, exactOnlyTickers) = await BuildListedTickerMap(cancellationToken);
        if (tickerMap.Count == 0)
            return false;

        string lastCompletedFile = null;
        foreach (var fileName in fileNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var records = await DownloadAndParse(fileName, cancellationToken);
                await ImportRecords(
                    fileName,
                    records,
                    tickerMap,
                    exactOnlyTickers,
                    cancellationToken
                );
                lastCompletedFile = fileName;
            }
            catch (HttpRequestException ex)
                when (ex.StatusCode == System.Net.HttpStatusCode.NotFound
                    && !IsRecentFtdFile(fileName)
                )
            {
                _logger.LogWarning(
                    "Listed-record FTD sweep: archive file {File} is unavailable (404), advancing",
                    fileName
                );
                lastCompletedFile = fileName;
            }
            catch (HttpRequestException ex) when (IsUnpublished(ex, fileName))
            {
                _logger.LogInformation(
                    "Listed-record FTD sweep: archive file {File} is not published yet (404), retrying next cycle",
                    fileName
                );
                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException)
            {
                _logger.LogWarning(
                    ex,
                    "Listed-record FTD sweep: failed to import {File}; retrying from this file",
                    fileName
                );
                break;
            }
        }

        // Read without a lock, so the place may have been moved back since: it then stands, and the
        // files from there are read next.
        if (
            lastCompletedFile != null
            && !await AdvanceListedRecordSweep(place, lastCompletedFile, cancellationToken)
        )
            return true;

        return SweepHasBacklog(fileNames, lastCompletedFile);
    }

    private static void WidenSpan(
        Dictionary<(string Cusip, string Symbol), FailToDeliverCusipSpan> spans,
        FtdRecord record
    )
    {
        var cusip = record.Cusip.Trim().ToUpperInvariant();
        var symbol = SpanSymbol(record.Symbol);
        if (cusip.Length > 9 || symbol.Length is 0 or > 32)
            return;
        if (!spans.TryGetValue((cusip, symbol), out var span))
        {
            spans[(cusip, symbol)] = new FailToDeliverCusipSpan
            {
                Cusip = cusip,
                Symbol = symbol,
                FirstSettledOn = record.SettlementDate,
                LastSettledOn = record.SettlementDate,
            };
            return;
        }
        if (record.SettlementDate < span.FirstSettledOn)
            span.FirstSettledOn = record.SettlementDate;
        if (record.SettlementDate > span.LastSettledOn)
            span.LastSettledOn = record.SettlementDate;
    }

    /// <summary>The symbol as <see cref="FailToDeliverCusipSpan.Symbol"/> keys it: upper case,
    /// A-Z and 0-9 only, matching the claim-side <c>regexp_replace</c> that dates claims.</summary>
    internal static string SpanSymbol(string symbol) => TickerNormalizer.ArchiveSymbol(symbol);

    private async Task WidenSpans(
        IReadOnlyCollection<FailToDeliverCusipSpan> spans,
        CancellationToken cancellationToken
    )
    {
        if (spans.Count == 0)
            return;
        using var scope = _scopeFactory.CreateScope();
        // A pass that moves rows on the strength of the spans holds this lock until it commits.
        await using var transaction = await scope
            .ServiceProvider.GetRequiredService<EquityIssuerRepository>()
            .BeginCusipIdentityWrite(cancellationToken);
        await scope
            .ServiceProvider.GetRequiredService<FailToDeliverCusipSpanRepository>()
            .Widen(spans, cancellationToken);
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);
    }

    private async Task DateListedCusipClaims(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        // Keep the spans used by the transfer's locked recheck stable until it commits.
        await using var transaction = await scope
            .ServiceProvider.GetRequiredService<EquityIssuerRepository>()
            .BeginCusipIdentityWrite(cancellationToken);
        var dated = await scope
            .ServiceProvider.GetRequiredService<FailToDeliverCusipSpanRepository>()
            .DateListedCusipClaims(cancellationToken);
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);
        if (dated > 0)
            _logger.LogInformation(
                "Listed-CUSIP sweep: dated {Count} listed-CUSIP claim(s) from the fails archive",
                dated
            );
    }

    // SEC publishes each half-month file weeks after it closes, so a sweep that has caught up meets
    // this 404 every cycle until the file appears: the archive's edge, not a failure.
    private static bool IsUnpublished(HttpRequestException ex, string fileName) =>
        ex.StatusCode == System.Net.HttpStatusCode.NotFound && IsRecentFtdFile(fileName);

    private async Task<int> RecordListedCusips(
        Dictionary<Guid, Dictionary<string, HashSet<string>>> byStock,
        CancellationToken cancellationToken
    )
    {
        if (byStock.Count == 0)
        {
            return 0;
        }

        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        EquityIdentityManager stockManager =
            scope.ServiceProvider.GetRequiredService<EquityIdentityManager>();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();

        var stocks = await stockRepo
            .GetCurrentUsListedCompanies()
            .Where(stock => byStock.Keys.Contains(stock.Id))
            .ToListAsync(cancellationToken);

        var recorded = 0;
        foreach (EquityIssuer stock in stocks)
        {
            if (!byStock.TryGetValue(stock.Id, out var byTicker))
                continue;

            var referenceTickers = stock
                .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                .Where(nativeListing =>
                    nativeListing.MarketCountryCode == "US" && (nativeListing.IsReferenceListed)
                )
                .Select(nativeListing => nativeListing.Ticker)
                .ToList()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            // A fund filer's product series can carry unrelated six-digit CUSIP prefixes
            // (AAXJ 464288 vs IVV 464287). ReferenceTickers is the authoritative current
            // security-type feed, so its exact ticker can trust the SEC CNS pair directly.
            // Other secondary listings retain the issuer-prefix ticker-recycling guard; an earlier
            // user of a reference ticker is told apart by dates before the pair is stored.
            var candidates = byTicker
                .SelectMany(kv =>
                    kv.Value.Where(c =>
                            referenceTickers.Contains(kv.Key)
                            || (
                                UsEquityDirectory.MainLine(stock).Security.Cusip != null
                                && CusipIdentity.SameIssuer(
                                    c,
                                    UsEquityDirectory.MainLine(stock).Security.Cusip
                                )
                            )
                        )
                        .Select(c => (ListedTicker: kv.Key, Cusip: c))
                )
                .ToList();
            if (candidates.Count == 0)
                continue;

            recorded += await stockManager.RecordListedTickerCusips(
                stock,
                candidates,
                refuse: pairs => RefusePairsOfOthers(dbContext, stock.Id, pairs, cancellationToken),
                heldElsewhere: pairs => WarnHeldElsewhere(stock, pairs)
            );
        }

        return recorded;
    }

    // One number has one owner, so a pair another issuer holds is not stored, and the fund's page
    // stays without those holders until the holdings transfer moves the number.
    private void WarnHeldElsewhere(
        EquityIssuer stock,
        IReadOnlyCollection<(string ListedTicker, string Cusip, Guid HeldBy)> pairs
    )
    {
        foreach (var pair in pairs.Where(pair => WarnedRefusals.TryAdd((stock.Id, pair.Cusip), 0)))
            _logger.LogWarning(
                "Listed-CUSIP sweep: did not record {ListedTicker} {Cusip} for {Issuer}, issuer {HeldBy} already holds it",
                pair.ListedTicker,
                pair.Cusip,
                stock.Name,
                pair.HeldBy
            );
    }

    // The pairs that belong to someone else: an earlier user of a fund's symbol, and another security's
    // number already judged not to be this company's, which a withdrawal takes away. Runs under the
    // CUSIP identity lock.
    private async Task<IReadOnlySet<string>> RefusePairsOfOthers(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        IReadOnlyCollection<(string ListedTicker, string Cusip)> pairs,
        CancellationToken cancellationToken
    )
    {
        var refused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        refused.UnionWith(
            await RefuseWithdrawnPairs(dbContext, issuerId, pairs, cancellationToken)
        );
        refused.UnionWith(
            await RefuseReusedSymbolPairs(dbContext, issuerId, pairs, cancellationToken)
        );
        return refused;
    }

    private static async Task<IReadOnlySet<string>> RefuseWithdrawnPairs(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        IReadOnlyCollection<(string ListedTicker, string Cusip)> pairs,
        CancellationToken cancellationToken
    )
    {
        var cusips = pairs.Select(pair => pair.Cusip.ToUpperInvariant()).ToList();
        var judged = await WithdrawnCusips
            .Proven(dbContext)
            .Where(verdict => verdict.EquityIssuerId == issuerId && cusips.Contains(verdict.Cusip))
            .Select(verdict => new { verdict.ListedTicker, verdict.Cusip })
            .ToListAsync(cancellationToken);
        return pairs
            .Where(pair =>
                judged.Any(verdict =>
                    string.Equals(verdict.Cusip, pair.Cusip, StringComparison.OrdinalIgnoreCase)
                    && TickerNormalizer.ArchiveSymbol(verdict.ListedTicker)
                        == TickerNormalizer.ArchiveSymbol(pair.ListedTicker)
                )
            )
            .Select(pair => pair.Cusip)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // The archive goes back years before a fund listed under its symbol, so a read of it offers the
    // CUSIP of whoever used the symbol first. A pair that cannot be told while the fund's price
    // history is incomplete is left out too. It stopped settling before the stored prices begin, so
    // no later file offers it again: a gap in a fund's old quarters is better than another
    // company's holders. Runs under the CUSIP identity lock.
    private async Task<IReadOnlySet<string>> RefuseReusedSymbolPairs(
        EquiblesFinancialDbContext dbContext,
        Guid issuerId,
        IReadOnlyCollection<(string ListedTicker, string Cusip)> pairs,
        CancellationToken cancellationToken
    )
    {
        var refused = await ReusedSymbolClaims
            .QueryOffered(
                dbContext,
                [.. pairs.Select(pair => (issuerId, pair.ListedTicker, pair.Cusip))]
            )
            .ToListAsync(cancellationToken);
        foreach (var pair in refused)
        {
            if (!pair.HasPriceHistory)
                _logger.LogInformation(
                    "Listed-CUSIP sweep: left out {ListedTicker} {Cusip}, {Issuer} has no complete price history to tell whether an earlier user of the symbol held it",
                    pair.ListedTicker,
                    pair.Cusip,
                    pair.IssuerName
                );
            else
                // Without the fund's own number the refusal rests on dates alone, so it is shown.
                _logger.Log(
                    !pair.HasLaterOwnNumber && WarnedRefusals.TryAdd((issuerId, pair.Cusip), 0)
                        ? LogLevel.Warning
                        : LogLevel.Information,
                    "Listed-CUSIP sweep: refused {ListedTicker} {Cusip} for {Issuer}, it last settled on {LastSettledOn} and the listing first traded on {FirstTradedOn}; own later number known: {HasLaterOwnNumber}",
                    pair.ListedTicker,
                    pair.Cusip,
                    pair.IssuerName,
                    pair.LastSettledOn,
                    pair.FirstTradedOn,
                    pair.HasLaterOwnNumber
                );
        }
        return refused.Select(pair => pair.Cusip).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Secondary ticker → owning stock. A symbol that is any stock's primary ticker is
    /// excluded (the primary space wins), and a symbol two stocks' secondary lists collapse
    /// onto is dropped rather than guessed — same refusal the stripped-alias builder applies.
    /// </summary>
    private async Task<Dictionary<string, (Guid StockId, string Ticker)>> BuildSecondaryTickerMap(
        Dictionary<string, Guid> primaryMap,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();

        var query =
            _workerOptions.TickersToSync?.Count > 0
                ? stockRepo.GetUsByTickers(_workerOptions.TickersToSync)
                : stockRepo.GetCurrentUsListedCompanies();
        var stocks = await query
            .Where(cs =>
                cs.Securities.Any(security =>
                    security.Listings.Any(listing =>
                        listing.MarketCountryCode == "US"
                        && listing.IsDirectoryListed
                        && listing.Id != UsEquityDirectory.MainLine(cs).Id
                    )
                )
            )
            .Select(cs => new
            {
                cs.Id,
                SecondaryTickers = cs
                    .Securities.SelectMany(nativeSecurity => nativeSecurity.Listings)
                    .Where(nativeListing =>
                        nativeListing.MarketCountryCode == "US"
                        && (
                            nativeListing.IsDirectoryListed
                            && nativeListing.Id != UsEquityDirectory.MainLine(cs).Id
                        )
                    )
                    .Select(nativeListing => nativeListing.Ticker)
                    .ToList(),
            })
            .ToListAsync(cancellationToken);
        var stockIds = stocks.Select(stock => stock.Id).ToList();
        var delistedRows = await stockRepo
            .GetDelistedListings()
            .Where(listing => stockIds.Contains(listing.EquityIssuerId))
            .Select(listing => new { listing.EquityIssuerId, listing.ListedTicker })
            .ToListAsync(cancellationToken);
        var delistedByStock = delistedRows
            .GroupBy(listing => listing.EquityIssuerId)
            .ToDictionary(
                group => group.Key,
                group =>
                    group
                        .Select(listing => listing.ListedTicker)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase)
            );

        var map = new Dictionary<string, (Guid StockId, string Ticker)>(
            StringComparer.OrdinalIgnoreCase
        );
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var stock in stocks)
        {
            foreach (var ticker in stock.SecondaryTickers.Where(t => !string.IsNullOrWhiteSpace(t)))
            {
                if (
                    delistedByStock.TryGetValue(stock.Id, out var delisted)
                    && delisted.Contains(ticker)
                )
                    continue;
                if (primaryMap.ContainsKey(ticker))
                    continue;
                if (!map.TryAdd(ticker, (stock.Id, ticker)) && map[ticker].StockId != stock.Id)
                    ambiguous.Add(ticker);
            }
        }

        foreach (var key in ambiguous)
            map.Remove(key);

        return map;
    }

    /// <summary>
    /// CNS separator-stripped spellings of the secondary tickers ("BRKA" → "BRK-A"), never
    /// shadowing a real primary or secondary symbol, ambiguous collapses dropped — the same
    /// rules <see cref="BuildStrippedTickerAliases"/> applies to the primary space.
    /// </summary>
    private static Dictionary<string, string> BuildStrippedSecondaryAliases(
        Dictionary<string, (Guid StockId, string Ticker)> secondaryMap,
        Dictionary<string, Guid> primaryMap
    )
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ticker in secondaryMap.Keys)
        {
            var stripped = string.Concat(ticker.Where(char.IsLetterOrDigit));
            if (
                stripped.Length == 0
                || string.Equals(stripped, ticker, StringComparison.OrdinalIgnoreCase)
            )
                continue;
            if (primaryMap.ContainsKey(stripped) || secondaryMap.ContainsKey(stripped))
                continue;
            if (!aliases.TryAdd(stripped, ticker))
                ambiguous.Add(stripped);
        }

        foreach (var key in ambiguous)
            aliases.Remove(key);

        return aliases;
    }

    private async Task<int> RecordRetiredCusips(
        Dictionary<string, HashSet<string>> cusipsByTicker,
        CancellationToken cancellationToken
    )
    {
        if (cusipsByTicker.Count == 0)
        {
            return 0;
        }

        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        EquityIdentityManager stockManager =
            scope.ServiceProvider.GetRequiredService<EquityIdentityManager>();

        var stocks = await stockRepo
            .GetUsByTickers(cusipsByTicker.Keys.ToList())
            .ToListAsync(cancellationToken);

        var recorded = 0;
        foreach (EquityIssuer stock in stocks)
        {
            // Only the stock's OWN symbol may contribute: a secondary ticker names a
            // different security sharing this filer's row, and its CUSIP is not this
            // security's retired identity.
            if (
                UsEquityDirectory.MainLine(stock).Security.Cusip == null
                || !cusipsByTicker.TryGetValue(
                    UsEquityDirectory.MainLine(stock).Ticker,
                    out var seen
                )
            )
                continue;

            var retired = seen.Where(c =>
                    CusipIdentity.SameIssuer(c, UsEquityDirectory.MainLine(stock).Security.Cusip)
                )
                .ToList();
            if (retired.Count == 0)
                continue;

            recorded += await stockManager.RecordRetiredCusipAliases(stock, retired);
        }

        return recorded;
    }

    private async Task<Dictionary<string, List<HistoricalTickerIdentity>>> BuildInactiveTickerMap(
        DateTime sweepStartedAt,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var query = stockRepo
            .GetDelistedListings()
            .Where(listing =>
                listing.Cusip == null
                && (
                    listing.HistoricalCusipBackfillRequestedAt == null
                    || listing.HistoricalCusipBackfillRequestedAt <= sweepStartedAt
                )
            );
        if (_workerOptions.TickersToSync?.Count > 0)
        {
            query = query.Where(listing =>
                _workerOptions.TickersToSync.Contains(listing.ListedTicker)
            );
        }

        var listings = await query.ToListAsync(cancellationToken);
        foreach (
            var listing in listings.Where(listing =>
                listing.HistoricalCusipBackfillSweepStartedAt != sweepStartedAt
            )
        )
        {
            listing.HistoricalCusipBackfillCandidates = [];
            listing.HistoricalCusipBackfillCandidateOn = null;
            listing.HistoricalCusipBackfillAmbiguous = false;
            listing.HistoricalCusipBackfillSweepStartedAt = sweepStartedAt;
        }
        await stockRepo.SaveChanges();

        var identities = listings.Select(listing => new HistoricalTickerIdentity(
            listing.Id,
            listing.ListedTicker,
            listing.DelistedOn
        ));

        return identities
            .Where(identity => !string.IsNullOrWhiteSpace(identity.Ticker))
            .GroupBy(identity => identity.Ticker, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group.OrderBy(identity => identity.DelistedOn).ToList(),
                StringComparer.OrdinalIgnoreCase
            );
    }

    internal static bool TryResolveHistoricalIdentity(
        string symbol,
        DateOnly settlementDate,
        Dictionary<string, List<HistoricalTickerIdentity>> tickerMap,
        Dictionary<string, string> strippedAliases,
        out Guid listingId
    )
    {
        listingId = default;
        var ticker = tickerMap.ContainsKey(symbol)
            ? symbol
            : strippedAliases.GetValueOrDefault(symbol);
        if (ticker == null || !tickerMap.TryGetValue(ticker, out var identities))
        {
            return false;
        }

        var eligible = identities
            .Where(identity => settlementDate <= identity.DelistedOn)
            .OrderBy(identity => identity.DelistedOn)
            .Take(2)
            .ToList();
        if (
            eligible.Count == 0
            || (eligible.Count > 1 && eligible[0].DelistedOn == eligible[1].DelistedOn)
        )
        {
            return false;
        }

        listingId = eligible[0].ListingId;
        return true;
    }

    private async Task<int> SeedInactiveCusips(
        Dictionary<Guid, (string Cusip, DateOnly SettlementDate)> latestByListing,
        DateTime sweepStartedAt,
        CancellationToken cancellationToken
    )
    {
        if (latestByListing.Count == 0)
        {
            return 0;
        }

        using var scope = _scopeFactory.CreateScope();
        EquityIdentityManager stockManager =
            scope.ServiceProvider.GetRequiredService<EquityIdentityManager>();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var listingIds = latestByListing.Keys.ToList();
        var owners = await dbContext
            .Set<EquityListingRetirementEvidence>()
            .Where(listing => listingIds.Contains(listing.Id))
            .Select(listing => new { listing.Id, listing.EquityIssuerId })
            .ToDictionaryAsync(
                listing => listing.Id,
                listing => listing.EquityIssuerId,
                cancellationToken
            );
        var seeded = 0;
        foreach (var candidate in latestByListing.OrderBy(candidate => candidate.Key))
        {
            var result = await stockManager.SeedDelistedListingCusip(
                candidate.Key,
                candidate.Value.Cusip,
                candidate.Value.SettlementDate,
                sweepStartedAt,
                cancellationToken,
                pairs =>
                    RefuseWithdrawnPairs(
                        dbContext,
                        owners.GetValueOrDefault(candidate.Key),
                        pairs,
                        cancellationToken
                    )
            );
            if (result == DelistedListingCusipSeedResult.ClaimedByAnotherStock)
            {
                _logger.LogWarning(
                    "Inactive FTD listing {ListingId} resolved to CUSIP {Cusip}, but that CUSIP is already claimed by another stock — skipping",
                    candidate.Key,
                    candidate.Value.Cusip
                );
            }
            if (result == DelistedListingCusipSeedResult.Seeded)
            {
                seeded++;
            }
        }

        return seeded;
    }

    private async Task StageInactiveCusipEvidence(
        IEnumerable<HistoricalCusipCandidate> candidates,
        DateTime sweepStartedAt,
        CancellationToken cancellationToken
    )
    {
        var batch = candidates.ToList();
        if (batch.Count == 0)
        {
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var listings = await stockRepo
            .GetDelistedListings()
            .Where(listing =>
                batch.Select(candidate => candidate.ListingId).Distinct().Contains(listing.Id)
                && listing.Cusip == null
                && listing.HistoricalCusipBackfillSweepStartedAt == sweepStartedAt
            )
            .ToListAsync(cancellationToken);
        foreach (var listing in listings)
        {
            ApplyHistoricalCusipEvidence(
                listing,
                batch.Where(candidate => candidate.ListingId == listing.Id)
            );
        }
        await stockRepo.SaveChanges();

        var staged = await stockRepo
            .GetDelistedListings()
            .Where(listing =>
                listing.Cusip == null
                && listing.HistoricalCusipBackfillSweepStartedAt == sweepStartedAt
            )
            .ToListAsync(cancellationToken);
        RejectContestedHistoricalCusips(staged);
        await stockRepo.SaveChanges();
    }

    internal static void RejectContestedHistoricalCusips(
        IEnumerable<EquityListingRetirementEvidence> listings
    )
    {
        var contestedListingIds = listings
            .SelectMany(listing =>
                listing
                    .HistoricalCusipBackfillCandidates.Distinct(StringComparer.OrdinalIgnoreCase)
                    .Select(cusip => new { listing.Id, Cusip = cusip })
            )
            .GroupBy(claim => claim.Cusip, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Select(claim => claim.Id).Distinct().Count() > 1)
            .SelectMany(group => group.Select(claim => claim.Id))
            .ToHashSet();
        foreach (
            var contested in listings.Where(listing => contestedListingIds.Contains(listing.Id))
        )
        {
            contested.HistoricalCusipBackfillAmbiguous = true;
        }
    }

    internal static void ApplyHistoricalCusipEvidence(
        EquityListingRetirementEvidence listing,
        IEnumerable<HistoricalCusipCandidate> candidates
    )
    {
        foreach (var candidate in candidates)
        {
            if (
                listing.HistoricalCusipBackfillCandidateOn == null
                || candidate.SettlementDate > listing.HistoricalCusipBackfillCandidateOn
            )
            {
                listing.HistoricalCusipBackfillCandidates = [candidate.Cusip];
                listing.HistoricalCusipBackfillCandidateOn = candidate.SettlementDate;
                listing.HistoricalCusipBackfillAmbiguous = false;
                continue;
            }
            if (
                candidate.SettlementDate == listing.HistoricalCusipBackfillCandidateOn
                && !listing.HistoricalCusipBackfillCandidates.Contains(
                    candidate.Cusip,
                    StringComparer.OrdinalIgnoreCase
                )
            )
            {
                listing.HistoricalCusipBackfillCandidates.Add(candidate.Cusip);
                listing.HistoricalCusipBackfillAmbiguous = true;
            }
        }
    }

    private async Task FinalizeInactiveCusips(
        DateTime sweepStartedAt,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var staged = await stockRepo
            .GetDelistedListings()
            .Where(listing =>
                listing.Cusip == null
                && listing.HistoricalCusipBackfillSweepStartedAt == sweepStartedAt
                && listing.HistoricalCusipBackfillCandidateOn != null
            )
            .ToListAsync(cancellationToken);
        var candidates = staged
            .Where(listing =>
                !listing.HistoricalCusipBackfillAmbiguous
                && listing.HistoricalCusipBackfillCandidates.Count == 1
            )
            .ToDictionary(
                listing => listing.Id,
                listing =>
                    (
                        listing.HistoricalCusipBackfillCandidates[0],
                        listing.HistoricalCusipBackfillCandidateOn!.Value
                    )
            );

        var seeded = await SeedInactiveCusips(candidates, sweepStartedAt, cancellationToken);
        if (seeded > 0)
        {
            _logger.LogInformation(
                "Inactive-CUSIP sweep: seeded {Count} identity CUSIP(s) after the complete archive pass",
                seeded
            );
        }
    }

    private static bool IsOldestArchiveFile(string fileName) =>
        fileName != null
        && string.Equals(fileName, GetFileNames(OldestAvailableDate)[0], StringComparison.Ordinal);

    private async Task<(List<string> FileNames, DateTime? StartedAt)> NextInactiveCusipSweepFiles(
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<BackfillStateRepository>();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        var state = await stateRepo.GetByName(InactiveCusipSweepCursorName);

        var pending = stockRepo.GetDelistedListings().Where(listing => listing.Cusip == null);
        if (_workerOptions.TickersToSync?.Count > 0)
        {
            pending = pending.Where(listing =>
                _workerOptions.TickersToSync.Contains(listing.ListedTicker)
            );
        }

        if (state == null)
        {
            if (!await pending.AnyAsync(cancellationToken))
            {
                return ([], null);
            }

            state = new BackfillState
            {
                Name = InactiveCusipSweepCursorName,
                LastFullRescanAt = DateTime.UtcNow,
            };
            stateRepo.Add(state);
            await stateRepo.SaveChanges();
        }

        var all = GetStableHistoricalFileNames(
            OldestAvailableDate,
            DateOnly.FromDateTime(state.LastFullRescanAt ?? DateTime.UtcNow)
        );
        all.Reverse();
        var startIndex = 0;
        if (state.Floor != null)
        {
            var index = all.IndexOf(FileNameOf(state.Floor.Value));
            if (index < 0)
            {
                return ([], state.LastFullRescanAt);
            }
            startIndex = index + 1;
        }

        if (startIndex >= all.Count)
        {
            var startedAt = state.LastFullRescanAt ?? DateTime.MinValue;
            var requestedAfterStart = await pending.AnyAsync(
                listing =>
                    listing.HistoricalCusipBackfillRequestedAt != null
                    && listing.HistoricalCusipBackfillRequestedAt > startedAt,
                cancellationToken
            );
            if (!requestedAfterStart)
            {
                return ([], state.LastFullRescanAt);
            }

            state.Floor = null;
            state.LastFullRescanAt = DateTime.UtcNow;
            await stateRepo.SaveChanges();
            all = GetStableHistoricalFileNames(
                OldestAvailableDate,
                DateOnly.FromDateTime(state.LastFullRescanAt.Value)
            );
            all.Reverse();
            startIndex = 0;
        }

        return (
            all.Skip(startIndex).Take(AliasSweepFilesPerCycle).ToList(),
            state.LastFullRescanAt
        );
    }

    // The sweeps run oldest-first from the start of the archive and stop once their
    // frontier passes the newest file — the live import owns everything from there.
    private async Task<List<string>> NextSweepFiles(string cursorName) =>
        FilesAfter((await LoadSweepState(cursorName))?.Floor);

    private async Task<BackfillState> LoadSweepState(string cursorName)
    {
        using var scope = _scopeFactory.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<BackfillStateRepository>()
            .GetAll()
            .AsNoTracking()
            .FirstOrDefaultAsync(state => state.Name == cursorName);
    }

    private static List<string> FilesAfter(DateTime? frontier)
    {
        var all = GetFileNames(OldestAvailableDate);
        var startIndex = 0;
        if (frontier != null)
        {
            // A frontier no current file name matches means the archive naming moved on;
            // sweeping from the start again would re-download years for nothing.
            var index = all.IndexOf(FileNameOf(frontier.Value));
            if (index < 0)
                return null;
            startIndex = index + 1;
        }

        return all.Skip(startIndex).Take(AliasSweepFilesPerCycle).ToList();
    }

    private async Task<bool> AdvanceListedRecordSweep(
        BackfillState place,
        string lastFileName,
        CancellationToken cancellationToken
    )
    {
        using var scope = _scopeFactory.CreateScope();
        return await scope
            .ServiceProvider.GetRequiredService<BackfillStateRepository>()
            .Advance(
                ListedRecordSweepCursorName,
                place,
                FrontierOf(lastFileName),
                cancellationToken
            );
    }

    private async Task AdvanceSweepFrontier(string cursorName, string lastFileName)
    {
        using var scope = _scopeFactory.CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<BackfillStateRepository>();
        var state = await stateRepo.GetByName(cursorName);
        if (state == null)
        {
            state = new BackfillState { Name = cursorName };
            stateRepo.Add(state);
        }

        state.Floor = FrontierOf(lastFileName);
        await stateRepo.SaveChanges();
    }

    internal static DateTime FrontierOf(string fileName) => FailsArchive.FrontierOf(fileName);

    internal static string FileNameOf(DateTime frontier) => FailsArchive.FileNameOf(frontier);

    internal static bool IsArchiveReadThrough(DateTime frontier) =>
        FailsArchive.IsReadThrough(frontier);

    internal static bool SweepHasBacklog(IReadOnlyList<string> requested, string lastCompleted) =>
        requested.Count == AliasSweepFilesPerCycle
        && string.Equals(requested[^1], lastCompleted, StringComparison.Ordinal);

    private const string AliasSweepCursorName = "Ftd.RetiredCusipSweep";

    private const string InactiveCusipSweepCursorName = "Ftd.InactiveCusipSweep";

    internal const string ListedCusipSweepCursorName = "Ftd.ListedCusipSweepV3";

    internal const string ListedCusipSettlementCursorName = FailsArchive.SettlementSweepCursorName;

    // V2 replays the archive once more for secondary directory lines (second share classes,
    // preferreds), which the listed map first admitted after V1 completed.
    internal const string ListedRecordSweepCursorName = "Ftd.ListedRecordSweepV2";

    private const string SkippedTickerPrefix = FailsArchive.SkippedTickerPrefix;

    // Twelve fortnightly files ≈ six months per bounded cycle. The worker requests a
    // short continuation while a full batch remains, yielding between bursts instead of
    // monopolizing the shared SEC budget or sleeping a day with a repair outstanding.
    private const int AliasSweepFilesPerCycle = 12;

    private sealed record LiveIdentityEvidence(
        string SourceFile,
        DateOnly LatestPrimaryDate,
        List<FtdRecord> PrimaryRecords,
        List<FtdRecord> Records
    );

    private sealed record SecondaryIdentityObservation(
        Guid StockId,
        string Ticker,
        FtdRecord Record
    );

    private static string FtdMonthOf(string fileName) => fileName[8..14];

    private static void AccumulateLiveIdentityEvidence(
        string fileName,
        List<FtdRecord> records,
        Dictionary<string, Guid> primaryMap,
        Dictionary<string, (Guid StockId, string Ticker)> secondaryMap,
        Dictionary<string, LiveIdentityEvidence> evidenceByTicker
    )
    {
        var strippedPrimaryAliases = BuildStrippedTickerAliases(primaryMap);
        var primaryObservations = new Dictionary<string, List<FtdRecord>>(
            StringComparer.OrdinalIgnoreCase
        );
        foreach (var record in records)
        {
            if (
                string.IsNullOrEmpty(record.Cusip)
                || string.IsNullOrEmpty(record.Symbol)
                || !TryResolveSymbol(
                    record.Symbol,
                    primaryMap,
                    strippedPrimaryAliases,
                    out var ticker
                )
            )
            {
                continue;
            }

            if (!primaryObservations.TryGetValue(ticker, out var rows))
            {
                rows = [];
                primaryObservations[ticker] = rows;
            }
            rows.Add(record);
        }

        var secondaryObservations = BuildLatestSecondaryObservations(
            records,
            primaryMap,
            secondaryMap
        );

        foreach (var pair in primaryObservations)
        {
            var latestDate = pair.Value.Max(record => record.SettlementDate);
            var latestPrimaryRecords = pair
                .Value.Where(record => record.SettlementDate == latestDate)
                .ToList();
            var stockId = primaryMap[pair.Key];
            var candidateRecords = latestPrimaryRecords
                .Concat(
                    secondaryObservations.TryGetValue(stockId, out var secondaryRows)
                        ? secondaryRows.Select(observation => observation.Record)
                        : []
                )
                .ToList();
            var candidate = new LiveIdentityEvidence(
                fileName,
                latestDate,
                latestPrimaryRecords,
                candidateRecords
            );

            MergeLiveIdentityEvidence(pair.Key, candidate, evidenceByTicker);
        }
    }

    private static void MergeLiveIdentityEvidence(
        string ticker,
        LiveIdentityEvidence candidate,
        Dictionary<string, LiveIdentityEvidence> evidenceByTicker
    )
    {
        if (!evidenceByTicker.TryGetValue(ticker, out var current))
        {
            evidenceByTicker[ticker] = candidate;
            return;
        }
        if (candidate.LatestPrimaryDate > current.LatestPrimaryDate)
        {
            evidenceByTicker[ticker] = candidate;
            return;
        }
        if (candidate.LatestPrimaryDate < current.LatestPrimaryDate)
            return;

        var latestCusips = current
            .PrimaryRecords.Concat(candidate.PrimaryRecords)
            .Select(record => record.Cusip.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToList();
        if (latestCusips.Count > 1)
        {
            var ambiguousPrimaryRecords = current
                .PrimaryRecords.Concat(candidate.PrimaryRecords)
                .ToList();
            evidenceByTicker[ticker] = new LiveIdentityEvidence(
                string.CompareOrdinal(candidate.SourceFile, current.SourceFile) > 0
                    ? candidate.SourceFile
                    : current.SourceFile,
                candidate.LatestPrimaryDate,
                ambiguousPrimaryRecords,
                ambiguousPrimaryRecords
            );
            return;
        }

        if (string.CompareOrdinal(candidate.SourceFile, current.SourceFile) > 0)
            evidenceByTicker[ticker] = candidate;
    }

    /// <summary>
    /// Seeds and updates CUSIP values on CommonStock records by matching FTD
    /// ticker→CUSIP pairs. Beyond filling stocks that have no CUSIP yet, this is
    /// the pipeline's only detector for issuer-level CUSIP changes (share-class
    /// conversions, reincorporations): the CNS feed keys rows by trading symbol,
    /// so when a symbol's CUSIP moves, the stored stock must follow — otherwise
    /// every new 13F line for the stock references a CUSIP nothing maps and the
    /// stock's holders silently collapse to the laggards still filing the old one.
    /// </summary>
    private async Task<int> SeedCusips(
        List<FtdRecord> records,
        Dictionary<string, Guid> tickerMap,
        CancellationToken cancellationToken
    )
    {
        var secondaryMap = await BuildSecondaryTickerMap(tickerMap, cancellationToken);
        return await SeedCusipsWithSecondaryMap(
            records,
            tickerMap,
            secondaryMap,
            cancellationToken
        );
    }

    private async Task<int> SeedCusipsWithSecondaryMap(
        List<FtdRecord> records,
        Dictionary<string, Guid> tickerMap,
        Dictionary<string, (Guid StockId, string Ticker)> secondaryMap,
        CancellationToken cancellationToken
    )
    {
        var strippedAliases = BuildStrippedTickerAliases(tickerMap);
        // Latest settlement date wins: during a CUSIP transition a single FTD
        // file can carry both the retiring and the replacement CUSIP for one
        // symbol, and the most recent trading day reflects the current security.
        var primaryObservations = new Dictionary<string, List<FtdRecord>>(
            StringComparer.OrdinalIgnoreCase
        );
        foreach (var record in records)
        {
            if (string.IsNullOrEmpty(record.Cusip) || string.IsNullOrEmpty(record.Symbol))
                continue;
            if (!TryResolveSymbol(record.Symbol, tickerMap, strippedAliases, out var ticker))
                continue;
            if (!primaryObservations.TryGetValue(ticker, out var rows))
            {
                rows = [];
                primaryObservations[ticker] = rows;
            }
            rows.Add(record);
        }

        var tickerToCusip = primaryObservations
            .Select(pair =>
            {
                var latestDate = pair.Value.Max(record => record.SettlementDate);
                var latestCusips = pair
                    .Value.Where(record => record.SettlementDate == latestDate)
                    .Select(record => record.Cusip.Trim().ToUpperInvariant())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(2)
                    .ToList();
                return (
                    Ticker: pair.Key,
                    Cusip: latestCusips.Count == 1 ? latestCusips[0] : null,
                    SettlementDate: latestDate
                );
            })
            .Where(candidate => candidate.Cusip != null)
            .ToDictionary(
                candidate => candidate.Ticker,
                candidate => (candidate.Cusip, candidate.SettlementDate),
                StringComparer.OrdinalIgnoreCase
            );

        if (tickerToCusip.Count == 0)
            return 0;

        var secondaryCusips = BuildLatestSecondaryCusips(records, tickerMap, secondaryMap);

        using var scope = _scopeFactory.CreateScope();
        EquityIssuerRepository stockRepo =
            scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
        EquityIdentityManager stockManager =
            scope.ServiceProvider.GetRequiredService<EquityIdentityManager>();

        var tickers = tickerToCusip.Keys.ToList();
        var stocks = await stockRepo.GetUsByTickers(tickers).ToListAsync(cancellationToken);

        // Guard against ticker recycling: if a delisted issuer's symbol is
        // reassigned to a different company before CompanySync retires the
        // stale stock, the FTD feed maps the freed symbol to the NEW issuer's
        // CUSIP. Adopting a CUSIP that is currently another tracked stock's
        // identity would leave two stocks sharing one CUSIP (the CommonStock
        // Cusip index is non-unique) and misroute that CUSIP's 13F lines, so
        // such rows are skipped — CompanySync owns ticker reassignment.
        var resolvedCusips = tickerToCusip.Values.Select(v => v.Cusip).Distinct().ToList();
        var cusipOwners = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        void AddOwner(string cusip, Guid ownerId)
        {
            if (!cusipOwners.TryGetValue(cusip, out var ownerIds))
            {
                ownerIds = [];
                cusipOwners[cusip] = ownerIds;
            }
            ownerIds.Add(ownerId);
        }

        var owners = await stockRepo
            .GetSecurities()
            .Where(s => s.Cusip != null && resolvedCusips.Contains(s.Cusip))
            .Select(s => new { Id = s.EquityIssuerId, s.Cusip })
            .ToListAsync(cancellationToken);
        foreach (var owner in owners)
        {
            AddOwner(owner.Cusip, owner.Id);
        }
        var aliasOwners = await stockRepo
            .GetCusipAliases()
            .Where(alias => resolvedCusips.Contains(alias.Cusip))
            .Select(alias => new { alias.EquityIssuerId, alias.Cusip })
            .ToListAsync(cancellationToken);
        foreach (var owner in aliasOwners)
        {
            AddOwner(owner.Cusip, owner.EquityIssuerId);
        }
        var listedClaimRows = await stockRepo
            .GetListedCusips()
            .Where(listing => resolvedCusips.Contains(listing.Cusip))
            .Select(listing => new
            {
                listing.EquityIssuerId,
                listing.ListedTicker,
                listing.Cusip,
            })
            .ToListAsync(cancellationToken);

        var registrations = await CoverPageRegistration.Load(
            scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
            stocks.Select(stock => stock.Id).ToList(),
            cancellationToken
        );
        var handovers = await stockRepo.GetHandovers(
            stocks.Select(stock => stock.Id).ToList(),
            cancellationToken
        );

        var seeded = 0;
        foreach (EquityIssuer stock in stocks)
        {
            if (
                !tickerToCusip.TryGetValue(
                    UsEquityDirectory.MainLine(stock).Ticker,
                    out var resolved
                )
            )
                continue;
            // A row settled before SEC handed a successor registrant the ticker identifies the
            // predecessor's share, whose CUSIP adoption retired to an alias; only a later row re-proves it.
            // SetCusip checks again under its lock, for an adoption committed after this read.
            if (
                handovers.TryGetValue(stock.Id, out var handover)
                && resolved.SettlementDate < handover
            )
                continue;
            if (
                string.Equals(
                    UsEquityDirectory.MainLine(stock).Security.Cusip,
                    resolved.Cusip,
                    StringComparison.OrdinalIgnoreCase
                )
            )
                continue;
            var listedClaim = listedClaimRows.FirstOrDefault(listing =>
                string.Equals(listing.Cusip, resolved.Cusip, StringComparison.OrdinalIgnoreCase)
            );
            var promotesExactListing =
                listedClaim?.EquityIssuerId == stock.Id
                && string.Equals(
                    listedClaim.ListedTicker,
                    UsEquityDirectory.MainLine(stock).Ticker,
                    StringComparison.OrdinalIgnoreCase
                );
            // A security holding no CUSIP (released by a successor adoption) displaces no sibling.
            var displaces = UsEquityDirectory.MainLine(stock).Security.Cusip != null;
            var displacedTicker =
                promotesExactListing && displaces
                    ? ResolveDisplacedListedTicker(stock, secondaryCusips)
                    : null;
            if (
                (listedClaim != null && !promotesExactListing)
                || (promotesExactListing && displaces && displacedTicker == null)
                || (
                    cusipOwners.TryGetValue(resolved.Cusip, out var ownerIds)
                    && ownerIds.Any(ownerId => ownerId != stock.Id)
                )
            )
            {
                _logger.LogWarning(
                    "FTD maps {Ticker} to CUSIP {Cusip}, but that CUSIP already identifies another tracked stock — skipping (possible ticker reuse)",
                    UsEquityDirectory.MainLine(stock).Ticker,
                    resolved.Cusip
                );
                continue;
            }

            // Route through the manager so a StockCusipChanged event is
            // published (outbox) — lets Holdings backfill any 13F data
            // sets processed before this stock had a CUSIP (or while it
            // still carried the retired one, kept as an alias).
            var releasedSiblingTicker = ResolveReleasedSiblingTicker(
                stock,
                resolved.Cusip,
                registrations.GetValueOrDefault(stock.Id, [])
            );
            var renamedPredecessorTicker =
                releasedSiblingTicker == null
                    ? ResolveRenamedPredecessorTicker(
                        stock,
                        resolved.Cusip,
                        registrations.GetValueOrDefault(stock.Id, [])
                    )
                    : null;
            if (
                await stockManager.SetCusip(
                    stock,
                    resolved.Cusip,
                    displacedTicker,
                    releasedSiblingTicker,
                    resolved.SettlementDate,
                    renamedPredecessorTicker
                )
            )
            {
                AddOwner(resolved.Cusip, stock.Id);
                seeded++;
            }
        }

        return seeded;
    }

    private static Dictionary<Guid, List<(string Ticker, string Cusip)>> BuildLatestSecondaryCusips(
        IEnumerable<FtdRecord> records,
        Dictionary<string, Guid> primaryMap,
        Dictionary<string, (Guid StockId, string Ticker)> secondaryMap
    )
    {
        var observations = BuildLatestSecondaryObservations(records, primaryMap, secondaryMap);
        var unambiguous = observations
            .SelectMany(pair =>
                pair.Value.GroupBy(
                        observation => observation.Ticker,
                        StringComparer.OrdinalIgnoreCase
                    )
                    .Select(group =>
                    {
                        var latestCusips = group
                            .Select(observation =>
                                observation.Record.Cusip.Trim().ToUpperInvariant()
                            )
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Take(2)
                            .ToList();
                        return (
                            StockId: pair.Key,
                            Ticker: group.Key,
                            Cusip: latestCusips.Count == 1 ? latestCusips[0] : null
                        );
                    })
            )
            .Where(pair => pair.Cusip != null)
            .ToList();

        return unambiguous
            .GroupBy(pair => pair.StockId)
            .ToDictionary(
                group => group.Key,
                group => group.Select(pair => (pair.Ticker, pair.Cusip)).ToList()
            );
    }

    private static Dictionary<
        Guid,
        List<SecondaryIdentityObservation>
    > BuildLatestSecondaryObservations(
        IEnumerable<FtdRecord> records,
        Dictionary<string, Guid> primaryMap,
        Dictionary<string, (Guid StockId, string Ticker)> secondaryMap
    )
    {
        var strippedAliases = BuildStrippedSecondaryAliases(secondaryMap, primaryMap);
        var observations = new Dictionary<(Guid StockId, string Ticker), List<FtdRecord>>();
        foreach (var record in records)
        {
            if (
                string.IsNullOrEmpty(record.Cusip)
                || string.IsNullOrEmpty(record.Symbol)
                || primaryMap.ContainsKey(record.Symbol)
            )
                continue;

            if (
                !secondaryMap.TryGetValue(record.Symbol, out var listing)
                && !(
                    strippedAliases.TryGetValue(record.Symbol, out var spelled)
                    && secondaryMap.TryGetValue(spelled, out listing)
                )
            )
                continue;

            var key = (listing.StockId, listing.Ticker);
            if (!observations.TryGetValue(key, out var rows))
            {
                rows = [];
                observations[key] = rows;
            }
            rows.Add(record);
        }

        return observations
            .SelectMany(pair =>
            {
                var latestDate = pair.Value.Max(record => record.SettlementDate);
                return pair
                    .Value.Where(record => record.SettlementDate == latestDate)
                    .Select(record => new SecondaryIdentityObservation(
                        pair.Key.StockId,
                        pair.Key.Ticker,
                        record
                    ));
            })
            .GroupBy(observation => observation.StockId)
            .ToDictionary(group => group.Key, group => group.ToList());
    }

    // A sibling security holding the presentation's CUSIP is released only when the SEC registered
    // both tickers on one 12(b) cover page, which a renamed predecessor never shares.
    internal static string ResolveReleasedSiblingTicker(
        EquityIssuer stock,
        string cusip,
        IReadOnlyCollection<(string Symbol, string Accession)> registrations
    )
    {
        var holders = stock
            .Securities.Where(security =>
                security.Id != UsEquityDirectory.MainLine(stock).EquitySecurityId
                && string.Equals(security.Cusip, cusip, StringComparison.OrdinalIgnoreCase)
            )
            .ToList();
        if (holders.Count != 1)
            return null;
        var tickers = holders[0]
            .Listings.Where(listing => listing.MarketCountryCode == "US")
            .Select(listing => listing.Ticker.ToUpperInvariant())
            .Distinct()
            .ToList();
        return
            tickers.Count == 1
            && CoverPageRegistration.RegisteredTogether(
                registrations,
                UsEquityDirectory.MainLine(stock).Ticker,
                tickers[0]
            )
            ? tickers[0]
            : null;
    }

    // A CUSIP-less presentation's CUSIP held by another security of the issuer names that
    // security's ticker as a renamed predecessor only when the two never shared a 12(b) cover page,
    // which distinct classes (a warrant, a note) registered together always do.
    internal static string ResolveRenamedPredecessorTicker(
        EquityIssuer stock,
        string cusip,
        IReadOnlyCollection<(string Symbol, string Accession)> registrations
    )
    {
        if (UsEquityDirectory.MainLine(stock).Security.Cusip != null)
            return null;
        var holders = stock
            .Securities.Where(security =>
                security.Id != UsEquityDirectory.MainLine(stock).EquitySecurityId
                && string.Equals(security.Cusip, cusip, StringComparison.OrdinalIgnoreCase)
            )
            .ToList();
        if (holders.Count != 1)
            return null;
        var tickers = holders[0]
            .Listings.Where(listing => listing.MarketCountryCode == "US")
            .Select(listing => listing.Ticker.ToUpperInvariant())
            .Distinct()
            .ToList();
        return
            tickers.Count == 1
            && !string.Equals(
                tickers[0],
                UsEquityDirectory.MainLine(stock).Ticker,
                StringComparison.OrdinalIgnoreCase
            )
            && !CoverPageRegistration.RegisteredTogether(
                registrations,
                UsEquityDirectory.MainLine(stock).Ticker,
                tickers[0]
            )
            ? tickers[0]
            : null;
    }

    internal sealed record RenamedPredecessorCandidate(
        Guid EquityIssuerId,
        string PresentationTicker,
        string Cusip,
        List<SiblingListing> PredecessorListings
    );

    internal sealed record RenamedPredecessorHandover(
        Guid EquityIssuerId,
        string PresentationTicker,
        string Cusip,
        string PredecessorTicker,
        DateOnly SettledOn
    );

    /// <summary>
    /// Moves a CUSIP from a retired security to its issuer's CUSIP-less active presentation when the
    /// stored fails spans show it last trading under the presentation ticker after that security
    /// retired: a renamed share the live replay month no longer covers. Idempotent, since a moved
    /// CUSIP leaves no candidate behind.
    /// </summary>
    public async Task<int> ReconcileRenamedPredecessorCusips(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            EquityIssuerRepository stockRepo =
                scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
            var candidates = await RenamedPredecessorCandidates(stockRepo)
                .ToListAsync(cancellationToken);
            if (candidates.Count == 0)
                return 0;

            var cusips = candidates.Select(candidate => candidate.Cusip).Distinct().ToList();
            var spans = await scope
                .ServiceProvider.GetRequiredService<FailToDeliverCusipSpanRepository>()
                .GetAll()
                .Where(span => cusips.Contains(span.Cusip))
                .ToListAsync(cancellationToken);
            var issuerIds = candidates.Select(candidate => candidate.EquityIssuerId).ToList();
            var registrations = await CoverPageRegistration.Load(
                scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
                issuerIds,
                cancellationToken
            );
            var handovers = await stockRepo.GetHandovers(issuerIds, cancellationToken);

            var reconciled = 0;
            foreach (
                var handover in PlanRenamedPredecessorHandovers(
                    candidates,
                    spans,
                    registrations,
                    handovers
                )
            )
            {
                if (await HandOverRenamedPredecessorCusip(scope.ServiceProvider, handover))
                    reconciled++;
            }
            return reconciled;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handing CUSIPs from renamed predecessors to presentations");
            await _errorReporter.Report(
                ErrorSource.FtdScraper,
                "FtdImport.ReconcileRenamedPredecessorCusips",
                ex,
                null
            );
            return 0;
        }
    }

    // Each retired security holding a CUSIP its issuer's CUSIP-less, active US presentation lacks. A second line abroad
    // neither keeps a security alive nor makes one of it.
    internal static IQueryable<RenamedPredecessorCandidate> RenamedPredecessorCandidates(
        EquityIssuerRepository stockRepo
    ) =>
        stockRepo
            .GetSecurities()
            .Where(holder =>
                holder.Cusip != null
                && holder.Issuer.Presentation != null
                && holder.Id != UsEquityDirectory.MainLine(holder.Issuer).EquitySecurityId
                && UsEquityDirectory.MainLine(holder.Issuer).Security.Cusip == null
                && UsEquityDirectory.MainLine(holder.Issuer).MarketCountryCode == "US"
                && UsEquityDirectory.MainLine(holder.Issuer).Active
                && UsEquityDirectory.MainLine(holder.Issuer).DelistedOn == null
                && holder.Listings.Any(listing => !listing.IsSecondLine)
                && holder.Listings.All(listing =>
                    listing.IsSecondLine || !listing.Active || listing.DelistedOn != null
                )
            )
            .Select(holder => new RenamedPredecessorCandidate(
                holder.EquityIssuerId,
                UsEquityDirectory.MainLine(holder.Issuer).Ticker,
                holder.Cusip.ToUpper(),
                holder
                    .Listings.Where(listing => listing.MarketCountryCode == "US")
                    .Select(listing => new SiblingListing(listing.Ticker, listing.DelistedOn))
                    .ToList()
            ));

    /// <summary>
    /// Plans each handover the stored spans prove: the issuer's only retired holder of the CUSIP has
    /// one US ticker, never on a 12(b) cover page with the presentation's, and no symbol traded the
    /// CUSIP after the presentation ticker's span, which ends on or after every dated retirement of
    /// the holder and on or after the issuer's latest successor handover.
    /// </summary>
    internal static List<RenamedPredecessorHandover> PlanRenamedPredecessorHandovers(
        IReadOnlyCollection<RenamedPredecessorCandidate> candidates,
        IReadOnlyCollection<FailToDeliverCusipSpan> spans,
        IReadOnlyDictionary<Guid, List<(string Symbol, string Accession)>> registrations,
        IReadOnlyDictionary<Guid, DateOnly> handovers
    )
    {
        var spansByCusip = spans.ToLookup(
            span => span.Cusip.ToUpperInvariant(),
            StringComparer.Ordinal
        );
        var plans = new List<RenamedPredecessorHandover>();
        foreach (
            var candidate in candidates
                .GroupBy(candidate => (candidate.EquityIssuerId, candidate.Cusip))
                .Where(group => group.Count() == 1)
                .Select(group => group.Single())
        )
        {
            var predecessorTickers = candidate
                .PredecessorListings.Select(listing => listing.Ticker.ToUpperInvariant())
                .Distinct()
                .ToList();
            if (
                predecessorTickers.Count != 1
                || string.Equals(
                    predecessorTickers[0],
                    candidate.PresentationTicker,
                    StringComparison.OrdinalIgnoreCase
                )
                || CoverPageRegistration.RegisteredTogether(
                    registrations.GetValueOrDefault(candidate.EquityIssuerId, []),
                    candidate.PresentationTicker,
                    predecessorTickers[0]
                )
            )
                continue;

            var presentationSymbol = SpanSymbol(candidate.PresentationTicker);
            var cusipSpans = spansByCusip[candidate.Cusip].ToList();
            var presentationSpan = cusipSpans.FirstOrDefault(span =>
                span.Symbol == presentationSymbol
            );
            if (
                presentationSpan == null
                || cusipSpans.Any(span =>
                    span.Symbol != presentationSymbol
                    && span.LastSettledOn > presentationSpan.LastSettledOn
                )
            )
                continue;
            var settledOn = presentationSpan.LastSettledOn;
            if (
                candidate.PredecessorListings.Any(listing => listing.DelistedOn > settledOn)
                || (
                    handovers.TryGetValue(candidate.EquityIssuerId, out var handover)
                    && settledOn < handover
                )
            )
                continue;
            plans.Add(
                new RenamedPredecessorHandover(
                    candidate.EquityIssuerId,
                    candidate.PresentationTicker,
                    candidate.Cusip,
                    predecessorTickers[0],
                    settledOn
                )
            );
        }
        return plans;
    }

    private async Task<bool> HandOverRenamedPredecessorCusip(
        IServiceProvider services,
        RenamedPredecessorHandover handover
    )
    {
        EquityIssuerRepository stockRepo = services.GetRequiredService<EquityIssuerRepository>();
        EquityIdentityManager stockManager = services.GetRequiredService<EquityIdentityManager>();
        var stock = await stockRepo
            .GetAll()
            .SingleAsync(issuer => issuer.Id == handover.EquityIssuerId);
        // The plan was made on the candidate snapshot; a presentation that moved since abstains.
        var presentation = UsEquityDirectory.MainLine(stock);
        if (
            presentation == null
            || presentation.Ticker != handover.PresentationTicker
            || presentation.Security.Cusip != null
        )
            return false;

        if (
            await stockManager.SetCusip(
                stock,
                handover.Cusip,
                evidenceSettledOn: handover.SettledOn,
                renamedPredecessorTicker: handover.PredecessorTicker
            )
        )
        {
            _logger.LogInformation(
                "Moved CUSIP {Cusip} from retired {Predecessor} to its renamed presentation {Ticker}",
                handover.Cusip,
                handover.PredecessorTicker,
                handover.PresentationTicker
            );
            return true;
        }
        _logger.LogWarning(
            "CUSIP {Cusip} trades as {Ticker} after {Predecessor} retired, but the identity write refused the handover",
            handover.Cusip,
            handover.PresentationTicker,
            handover.PredecessorTicker
        );
        return false;
    }

    /// <summary>
    /// Returns a presentation CUSIP to the retired sibling class the SEC states it for, swapping in
    /// the presentation ticker's own listed CUSIP. Reads stored evidence only, because a fully
    /// delisted issuer never reappears in a live replay month.
    /// </summary>
    public async Task<int> ReconcileRetiredSiblingCusips(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            EquityIssuerRepository stockRepo =
                scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
            var candidates = await LoadRetiredSiblingCandidates(stockRepo, cancellationToken);
            if (candidates.Count == 0)
                return 0;

            var cusips = candidates.Select(candidate => candidate.Cusip).Distinct().ToList();
            var retiredClaims = await stockRepo
                .GetDelistedListings()
                .Where(listing =>
                    (listing.Cusip != null && cusips.Contains(listing.Cusip))
                    || listing.HistoricalCusipBackfillCandidates.Any(staged =>
                        cusips.Contains(staged)
                    )
                )
                .Select(listing => new RetiredCusipClaim(
                    listing.EquityIssuerId,
                    listing.ListedTicker,
                    listing.Cusip,
                    listing.HistoricalCusipBackfillCandidates
                ))
                .ToListAsync(cancellationToken);
            var registrations = await CoverPageRegistration.Load(
                scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
                candidates.Select(candidate => candidate.EquityIssuerId).ToList(),
                cancellationToken
            );

            var reconciled = 0;
            foreach (var candidate in candidates)
            {
                var retiredTicker = ResolveRetiredSiblingTicker(
                    candidate.EquityIssuerId,
                    candidate.Ticker,
                    candidate.Cusip,
                    retiredClaims,
                    registrations.GetValueOrDefault(candidate.EquityIssuerId, [])
                );
                if (
                    retiredTicker != null
                    && await ReturnCusipToRetiredSibling(
                        scope.ServiceProvider,
                        candidate,
                        retiredTicker,
                        cancellationToken
                    )
                )
                    reconciled++;
            }
            return reconciled;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error returning CUSIPs to retired sibling listings");
            await _errorReporter.Report(
                ErrorSource.FtdScraper,
                "FtdImport.ReconcileRetiredSiblingCusips",
                ex,
                null
            );
            return 0;
        }
    }

    /// <summary>
    /// Moves a CUSIP to the co-registered sibling class the SEC's fails file states it for, reading
    /// the newest sixteen half-month files at most once a week.
    /// </summary>
    public async Task<int> ReconcileSiblingCusipsFromArchive(CancellationToken cancellationToken)
    {
        try
        {
            if (!await SiblingReconcileDue(cancellationToken))
                return 0;

            using var scope = _scopeFactory.CreateScope();
            EquityIssuerRepository stockRepo =
                scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>();
            EquityIdentityManager stockManager =
                scope.ServiceProvider.GetRequiredService<EquityIdentityManager>();
            var securities = await stockRepo
                .GetSecurities()
                .Where(security =>
                    security.Issuer.Securities.Any(other => other.Cusip != null)
                    && security.Listings.Any(listing => listing.MarketCountryCode == "US")
                )
                .Select(security => new SiblingSecurity(
                    security.Id,
                    security.EquityIssuerId,
                    security.Cusip,
                    security
                        .Listings.Where(listing => listing.MarketCountryCode == "US")
                        .Select(listing => new SiblingListing(listing.Ticker, listing.DelistedOn))
                        .ToList()
                ))
                .ToListAsync(cancellationToken);
            // Only a held CUSIP can move, so every other row is dropped as each file is read.
            var heldCusips = securities
                .Where(security => security.Cusip != null)
                .Select(security => security.Cusip.ToUpperInvariant())
                .ToHashSet(StringComparer.Ordinal);

            var records = new List<FtdRecord>();
            foreach (
                var fileName in GetFileNames(OldestAvailableDate).TakeLast(SiblingReconcileFiles)
            )
            {
                try
                {
                    records.AddRange(
                        (await DownloadAndParse(fileName, cancellationToken)).Where(record =>
                            record.Cusip != null
                            && heldCusips.Contains(record.Cusip.Trim().ToUpperInvariant())
                        )
                    );
                }
                catch (HttpRequestException ex)
                    when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    // An unpublished or permanently missing file carries no observation.
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidDataException)
                {
                    // A partial window could make an older symbol look current, so skip this week.
                    _logger.LogWarning(
                        ex,
                        "Sibling-CUSIP reconcile: failed to read {File}; retrying next cycle",
                        fileName
                    );
                    return 0;
                }
            }

            var candidateIssuers = securities
                .GroupBy(security => security.EquityIssuerId)
                .Where(group => group.Count() > 1)
                .Select(group => group.Key)
                .ToList();
            var registrations = await CoverPageRegistration.Load(
                scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
                candidateIssuers,
                cancellationToken
            );

            var moved = 0;
            foreach (var move in PlanSiblingCusipMoves(records, securities, registrations))
            {
                if (
                    await stockManager.ReassignSiblingCusip(
                        move.EquityIssuerId,
                        move.Cusip,
                        move.HolderTicker,
                        move.SiblingTicker,
                        cancellationToken
                    )
                )
                {
                    _logger.LogInformation(
                        "Moved CUSIP {Cusip} from {Holder} to its sibling class {Sibling}",
                        move.Cusip,
                        move.HolderTicker,
                        move.SiblingTicker
                    );
                    moved++;
                }
                else
                {
                    _logger.LogWarning(
                        "CUSIP {Cusip} on {Holder} trades as sibling {Sibling}, but the identity write refused the move",
                        move.Cusip,
                        move.HolderTicker,
                        move.SiblingTicker
                    );
                }
            }
            await StampSiblingReconcile(cancellationToken);
            return moved;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error moving CUSIPs to their sibling classes");
            await _errorReporter.Report(
                ErrorSource.FtdScraper,
                "FtdImport.ReconcileSiblingCusipsFromArchive",
                ex,
                null
            );
            return 0;
        }
    }

    private const string SiblingReconcileStateName = "Ftd.SiblingCusipReconcileV1";

    // The newest two or three half-month files are not yet published, so sixteen reach back about
    // six months, long enough for a thinly failed class to appear.
    private const int SiblingReconcileFiles = 16;

    private static readonly TimeSpan SiblingReconcileInterval = TimeSpan.FromDays(7);

    private async Task<bool> SiblingReconcileDue(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<BackfillStateRepository>();
        var state = await stateRepo.GetByName(SiblingReconcileStateName);
        return state?.LastFullRescanAt == null
            || state.LastFullRescanAt < DateTime.UtcNow - SiblingReconcileInterval;
    }

    private async Task StampSiblingReconcile(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<BackfillStateRepository>();
        var state = await stateRepo.GetByName(SiblingReconcileStateName);
        if (state == null)
        {
            state = new BackfillState { Name = SiblingReconcileStateName };
            stateRepo.Add(state);
        }
        state.LastFullRescanAt = DateTime.UtcNow;
        await stateRepo.SaveChanges();
    }

    internal sealed record SiblingListing(string Ticker, DateOnly? DelistedOn);

    internal sealed record SiblingSecurity(
        Guid Id,
        Guid EquityIssuerId,
        string Cusip,
        List<SiblingListing> Listings
    );

    internal sealed record SiblingCusipMove(
        Guid EquityIssuerId,
        string Cusip,
        string HolderTicker,
        string SiblingTicker
    );

    /// <summary>
    /// Plans each move the fails file proves: the held CUSIP's latest symbol is the sole ticker of
    /// another security of the same issuer, co-registered with the holder's, and never the holder's.
    /// </summary>
    internal static List<SiblingCusipMove> PlanSiblingCusipMoves(
        IEnumerable<FtdRecord> records,
        IReadOnlyCollection<SiblingSecurity> securities,
        IReadOnlyDictionary<Guid, List<(string Symbol, string Accession)>> registrations
    )
    {
        static string Identity(string symbol) => TickerNormalizer.NormalizeIdentity(symbol);

        var latestByCusip = new Dictionary<string, (DateOnly Date, HashSet<string> Symbols)>(
            StringComparer.OrdinalIgnoreCase
        );
        var cusipsBySymbol = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            var symbol = Identity(record.Symbol);
            var cusip = record.Cusip?.Trim().ToUpperInvariant();
            if (symbol == null || string.IsNullOrEmpty(cusip))
                continue;
            if (!cusipsBySymbol.TryGetValue(symbol, out var seen))
                cusipsBySymbol[symbol] = seen = new HashSet<string>(StringComparer.Ordinal);
            seen.Add(cusip);
            if (
                !latestByCusip.TryGetValue(cusip, out var latest)
                || record.SettlementDate > latest.Date
            )
                latestByCusip[cusip] = (record.SettlementDate, [symbol]);
            else if (record.SettlementDate == latest.Date)
                latest.Symbols.Add(symbol);
        }

        var moves = new List<SiblingCusipMove>();
        foreach (var issuer in securities.GroupBy(security => security.EquityIssuerId))
        {
            var issuerSecurities = issuer.ToList();
            foreach (var holder in issuerSecurities.Where(security => security.Cusip != null))
            {
                var holderTickers = holder
                    .Listings.Select(listing => listing.Ticker)
                    .Distinct()
                    .ToList();
                if (
                    holderTickers.Count != 1
                    || !latestByCusip.TryGetValue(holder.Cusip, out var latest)
                    || latest.Symbols.Count != 1
                )
                    continue;
                var siblingSymbol = latest.Symbols.Single();
                var holderSymbol = Identity(holderTickers[0]);
                if (
                    holderSymbol == null
                    || holderSymbol == siblingSymbol
                    || (
                        cusipsBySymbol.TryGetValue(holderSymbol, out var holderCusips)
                        && holderCusips.Contains(holder.Cusip.ToUpperInvariant())
                    )
                )
                    continue;

                var siblings = issuerSecurities
                    .Where(security =>
                        security.Id != holder.Id
                        && security.Listings.Any(listing =>
                            Identity(listing.Ticker) == siblingSymbol
                        )
                    )
                    .ToList();
                if (siblings.Count != 1 || siblings[0].Cusip != null)
                    continue;
                var siblingListings = siblings[0].Listings;
                if (
                    siblingListings.Select(listing => listing.Ticker).Distinct().Count() != 1
                    || siblingListings.Any(listing =>
                        listing.DelistedOn != null && latest.Date > listing.DelistedOn
                    )
                    || !CoverPageRegistration.RegisteredTogether(
                        registrations.GetValueOrDefault(issuer.Key, []),
                        holderTickers[0],
                        siblingListings[0].Ticker
                    )
                )
                    continue;
                moves.Add(
                    new SiblingCusipMove(
                        issuer.Key,
                        holder.Cusip.ToUpperInvariant(),
                        holderTickers[0],
                        siblingListings[0].Ticker
                    )
                );
            }
        }
        return moves;
    }

    internal sealed record RetiredSiblingCandidate(
        Guid EquityIssuerId,
        string Ticker,
        string Cusip,
        string OwnCusip
    );

    // A presentation ticker with several listed CUSIPs states no single own CUSIP, so it abstains.
    private static async Task<List<RetiredSiblingCandidate>> LoadRetiredSiblingCandidates(
        EquityIssuerRepository stockRepo,
        CancellationToken cancellationToken
    )
    {
        var rows = await stockRepo
            .GetListedCusips()
            .Where(evidence =>
                evidence.Issuer.Presentation != null
                && UsEquityDirectory.MainLine(evidence.Issuer).MarketCountryCode == "US"
                && evidence.ListedTicker == UsEquityDirectory.MainLine(evidence.Issuer).Ticker
                && UsEquityDirectory.MainLine(evidence.Issuer).Security.Cusip != null
                && evidence.Cusip != UsEquityDirectory.MainLine(evidence.Issuer).Security.Cusip
            )
            .Select(evidence => new RetiredSiblingCandidate(
                evidence.EquityIssuerId,
                evidence.ListedTicker,
                UsEquityDirectory.MainLine(evidence.Issuer).Security.Cusip,
                evidence.Cusip
            ))
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.EquityIssuerId)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .ToList();
    }

    private async Task<bool> ReturnCusipToRetiredSibling(
        IServiceProvider services,
        RetiredSiblingCandidate candidate,
        string retiredTicker,
        CancellationToken cancellationToken
    )
    {
        EquityIssuerRepository stockRepo = services.GetRequiredService<EquityIssuerRepository>();
        EquityIdentityManager stockManager = services.GetRequiredService<EquityIdentityManager>();
        var stock = await stockRepo
            .GetAll()
            .SingleAsync(issuer => issuer.Id == candidate.EquityIssuerId, cancellationToken);
        // The decision was made on the candidate snapshot; a presentation that moved since abstains.
        var presentation = UsEquityDirectory.MainLine(stock);
        if (
            presentation?.Ticker != candidate.Ticker
            || !string.Equals(
                presentation.Security.Cusip,
                candidate.Cusip,
                StringComparison.OrdinalIgnoreCase
            )
        )
            return false;

        if (await stockManager.SetCusip(stock, candidate.OwnCusip, retiredTicker))
        {
            _logger.LogInformation(
                "Returned CUSIP {Cusip} from {Ticker} to its retired sibling {Sibling}",
                candidate.Cusip,
                candidate.Ticker,
                retiredTicker
            );
            return true;
        }
        _logger.LogWarning(
            "CUSIP {Cusip} on {Ticker} belongs to retired sibling {Sibling}, but the identity write refused the swap",
            candidate.Cusip,
            candidate.Ticker,
            retiredTicker
        );
        return false;
    }

    internal sealed record RetiredCusipClaim(
        Guid EquityIssuerId,
        string ListedTicker,
        string Cusip,
        List<string> Candidates
    );

    // Exactly one retired listing may state the CUSIP, as its seeded value or its sole staged
    // candidate, sharing a 12(b) cover page with the presentation ticker. The ambiguity flag is not
    // read: the inactive seeder also sets it for exactly this held-by-a-sibling conflict.
    internal static string ResolveRetiredSiblingTicker(
        Guid issuerId,
        string presentationTicker,
        string displacedCusip,
        IEnumerable<RetiredCusipClaim> claims,
        IReadOnlyCollection<(string Symbol, string Accession)> registrations
    )
    {
        var stating = claims
            .Where(claim =>
                string.Equals(claim.Cusip, displacedCusip, StringComparison.OrdinalIgnoreCase)
                || claim.Candidates.Contains(displacedCusip, StringComparer.OrdinalIgnoreCase)
            )
            .ToList();
        if (stating.Count != 1)
            return null;
        var claim = stating[0];
        var attested =
            claim.Cusip != null
                ? string.Equals(claim.Cusip, displacedCusip, StringComparison.OrdinalIgnoreCase)
                : claim.Candidates.Count == 1;
        return
            attested
            && claim.EquityIssuerId == issuerId
            && !string.Equals(
                claim.ListedTicker,
                presentationTicker,
                StringComparison.OrdinalIgnoreCase
            )
            && CoverPageRegistration.RegisteredTogether(
                registrations,
                presentationTicker,
                claim.ListedTicker
            )
            ? claim.ListedTicker.ToUpperInvariant()
            : null;
    }

    private static string ResolveDisplacedListedTicker(
        EquityIssuer stock,
        IReadOnlyDictionary<Guid, List<(string Ticker, string Cusip)>> secondaryCusips
    )
    {
        if (
            UsEquityDirectory.MainLine(stock).Security.Cusip == null
            || !secondaryCusips.TryGetValue(stock.Id, out var candidates)
        )
            return null;

        var matches = candidates
            .Where(candidate =>
                string.Equals(
                    candidate.Cusip,
                    UsEquityDirectory.MainLine(stock).Security.Cusip,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .Select(candidate => candidate.Ticker)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(2)
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>
    /// The CNS fails feed strips the share-class separator from symbols ("BRKB",
    /// "MOGA") while EDGAR tickers keep it ("BRK-B", "MOG-A"), so exact matching
    /// permanently skips class-share issuers. Alias each stored ticker by its
    /// separator-stripped form — but never shadow a real ticker, and drop a
    /// stripped form two tickers collapse onto rather than guess.
    /// </summary>
    private static Dictionary<string, string> BuildStrippedTickerAliases(
        Dictionary<string, Guid> tickerMap
    ) => BuildStrippedTickerAliases(tickerMap.Keys);

    // Secondary lines get no separator-stripped spelling: a stripped preferred ("INNPF" for
    // INN-PF) can be another company's symbol in the same file.
    internal static Dictionary<string, string> BuildListedStrippedAliases(
        IEnumerable<string> tickers,
        IReadOnlySet<string> exactOnlyTickers
    ) => BuildStrippedTickerAliases(tickers.Where(ticker => !exactOnlyTickers.Contains(ticker)));

    private static Dictionary<string, string> BuildStrippedTickerAliases(
        IEnumerable<string> tickers
    )
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tickerSet = new HashSet<string>(tickers, StringComparer.OrdinalIgnoreCase);

        foreach (var ticker in tickerSet)
        {
            var stripped = string.Concat(ticker.Where(char.IsLetterOrDigit));
            if (
                stripped.Length == 0
                || string.Equals(stripped, ticker, StringComparison.OrdinalIgnoreCase)
            )
                continue;
            if (tickerSet.Contains(stripped))
                continue;
            if (!aliases.TryAdd(stripped, ticker))
                ambiguous.Add(stripped);
        }

        foreach (var key in ambiguous)
            aliases.Remove(key);

        return aliases;
    }

    internal sealed record HistoricalTickerIdentity(
        Guid ListingId,
        string Ticker,
        DateOnly DelistedOn
    );

    internal sealed record HistoricalCusipCandidate(
        Guid ListingId,
        string Cusip,
        DateOnly SettlementDate
    );

    private static bool TryResolveSymbol<TValue>(
        string symbol,
        Dictionary<string, TValue> tickerMap,
        Dictionary<string, string> strippedAliases,
        out string ticker
    )
    {
        if (tickerMap.ContainsKey(symbol))
        {
            ticker = symbol;
            return true;
        }

        return strippedAliases.TryGetValue(symbol, out ticker);
    }

    private async Task<int> ImportRecords(
        string fileName,
        List<FtdRecord> records,
        Dictionary<string, ListedSecurityKey> tickerMap,
        HashSet<string> exactOnlyTickers,
        CancellationToken cancellationToken
    )
    {
        // The source reports a cumulative balance; retain its last observation per listing/date.
        using var scope = _scopeFactory.CreateScope();
        var mappings = await SingleUsListings(scope, tickerMap.Values, cancellationToken);
        var grouped = new Dictionary<(Guid ListingId, DateOnly Date), FailToDeliver>();
        // The archive goes back years before a fund listed under its symbol: those rows belong to the
        // symbol's earlier user, and only the sweeps that date its numbers read them.
        var tickerMapService = scope.ServiceProvider.GetRequiredService<TickerMapService>();
        var fundStarts = await tickerMapService.LoadFundSymbolStarts(cancellationToken);
        // The rows of a symbol a closed company used before are told apart by their numbers instead.
        var reusedSymbols = await tickerMapService.LoadReusedCompanySymbols(cancellationToken);
        var reused = new List<(EquityListingReference Listing, FtdRecord Record)>();

        var strippedAliases = BuildListedStrippedAliases(tickerMap.Keys, exactOnlyTickers);
        // A ticker can map to an issuer that has no single native US listing - the directory lists it
        // twice under the same ticker, or not in the US at all. One such record must not abort the
        // file: nothing of it would be stored, so every cycle would read the same file again.
        var skippedTickers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skippedRecords = 0;
        void Group(EquityListingReference listing, FtdRecord record) =>
            grouped[(listing.EquityListingId, record.SettlementDate)] = new FailToDeliver
            {
                EquityListingId = listing.EquityListingId,
                ListedTicker = listing.ListedTicker,
                SettlementDate = record.SettlementDate,
                Quantity = record.Quantity,
                Price = record.Price,
            };
        foreach (var record in records)
        {
            if (
                string.IsNullOrEmpty(record.Symbol)
                || !TryResolveSymbol(record.Symbol, tickerMap, strippedAliases, out var ticker)
                || !tickerMap.TryGetValue(ticker, out var listing)
            )
            {
                continue;
            }

            if (!mappings.TryGetValue(listing, out var listingId))
            {
                skippedTickers.Add(ticker);
                skippedRecords++;
                continue;
            }

            var reference = new EquityListingReference(
                listingId,
                listing.CommonStockId,
                listing.ListedTicker
            );
            if (!fundStarts.Admits(reference, record.SettlementDate))
                continue;

            if (reusedSymbols.Contains((listingId, listing.ListedTicker)))
                reused.Add((reference, record));
            else
                Group(reference, record);
        }

        if (skippedTickers.Count > 0)
        {
            _logger.LogWarning(
                "FTD {File}: skipped {Records} records of {Count} ticker(s) with no single native US listing: {Tickers}",
                fileName,
                skippedRecords,
                skippedTickers.Count,
                string.Join(", ", skippedTickers.Order(StringComparer.Ordinal))
            );
            // Before the other rows: once they are stored, no import reads this file again.
            await RememberSkippedTickers(scope, skippedTickers, fileName, cancellationToken);
        }

        if (reused.Count > 0)
            foreach (
                var (listing, record) in await new CompanySymbolFails(
                    scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>(),
                    scope.ServiceProvider.GetRequiredService<EquityIssuerRepository>()
                ).File(reused, cancellationToken)
            )
                Group(listing, record);

        return await BatchPersister.Persist(grouped.Values, InsertBatchSize, FlushBatch);
    }

    private static async Task<Dictionary<ListedSecurityKey, Guid>> SingleUsListings(
        IServiceScope scope,
        IEnumerable<ListedSecurityKey> tickers,
        CancellationToken cancellationToken
    )
    {
        var listingRepository = scope.ServiceProvider.GetRequiredService<EquityListingRepository>();
        var issuerIds = tickers.Select(key => key.CommonStockId).Distinct().ToList();
        var candidates = await listingRepository
            .GetAll()
            .Where(listing =>
                listing.MarketCountryCode == "US"
                && issuerIds.Contains(listing.Security.EquityIssuerId)
            )
            .Select(listing => new
            {
                listing.Id,
                listing.Security.EquityIssuerId,
                listing.Ticker,
            })
            .ToListAsync(cancellationToken);
        return candidates
            .GroupBy(listing => new ListedSecurityKey(listing.EquityIssuerId, listing.Ticker))
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Id);
    }

    // One row per skipped ticker, holding the oldest file to read again. The fund pass lowers the same
    // rows, so neither may write over an earlier file of the other's.
    private static Task RememberSkippedTickers(
        IServiceScope scope,
        IReadOnlyCollection<string> tickers,
        string fileName,
        CancellationToken cancellationToken
    )
    {
        var file = FrontierOf(fileName);
        return scope
            .ServiceProvider.GetRequiredService<BackfillStateRepository>()
            .LowerFloors(
                tickers.ToDictionary(ticker => SkippedTickerPrefix + ticker, _ => file),
                cancellationToken
            );
    }

    /// <summary>
    /// Sends the archive replay back to the oldest file that skipped a ticker the directory now lists
    /// once. The live import starts after the newest stored date, so it never returns to that file.
    /// </summary>
    private async Task RewindToSkippedFiles(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<BackfillStateRepository>();
        var skipped = await stateRepo
            .GetAll()
            .AsNoTracking()
            .Where(state => state.Name.StartsWith(SkippedTickerPrefix))
            .ToListAsync(cancellationToken);
        if (skipped.Count == 0)
            return;

        var (tickerMap, _) = await BuildListedTickerMap(cancellationToken);
        var listings = await SingleUsListings(scope, tickerMap.Values, cancellationToken);
        var listedOnce = skipped
            .Where(state =>
                tickerMap.TryGetValue(state.Name[SkippedTickerPrefix.Length..], out var listing)
                && listings.ContainsKey(listing)
            )
            .ToList();
        if (listedOnce.Count == 0)
            return;

        // A row lowered while the tickers were looked up is left for the next cycle.
        await using var transaction = await stateRepo.BeginTransaction(cancellationToken);
        var taken = (await stateRepo.TakeUnchanged(listedOnce, cancellationToken)).ToHashSet();
        if (taken.Count == 0)
            return;
        // The first file to read again. A row that names no file of the archive says nothing about how
        // far back to go, so the whole archive is read.
        var files = GetFileNames(OldestAvailableDate);
        var first = listedOnce
            .Where(state => taken.Contains(state.Name))
            .Min(state => state.Floor == null ? -1 : files.IndexOf(FileNameOf(state.Floor.Value)));
        await stateRepo.Restart(
            ListedRecordSweepCursorName,
            first <= 0 ? null : FrontierOf(files[first - 1]),
            cancellationToken
        );
        await transaction.CommitAsync(cancellationToken);
        _logger.LogInformation(
            "Listed-record FTD sweep: {Count} skipped ticker(s) now have one US listing; reading the archive again from {File}",
            taken.Count,
            files[Math.Max(first, 0)]
        );
    }

    private async Task FlushBatch(List<FailToDeliver> items)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var listingIds = items.Select(row => row.EquityListingId).Distinct().ToList();
        var existingIds = await dbContext
            .Set<EquityListing>()
            .Where(row => listingIds.Contains(row.Id))
            .Select(row => row.Id)
            .ToListAsync();
        var existing = existingIds.ToHashSet();
        var safeItems = items.Where(row => existing.Contains(row.EquityListingId)).ToList();
        var skipped = items.Count - safeItems.Count;
        if (skipped > 0)
            _logger.LogWarning(
                "FTD batch: skipping {Count} rows whose listing was removed before flush",
                skipped
            );
        if (safeItems.Count == 0)
        {
            return;
        }

        var upsert = dbContext
            .Set<FailToDeliver>()
            .UpsertRange(safeItems)
            .On(f => new { f.EquityListingId, f.SettlementDate })
            .WhenMatched(
                (existing, incoming) =>
                    new FailToDeliver { Quantity = incoming.Quantity, Price = incoming.Price }
            );
        // Reopened files meet rows stored under a listing's former symbol: another security's figures
        // must not end up under that name. A file is read again for every ticker in it, whichever of the
        // two settings asked for it.
        if (
            _workerOptions.ReconcileReusedFundSymbols
            || _workerOptions.ReconcileReusedCompanySymbols
        )
            upsert = upsert.UpdateIf(
                (existing, incoming) => existing.ListedTicker == incoming.ListedTicker
            );
        await upsert.RunAsync();
    }

    private async Task<Dictionary<string, Guid>> BuildTickerMap(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var tickerMapService = scope.ServiceProvider.GetRequiredService<TickerMapService>();
        return await tickerMapService.Build(_workerOptions.TickersToSync, cancellationToken);
    }

    // Secondary lines (a second share class, a preferred) match their exact symbol only: a
    // separator-stripped preferred spelling can be another company's symbol in the same file.
    private async Task<(
        Dictionary<string, ListedSecurityKey> Map,
        HashSet<string> ExactOnly
    )> BuildListedTickerMap(CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var tickerMapService = scope.ServiceProvider.GetRequiredService<TickerMapService>();
        var map = await tickerMapService.BuildListed(
            _workerOptions.TickersToSync,
            cancellationToken
        );
        var secondary = await tickerMapService.BuildSecondaryNativeListed(
            map.Keys,
            _workerOptions.TickersToSync,
            cancellationToken
        );
        foreach (var (ticker, listing) in secondary)
            map.TryAdd(ticker, new ListedSecurityKey(listing.EquityIssuerId, listing.ListedTicker));
        return (map, secondary.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    private async Task<List<FtdRecord>> DownloadAndParse(
        string fileName,
        CancellationToken cancellationToken
    )
    {
        var url = $"{BaseUrl}/{fileName}";
        await using var zipStream = await _secEdgarClient.DownloadStream(url);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

        var entry = archive.Entries.FirstOrDefault();
        if (entry == null)
        {
            _logger.LogError(
                "Empty zip archive for FTD file {File} — SEC format may have changed",
                fileName
            );
            await _errorReporter.Report(
                ErrorSource.FtdScraper,
                "FtdImport.EmptyArchive",
                $"Zip archive for {fileName} contains no entries — SEC format may have changed",
                null,
                $"file: {fileName}"
            );
            throw new InvalidDataException($"FTD archive {fileName} contains no entries.");
        }

        await using var entryStream = entry.Open();
        using var reader = new StreamReader(entryStream);

        var records = new List<FtdRecord>();

        // Skip header line
        await reader.ReadLineAsync(cancellationToken);

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            var record = ParseLine(line);
            if (record != null)
                records.Add(record);
        }

        if (records.Count == 0)
        {
            throw new InvalidDataException($"FTD archive {fileName} contains no valid rows.");
        }

        return records;
    }

    // Fields: SETTLEMENT DATE|CUSIP|SYMBOL|QUANTITY (FAILS)|DESCRIPTION|PRICE
    private static FtdRecord ParseLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return null;

        var parts = line.Split('|');
        if (parts.Length < 6)
            return null;

        if (
            !DateOnly.TryParseExact(
                parts[0],
                "yyyyMMdd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date
            )
        )
        {
            return null;
        }

        if (!long.TryParse(parts[3], out var quantity))
            return null;

        if (!decimal.TryParse(parts[5], CultureInfo.InvariantCulture, out var price))
            return null;

        return new FtdRecord
        {
            SettlementDate = date,
            Cusip = parts[1].Trim(),
            Symbol = parts[2].Trim(),
            Quantity = quantity,
            Price = price,
        };
    }

    private static readonly DateOnly OldestAvailableDate = FailsArchive.OldestFileDate;

    /// <summary>
    /// Replays the prior calendar month so late identity corrections can be applied from
    /// recent FTD evidence without turning the live import into an unbounded backfill.
    /// </summary>
    internal static DateOnly ApplyLiveRecheckWindow(
        DateOnly syncStartDate,
        DateOnly minimumStartDate
    )
    {
        var syncMonth = new DateOnly(syncStartDate.Year, syncStartDate.Month, 1);
        var configuredMinimumMonth = new DateOnly(minimumStartDate.Year, minimumStartDate.Month, 1);
        var minimumMonth =
            configuredMinimumMonth < OldestAvailableDate
                ? OldestAvailableDate
                : configuredMinimumMonth;

        if (syncMonth <= minimumMonth)
            return minimumMonth;

        var recheckStart = syncMonth.AddMonths(-LiveRecheckMonths);
        return recheckStart < minimumMonth ? minimumMonth : recheckStart;
    }

    internal static List<string> GetFileNames(DateOnly startDate) =>
        FailsArchive.GetFileNames(startDate);

    private static List<string> GetFileNames(DateOnly startDate, DateOnly asOf) =>
        FailsArchive.GetFileNames(startDate, asOf);

    /// <summary>
    /// Returns only archive months that were already outside the SEC's 45-day publication
    /// window when a historical sweep started. Freezing this ceiling prevents a moving,
    /// unpublished current-month file from pinning a newest-first sweep forever.
    /// </summary>
    internal static List<string> GetStableHistoricalFileNames(DateOnly startDate, DateOnly asOf)
    {
        var firstUnstableMonth = new DateOnly(asOf.Year, asOf.Month, 1).AddMonths(-2);
        var lastStableMonth = firstUnstableMonth.AddMonths(-1);
        return GetFileNames(startDate)
            .Where(fileName =>
            {
                var frontier = FrontierOf(fileName);
                return new DateOnly(frontier.Year, frontier.Month, 1) <= lastStableMonth;
            })
            .ToList();
    }

    internal static bool IsRecentFtdFile(string fileName) => FailsArchive.IsRecentFile(fileName);
}
