using System.Data;
using System.Net;
using Equibles.Core.Configuration;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.Data.Models;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Repositories;
using Equibles.Worker;
using Equibles.Worker.Steps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Equibles.Holdings.HostedService;

public class HoldingsScraperWorker : BaseScraperWorker
{
    private const int MaxRetries = 3;

    // Per-attempt backoff before retrying a transient data-set failure.
    // Exposed as a protected virtual seam so tests can collapse the waits
    // without changing production behaviour (the defaults are unchanged).
    protected virtual TimeSpan[] RetryDelays =>
        [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    // Politeness cooldown after a data set fails within a cycle. Exposed as a
    // protected virtual seam so tests can collapse it without changing
    // production behaviour (the default is unchanged).
    protected virtual TimeSpan FailedDataSetCooldown => TimeSpan.FromMinutes(5);

    // A bulk replay otherwise runs accession transactions back-to-back for hours. Clamp the
    // operator value so a typo cannot turn the daily import into an unbounded sleep.
    protected virtual TimeSpan BulkBatchPause =>
        TimeSpan.FromMilliseconds(
            Math.Clamp(_workerOptions.HoldingsBulkBatchPauseMilliseconds, 0, 1_000)
        );

    private readonly WorkerOptions _workerOptions;
    private readonly IConfiguration _configuration;
    private readonly HoldingsRescanSignal _rescanSignal;

    protected override string WorkerName => "Holdings scraper";
    protected override TimeSpan SleepInterval => TimeSpan.FromHours(24);
    protected override ErrorSource ErrorSource => ErrorSource.HoldingsScraper;

    // Staggered so the SEC scrapers don't drain the shared EDGAR request budget at
    // deploy time before the time-sensitive 13F real-time sweep (delay 0) runs.
    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(4);

    public HoldingsScraperWorker(
        ILogger<HoldingsScraperWorker> logger,
        IServiceScopeFactory scopeFactory,
        ErrorReporter errorReporter,
        IOptions<WorkerOptions> workerOptions,
        IConfiguration configuration,
        HoldingsRescanSignal rescanSignal
    )
        : base(logger, scopeFactory, errorReporter)
    {
        _workerOptions = workerOptions.Value;
        _configuration = configuration;
        _rescanSignal = rescanSignal;
    }

    // When a source coverage audit skipped as current falls due; the next wait never passes it.
    internal DateTime? CoverageAuditDueAt { get; set; }

    // A restart that skips the audit would otherwise push it a full SleepInterval past its due time.
    internal static TimeSpan UntilCoverageAuditDue(TimeSpan interval, DateTime? dueAt, DateTime now)
    {
        if (dueAt is not { } due || due - now >= interval)
            return interval;
        return due > now ? due - now : TimeSpan.Zero;
    }

    // GH-852: wake immediately when StockCusipChangedConsumer requests a
    // rescan, instead of waiting up to the 24h SleepInterval. If the plain
    // delay wins, cancel the pending wait so it doesn't swallow a later signal.
    protected override async Task WaitForNextCycle(
        TimeSpan interval,
        CancellationToken stoppingToken
    )
    {
        var untilAudit = UntilCoverageAuditDue(interval, CoverageAuditDueAt, DateTime.UtcNow);
        if (untilAudit < interval)
        {
            Logger.LogInformation(
                "Holdings scraper waking in {Interval} for the due source coverage audit",
                untilAudit
            );
            interval = untilAudit;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var wake = _rescanSignal.WaitAsync(cts.Token);
        var delay = Task.Delay(interval, stoppingToken);

        var completed = await Task.WhenAny(wake, delay);
        if (completed == wake && !stoppingToken.IsCancellationRequested)
        {
            Logger.LogInformation("Holdings scraper woken early by a CUSIP-change rescan request");
        }
        else
        {
            cts.Cancel();
        }

        try
        {
            await wake;
        }
        catch (OperationCanceledException)
        {
            // Either the delay won (we cancelled the pending wait) or shutdown.
        }
    }

    protected override bool ValidateConfiguration() =>
        ValidateSecContactEmail(_configuration, "Holdings Scraper", treatWhitespaceAsAbsent: true);

    protected override async Task DoWork(CancellationToken stoppingToken)
    {
        CoverageAuditDueAt = null;
        var startDate = _workerOptions.MinSyncDate ?? new DateTime(2020, 1, 1);
        var round = await RunSteps(
            BuildSteps(
                HoldingsDataSetClient.GetDataSetFileNames(startDate),
                DateOnly.FromDateTime(startDate)
            ),
            stoppingToken
        );

        // The process that ran the audit held its due time in memory.
        if (
            round.End != WorkerStepRoundEnd.TakenOver
            && !round.Ran.Contains(HoldingsStepNames.CoverageAudit)
        )
            CoverageAuditDueAt = await ReadCoverageAuditDueAt(stoppingToken);
    }

    // The declared order is the order of every round. Requires names only a step whose finished
    // output is read; a pass over whatever is stored row by row needs the order alone.
    internal IReadOnlyList<WorkerStep> BuildSteps(List<string> fileNames, DateOnly minReportDate) =>
        [
            new(HoldingsStepNames.CusipRescanMarker, ApplyPendingCusipRescan),
            // Before label convergence and the walk, so both find a fund's positions under the
            // issuer that lists it today. Neither requires it: without it they still work under
            // the earlier issuer.
            new(HoldingsStepNames.ListedCusipTransfer, TransferListedCusips),
            // After the transfer: a number of another issuer's fund moves there with its positions,
            // and only what belongs to no tracked issuer is withdrawn. It reads each number's owner
            // again under the locks, so it leaves alone what a transfer that gave up did not move.
            new(HoldingsStepNames.ReusedSymbolClaims, WithdrawReusedSymbolClaims),
            // Before the walk, so a replay finds each stored position under its current label.
            new(HoldingsStepNames.LabelConvergence, ConvergeHoldingLabels),
            // A profile or link rule change must not wait for the walk, which a parser replay
            // stretches to days; the stored records are enough to rebuild a set derived by an older
            // rule. Profiles first, since the links read them.
            new(HoldingsStepNames.StaleHolderProfiles, RefreshStaleHolderProfiles),
            new(HoldingsStepNames.StaleHolderLinks, RefreshStaleHolderLinks)
            {
                Requires = [HoldingsStepNames.StaleHolderProfiles],
            },
            new(
                HoldingsStepNames.DataSets,
                (run, token) => WalkDataSets(run, fileNames, minReportDate, token)
            )
            {
                Requires = [HoldingsStepNames.CusipRescanMarker],
            },
            // Scans the retained archives only after the bulk walk; recovery replays each affected
            // manager's full later filing tail so amendments keep their ordering.
            new(HoldingsStepNames.CusipRescan, token => ScanCusipRescans(minReportDate, token))
            {
                Requires = [HoldingsStepNames.DataSets],
            },
            // Bulk files contain older captures than the live filings already in the store. Their
            // later tail is reapplied only after the entire oldest-first bulk pass has finished.
            new(HoldingsStepNames.RealtimeReplay, ApplyPendingRealtimeReplay)
            {
                Requires = [HoldingsStepNames.DataSets],
            },
            new(HoldingsStepNames.HolderIdentity, BackfillHolderIdentity),
            new(HoldingsStepNames.HolderFilerProfiles, RefreshHolderFilerProfiles),
            // Replaces the whole set from the holders, their identity numbers and their SIC codes.
            new(HoldingsStepNames.HolderProfiles, RefreshHolderProfiles)
            {
                Requires =
                [
                    HoldingsStepNames.DataSets,
                    HoldingsStepNames.HolderIdentity,
                    HoldingsStepNames.HolderFilerProfiles,
                ],
            },
            new(HoldingsStepNames.Form13FNotices, token => SyncForm13FNotices(fileNames, token)),
            new(HoldingsStepNames.Form13FSubmissions, SyncForm13FSubmissions),
            // The newest data set the notice sync read bounds the days left to fill.
            new(HoldingsStepNames.ConfidentialGap, FillConfidentialFilingGap)
            {
                Requires = [HoldingsStepNames.Form13FNotices],
            },
            // The notices name the managers that report for a filer that stopped, some of them only
            // by the CRD number the identity backfill stores.
            new(HoldingsStepNames.HolderSuccessions, RefreshHolderSuccessions)
            {
                Requires =
                [
                    HoldingsStepNames.DataSets,
                    HoldingsStepNames.HolderIdentity,
                    HoldingsStepNames.Form13FNotices,
                ],
            },
            // A parent link must never repeat a succession.
            new(HoldingsStepNames.HolderLinks, RefreshHolderLinks)
            {
                Requires = [HoldingsStepNames.HolderProfiles, HoldingsStepNames.HolderSuccessions],
            },
            // Position coverage does not depend on valuation. Check it before maintenance can
            // spend the round repricing a large backlog.
            new(HoldingsStepNames.CoverageAudit, token => AuditCoverage(minReportDate, token))
            {
                Requires = [HoldingsStepNames.RealtimeReplay],
            },
            // Rebase stored positions a filer stated on a straddled split's later basis. Resets
            // them for repricing, so it runs before the passes that republish pending rows.
            new(HoldingsStepNames.SplitBasisRepair, RepairSplitBasisHoldings),
            // Revise mis-published filed values, heal abandoned zero-value rows (publish the filed
            // figure) and reset implausible derivations for honest repricing. Bounded per round;
            // self-terminating once the backlog drains.
            new(HoldingsStepNames.FiledValueRepair, RepairAbandonedValues)
            {
                PlaceOutlivesRound = true,
            },
            // Recalculate holdings that were imported without a stored price available. It requires
            // neither repair: a row one of them reset before it gave up would serve $0 until the
            // next round.
            new(HoldingsStepNames.ValueRecalculation, RecalculatePendingValues),
            // Withdraw the derived value from stored positions bigger than their issuer.
            new(HoldingsStepNames.ImpossiblePositions, RepairImpossiblePositions),
            // Remove off-quarter 13F rollups left with no holdings.
            new(HoldingsStepNames.FilingRollupTypes, BackfillFilingRollupTypes),
        ];

    /// <summary>
    /// Imports the data sets still missing, oldest first, then tries the failed ones once more. An
    /// imported data set is marked in its own ledger; the place adds the names asked this round
    /// without a mark, so a restart does not ask for them again.
    /// </summary>
    private async Task WalkDataSets(
        WorkerStepRun run,
        List<string> fileNames,
        DateOnly minReportDate,
        CancellationToken stoppingToken
    )
    {
        await BackfillProcessedDataSets(fileNames, stoppingToken);

        Logger.LogInformation(
            "Processing {Count} quarterly data sets from {Start:yyyy-MM-dd}",
            fileNames.Count,
            minReportDate
        );

        var place = DataSetWalkPlace.Resume(
            run.Place,
            await ReadImportMarkers(stoppingToken),
            Holdings.Data.Models.ProcessedDataSet.CurrentParserVersion
        );
        while (true)
        {
            stoppingToken.ThrowIfCancellationRequested();

            var fileName = await FirstUnprocessed(fileNames.Where(n => !place.Asked.Contains(n)));
            var isRetry = fileName == null;
            // A retry whose mark was stored before a stop is not due again.
            fileName ??= await FirstUnprocessed(place.Failed);
            if (fileName == null)
                return;

            var imported = isRetry
                ? await RetryFailedDataSet(fileName, minReportDate, stoppingToken)
                : await TryProcessDataSet(fileName, minReportDate, stoppingToken);

            var markers = await ReadImportMarkers(stoppingToken);
            if (!place.Markers.IsSubsetOf(markers))
            {
                // Another process applied a CUSIP rescan: every data set is due under the new
                // mapping, those asked before it included.
                Logger.LogInformation("Import markers were cleared; the walk starts over");
                place = DataSetWalkPlace.Resume(null, markers, place.ParserVersion);
            }
            else
            {
                place.Markers = markers;
                place.Asked.Add(fileName);
                if (isRetry)
                    place.Failed.Remove(fileName);
                else if (!imported)
                    place.Failed.Add(fileName);
            }
            await run.SavePlace(place.Write());
            if (!imported)
                await Task.Delay(FailedDataSetCooldown, stoppingToken);
        }
    }

    private async Task<string> FirstUnprocessed(IEnumerable<string> fileNames)
    {
        foreach (var fileName in fileNames)
            if (!await IsAlreadyProcessed(fileName))
                return fileName;
        return null;
    }

    private async Task<HashSet<Guid>> ReadImportMarkers(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var rows = await scope
            .ServiceProvider.GetRequiredService<ProcessedDataSetRepository>()
            .GetAll()
            .Select(row => new { row.Id, row.FileName })
            .ToListAsync(cancellationToken);
        return rows.Where(row =>
                Holdings13FRealtimeWorker.ParseDataSetEndDate(row.FileName) != null
            )
            .Select(row => row.Id)
            .ToHashSet();
    }

    /// <summary>
    /// Applies the replay a closed <see cref="HoldingsReplayBatch"/> asked for, and none while a
    /// batch is open, since its later conversions would miss the walk:
    /// clears the quarterly <see cref="Holdings.Data.Models.ProcessedDataSet"/> ledger (keeping the
    /// backfill guard so an empty table is not re-seeded as processed) and the open
    /// filing season's realtime <see cref="ProcessedFiling"/> rows. Runs at cycle
    /// START so a mid-walk CUSIP discovery never restarts the in-flight walk — the
    /// starvation that kept the newest quarters from healing
    /// (EquiblesCommercial#7163).
    ///
    /// The realtime clear is season-scoped: the bulk walk can only restate filings
    /// a PUBLISHED quarterly data set covers, and the open season's submissions
    /// exist only behind the realtime per-accession ledger — without this they
    /// keep their pre-discovery holes until the season's data set publishes months
    /// later. The realtime sweep re-imports the cleared accessions chronologically
    /// (originals before amendments) and the import upserts, so re-processing is
    /// idempotent. Any accession processed since the latest completed quarter end
    /// is in scope; amendments are always processed after their originals, so a
    /// cleared original's amendment is always cleared with it.
    /// </summary>
    // Internal for the integration pins on the sentinel/guard/season semantics.
    internal async Task ApplyPendingCusipRescan(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var dataSets = scope.ServiceProvider.GetRequiredService<ProcessedDataSetRepository>();
        var batches = scope.ServiceProvider.GetRequiredService<HoldingsReplayBatchRepository>();
        await ReportExpiredReplayBatches(batches, cancellationToken);

        await using var transaction = await dataSets.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var rows = await dataSets.GetAll().ToListAsync(cancellationToken);
        var pending = rows.FirstOrDefault(r =>
            r.FileName == Holdings.Data.Models.ProcessedDataSet.RescanPendingFileName
        );
        if (pending == null)
            return;
        if (await batches.GetOpen(DateTime.UtcNow).AnyAsync(cancellationToken))
            return;

        var realRows = rows.Where(r =>
                r.FileName != Holdings.Data.Models.ProcessedDataSet.BackfillGuardFileName
                && r.FileName != Holdings.Data.Models.ProcessedDataSet.RescanPendingFileName
                && r.FileName != Holdings.Data.Models.ProcessedDataSet.RescanCatchUpFileName
                && !Holdings.Data.Models.ProcessedDataSet.RealtimeReplayMarkers.Contains(r.FileName)
            )
            .ToList();

        var seasonStartDate = Holdings13FRealtimeWorker.LatestQuarterEnd(
            DateOnly.FromDateTime(DateTime.UtcNow)
        );
        var latestBulkEnd = realRows
            .Select(r => Holdings13FRealtimeWorker.ParseDataSetEndDate(r.FileName))
            .Where(d => d.HasValue)
            .Max();
        // A still-unpublished archive can straddle a calendar-quarter rollover.
        var replayFrom =
            latestBulkEnd.HasValue && latestBulkEnd.Value < seasonStartDate
                ? latestBulkEnd.Value.AddDays(1)
                : seasonStartDate;
        var states = scope.ServiceProvider.GetRequiredService<RealtimeSweepStateRepository>();
        await states.Rewind(
            Holdings13FRealtimeWorker.WorkerStateName,
            replayFrom,
            cancellationToken
        );

        dataSets.Delete(pending);
        foreach (var row in realRows)
            dataSets.Delete(row);
        // A resume checkpoint would keep the accessions it names under the old mapping.
        await dataSets.ClearAllCommittedAccessions(cancellationToken);
        if (
            rows.All(r => r.FileName != Holdings.Data.Models.ProcessedDataSet.BackfillGuardFileName)
        )
        {
            dataSets.Add(
                new Holdings.Data.Models.ProcessedDataSet
                {
                    FileName = Holdings.Data.Models.ProcessedDataSet.BackfillGuardFileName,
                }
            );
        }

        await dataSets.SaveChanges();

        var processedFilings =
            scope.ServiceProvider.GetRequiredService<ProcessedFilingRepository>();
        var seasonStart = replayFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var clearedFilings = await processedFilings
            .GetAll()
            .Where(f => f.CreationTime >= seasonStart)
            .ExecuteDeleteAsync(cancellationToken);
        await batches.StartReplay(DateTime.UtcNow, cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        Logger.LogInformation(
            "Applied queued CUSIP-identity rescan: cleared {DataSets} quarterly data set marker(s) and {Filings} open-season realtime accession(s)",
            realRows.Count,
            clearedFilings
        );
    }

    // The time limit alone releases what the batch held; this only says that it was not finished.
    private async Task ReportExpiredReplayBatches(
        HoldingsReplayBatchRepository batches,
        CancellationToken cancellationToken
    )
    {
        var overdue = await batches
            .GetOverdue(DateTime.UtcNow)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        foreach (var batch in overdue)
        {
            // The update decides who reports: two processes can find the same row.
            if (await batches.Expire(batch.Id, DateTime.UtcNow, cancellationToken) == 0)
                continue;
            var message =
                $"The batch \"{batch.Cause}\" was not closed by {batch.ExpiresAt:u}; "
                + "no replay follows, and the rescan requests it held are scanned one by one";
            Logger.LogError(
                "Holdings replay batch {BatchId} expired: {Message}",
                batch.Id,
                message
            );
            await ErrorReporter.Report(
                ErrorSource,
                "Holdings.ReplayBatchExpired",
                message,
                null,
                $"batch: {batch.Id}, started: {batch.StartedAt:u}, issuers: {batch.Issuers}, numbers: {batch.Numbers}"
            );
        }
    }

    internal async Task ApplyPendingRealtimeReplay(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var dataSets = scope.ServiceProvider.GetRequiredService<ProcessedDataSetRepository>();
        await using var transaction = await dataSets.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var rows = await dataSets.GetAll().ToListAsync(cancellationToken);
        var pending = rows.Where(r =>
                Holdings.Data.Models.ProcessedDataSet.RealtimeReplayMarkers.Contains(r.FileName)
            )
            .ToList();
        if (pending.Count == 0)
            return;

        var latestBulkEnd = rows.Where(r =>
                r.ParserVersion >= Holdings.Data.Models.ProcessedDataSet.CurrentParserVersion
            )
            .Select(r => Holdings13FRealtimeWorker.ParseDataSetEndDate(r.FileName))
            .Where(d => d.HasValue)
            .Max();
        var replayFrom =
            latestBulkEnd?.AddDays(1)
            ?? DateOnly.FromDateTime(_workerOptions.MinSyncDate ?? new DateTime(2020, 1, 1));
        var states = scope.ServiceProvider.GetRequiredService<RealtimeSweepStateRepository>();
        await states.Rewind(
            Holdings13FRealtimeWorker.WorkerStateName,
            replayFrom,
            cancellationToken
        );
        var filings = scope.ServiceProvider.GetRequiredService<ProcessedFilingRepository>();
        var since = replayFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        await filings
            .GetAll()
            .Where(f => f.CreationTime >= since)
            .ExecuteDeleteAsync(cancellationToken);
        foreach (var marker in pending)
            dataSets.Delete(marker);
        await dataSets.SaveChanges();
        // Only a bulk import owes this marker; a rescan's own says nothing about the walk.
        if (
            pending.Any(marker =>
                marker.FileName
                == Holdings.Data.Models.ProcessedDataSet.RealtimeReplayPendingFileName
            )
        )
            await scope
                .ServiceProvider.GetRequiredService<HoldingsReplayBatchRepository>()
                .EndReplay(DateTime.UtcNow, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        scope.ServiceProvider.GetRequiredService<HoldingsRealtimeReplaySignal>().RequestReplay();
        Logger.LogInformation(
            "Bulk replay finished; reopened realtime filings from {From:yyyy-MM-dd}",
            replayFrom
        );
    }

    private async Task WithdrawReusedSymbolClaims(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<ReusedSymbolClaimService>()
            .Reconcile(cancellationToken);
    }

    private async Task TransferListedCusips(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<ListedCusipTransferService>()
            .Transfer(cancellationToken);
    }

    private async Task ConvergeHoldingLabels(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HoldingLabelConvergenceService>()
            .Converge(cancellationToken);
    }

    private async Task BackfillFilingRollupTypes(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<FilingRollupTypeBackfillService>()
            .Backfill(cancellationToken);
    }

    private async Task RepairSplitBasisHoldings(
        WorkerStepRun run,
        CancellationToken cancellationToken
    )
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<SplitBasisHoldingRepairService>()
            .Repair(run, cancellationToken);
    }

    private async Task RepairImpossiblePositions(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<ImpossiblePositionRepairService>()
            .Repair(cancellationToken);
    }

    private async Task<bool> RetryFailedDataSet(
        string fileName,
        DateOnly minReportDate,
        CancellationToken stoppingToken
    )
    {
        Logger.LogWarning("Retrying failed data set at end of cycle: {FileName}", fileName);
        if (await TryProcessDataSet(fileName, minReportDate, stoppingToken))
            return true;
        Logger.LogError(
            "Data set {FileName} permanently failed after all retry attempts in this cycle",
            fileName
        );
        await ErrorReporter.Report(
            ErrorSource,
            "Holdings.ProcessDataSet",
            "Permanently failed after all retry attempts",
            null,
            $"file: {fileName}, permanently failed"
        );
        return false;
    }

    /// <summary>
    /// On first run (empty ProcessedDataSet table), seeds all file names except the latest
    /// so only the most recent period gets downloaded and checked.
    /// </summary>
    private async Task BackfillProcessedDataSets(
        List<string> fileNames,
        CancellationToken cancellationToken
    )
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<ProcessedDataSetRepository>();

        // The catch-up row says nothing of whether history was ever seeded or imported.
        if (
            await repo.GetAll()
                .AnyAsync(
                    row =>
                        row.FileName != Holdings.Data.Models.ProcessedDataSet.RescanCatchUpFileName,
                    cancellationToken
                )
        )
            return;
        if (fileNames.Count <= 1)
            return;

        // Seed all except the last file name (most recent period). Seeds are
        // deliberate skips, so stamp the current parser version — a fresh
        // install must not immediately re-import the history it just declined.
        var toSeed = fileNames.Take(fileNames.Count - 1);
        foreach (var fileName in toSeed)
        {
            repo.Add(
                new Holdings.Data.Models.ProcessedDataSet
                {
                    FileName = fileName,
                    ParserVersion = Holdings.Data.Models.ProcessedDataSet.CurrentParserVersion,
                }
            );
        }

        await repo.SaveChanges();
        Logger.LogInformation(
            "Backfilled {Count} historical data sets as already processed",
            fileNames.Count - 1
        );
    }

    // A data set only counts as processed when it was imported at (or above)
    // the current parser version. Bumping CurrentParserVersion therefore
    // re-enrolls every older data set on the next cycle — the self-heal path
    // for parser fixes that must re-apply to already-imported filings.
    private async Task<bool> IsAlreadyProcessed(string fileName)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<ProcessedDataSetRepository>();
        return await repo.GetByFileName(fileName)
            .AnyAsync(p =>
                p.ParserVersion >= Holdings.Data.Models.ProcessedDataSet.CurrentParserVersion
            );
    }

    // Upsert rather than insert: after a parser-version bump the row already
    // exists at the old version (FileName is unique), so a blind Add would
    // collide on the unique index and the data set would re-import every cycle.
    // The resume checkpoint goes after the mark; a failure between them leaves rows the next
    // import of this file discards.
    internal async Task MarkAsProcessed(
        string fileName,
        int submissionCount,
        CancellationToken cancellationToken
    )
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<ProcessedDataSetRepository>();

        var existing = await repo.GetByFileName(fileName).FirstOrDefaultAsync();
        if (existing == null)
        {
            repo.Add(
                new Holdings.Data.Models.ProcessedDataSet
                {
                    FileName = fileName,
                    SubmissionCount = submissionCount,
                    ParserVersion = Holdings.Data.Models.ProcessedDataSet.CurrentParserVersion,
                }
            );
        }
        else
        {
            existing.SubmissionCount = submissionCount;
            existing.ParserVersion = Holdings.Data.Models.ProcessedDataSet.CurrentParserVersion;
        }

        await repo.SaveChanges();
        await repo.ClearCommittedAccessions(fileName, cancellationToken);
    }

    private async Task RecalculatePendingValues(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HoldingsValueRecalculator>()
            .Recalculate(cancellationToken);
    }

    private async Task RepairAbandonedValues(WorkerStepRun run, CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HoldingValueFallbackRepairService>()
            .Repair(run, cancellationToken);
    }

    private async Task<bool> TryProcessDataSet(
        string fileName,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        for (var attempt = 1; attempt <= MaxRetries; attempt++)
        {
            try
            {
                if (attempt > 1)
                {
                    var delay = RetryDelays[Math.Min(attempt - 2, RetryDelays.Length - 1)];
                    Logger.LogInformation(
                        "Retry attempt {Attempt}/{MaxRetries} for {FileName} after {Delay}s",
                        attempt,
                        MaxRetries,
                        fileName,
                        delay.TotalSeconds
                    );
                    await Task.Delay(delay, cancellationToken);
                }

                Logger.LogInformation("Processing data set: {FileName}", fileName);

                await using var scope = ScopeFactory.CreateAsyncScope();
                var dataSetClient =
                    scope.ServiceProvider.GetRequiredService<HoldingsDataSetClient>();
                var importService =
                    scope.ServiceProvider.GetRequiredService<HoldingsImportService>();

                using var archive = await dataSetClient.DownloadDataSet(
                    fileName,
                    cancellationToken
                );
                // Persist intent before any amendment delete/upsert, even if the import fails
                // or the process stops before a completion marker can be written.
                var ledger = scope.ServiceProvider.GetRequiredService<ProcessedDataSetRepository>();
                await ledger.QueueRealtimeReplay(cancellationToken);
                // The rewrite also outdates the last source audit, whether or not the import completes.
                await ledger.ExpireCoverageAudit(cancellationToken);
                var result = await importService.ImportDataSet(
                    archive,
                    minReportDate,
                    BulkBatchPause,
                    fileName,
                    cancellationToken
                );

                if (result.ConflictedFilings.Count > 0)
                {
                    // The import skipped these rather than abandoning the whole data set. Nothing
                    // retries them, so raise them where an operator sees them: the stored rows
                    // behind each one need their identity corrected by hand.
                    Logger.LogError(
                        "Data set {FileName} skipped {Count} filing(s) with conflicting retained "
                            + "observation identities: {Accessions}",
                        fileName,
                        result.ConflictedFilings.Count,
                        string.Join(", ", result.ConflictedFilings)
                    );
                    await ErrorReporter.Report(
                        ErrorSource,
                        "Holdings.ObservationConflict",
                        $"Skipped {result.ConflictedFilings.Count} filing(s) whose positions cannot "
                            + "be told apart under their retained observation identities; the "
                            + "stored rows need their identity corrected",
                        null,
                        $"file: {fileName}, accessions: {string.Join(", ", result.ConflictedFilings)}"
                    );
                }

                if (result.IsComplete)
                {
                    try
                    {
                        await MarkAsProcessed(fileName, result.SubmissionCount, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError(
                            ex,
                            "Failed to mark data set {FileName} as processed (import was successful)",
                            fileName
                        );
                    }
                }
                else
                {
                    Logger.LogWarning(
                        "Data set {FileName} import incomplete (structural issue), will retry next cycle",
                        fileName
                    );
                }

                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                return true;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // The SEC publishes each quarterly data set well after the period closes,
                // so a 404 only means "not filed yet", not a failure. Don't burn retry
                // attempts or raise a permanent-failure alarm — leave it unprocessed so the
                // next cycle picks it up once the SEC publishes it.
                Logger.LogInformation(
                    "Data set {FileName} is not published by the SEC yet; will retry next cycle",
                    fileName
                );
                return true;
            }
            catch (HttpRequestException ex)
            {
                Logger.LogError(
                    ex,
                    "Failed to download data set {FileName} (attempt {Attempt}/{MaxRetries})",
                    fileName,
                    attempt,
                    MaxRetries
                );
            }
            catch (IOException ex)
            {
                Logger.LogError(
                    ex,
                    "IO error processing data set {FileName} (attempt {Attempt}/{MaxRetries})",
                    fileName,
                    attempt,
                    MaxRetries
                );
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogError(
                    ex,
                    "Non-transient error processing data set {FileName}, skipping",
                    fileName
                );
                await ErrorReporter.Report(
                    ErrorSource,
                    "Holdings.ProcessDataSet",
                    ex,
                    $"file: {fileName}"
                );
                return false;
            }
        }

        Logger.LogWarning(
            "Data set {FileName} failed all {MaxRetries} attempts — will retry at end of cycle",
            fileName,
            MaxRetries
        );
        return false;
    }

    // Bounded per cycle so the one-off cover-page reads never crowd out the realtime 13F sweep,
    // which shares the SEC rate limiter.
    internal const int HolderIdentityBackfillPerCycle = 2000;

    private async Task BackfillHolderIdentity(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HolderIdentityBackfillService>()
            .Run(HolderIdentityBackfillPerCycle, cancellationToken);
    }

    // Bounded per cycle because each data set is a full archive download.
    internal const int Form13FNoticeDataSetsPerCycle = 8;

    private async Task SyncForm13FNotices(
        IReadOnlyCollection<string> fileNames,
        CancellationToken cancellationToken
    )
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<Form13FNoticeSyncService>()
            .SyncMissing(fileNames, Form13FNoticeDataSetsPerCycle, cancellationToken);
    }

    private async Task ScanCusipRescans(DateOnly minReportDate, CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HoldingsCusipRescanService>()
            .Scan(minReportDate, cancellationToken);
    }

    private async Task AuditCoverage(DateOnly minReportDate, CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        CoverageAuditDueAt = await scope
            .ServiceProvider.GetRequiredService<HoldingsArchiveCoverageService>()
            .AuditLatest(minReportDate, cancellationToken);
    }

    private async Task<DateTime?> ReadCoverageAuditDueAt(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<HoldingsArchiveCoverageService>()
            .CurrentUntil(cancellationToken);
    }

    // The whole history is under 60 archives, so three cycles read it.
    internal const int Form13FSubmissionDataSetsPerCycle = 20;
    private static readonly TimeSpan Form13FSubmissionDataSetPause = TimeSpan.FromSeconds(10);

    private async Task SyncForm13FSubmissions(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<Form13FSubmissionSyncService>()
            .SyncMissing(
                Form13FSubmissionDataSetsPerCycle,
                Form13FSubmissionDataSetPause,
                cancellationToken
            );
    }

    internal const int ConfidentialFilingsPerCycle = 500;
    internal const string ConfidentialGapStateName = "Holdings13FConfidentialGap";

    /// <summary>
    /// Records the confidential-treatment reports of filings imported before such reports were
    /// recorded: the ones the recovery queue closed, then the ones the sweep imported, newest day
    /// first, down to the day after the newest data set read (a data set records its own). The
    /// cursor is the earliest day done, so the walk ends by itself.
    /// </summary>
    internal async Task FillConfidentialFilingGap(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        var ingestion = scope.ServiceProvider.GetRequiredService<Realtime13FIngestionService>();
        await ingestion.RecordClosedConfidentialFilings(
            ConfidentialFilingsPerCycle,
            cancellationToken
        );

        var dbContext = scope.ServiceProvider.GetRequiredService<EquiblesFinancialDbContext>();
        var readThrough = (
            await dbContext
                .Set<Form13FNoticeDataSet>()
                .AsNoTracking()
                .Where(dataSet =>
                    dataSet.ParserVersion >= Form13FNoticeDataSet.CurrentParserVersion
                )
                .Select(dataSet => dataSet.FileName)
                .ToListAsync(cancellationToken)
        )
            .Select(Holdings13FRealtimeWorker.ParseDataSetEndDate)
            .Max();
        // Until a data set is read there is no lower bound, and the walk would cover all history.
        if (readThrough == null)
            return;

        var states = scope.ServiceProvider.GetRequiredService<RealtimeSweepStateRepository>();
        var state = await states
            .GetByWorker(ConfidentialGapStateName)
            .AsNoTracking()
            .SingleOrDefaultAsync(cancellationToken);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        // The first cycle fixes the walk's newest day: a day held back until EDGAR publishes
        // its index is then still the walk's to read, not a later cycle's own "today".
        if (state == null)
            await states.Rewind(ConfidentialGapStateName, today.AddDays(1), cancellationToken);
        var day = (state?.SweptThrough ?? today.AddDays(1)).AddDays(-1);
        for (; day > readThrough; day = day.AddDays(-1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await ingestion.RecordConfidentialFilingsOf(day, cancellationToken))
                return;
            await states.Rewind(ConfidentialGapStateName, day, cancellationToken);
        }
    }

    internal const int HolderFilerProfilesPerCycle = 2000;

    private async Task RefreshHolderFilerProfiles(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HolderFilerProfileRefreshService>()
            .Run(HolderFilerProfilesPerCycle, cancellationToken);
    }

    private async Task RefreshHolderProfiles(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HolderProfileRefreshService>()
            .Run(DateOnly.FromDateTime(DateTime.UtcNow), cancellationToken);
    }

    private async Task RefreshHolderLinks(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HolderLinkRefreshService>()
            .Run(DateOnly.FromDateTime(DateTime.UtcNow), cancellationToken);
    }

    private async Task RefreshStaleHolderProfiles(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HolderProfileRefreshService>()
            .RunIfStale(DateOnly.FromDateTime(DateTime.UtcNow), cancellationToken);
    }

    private async Task RefreshStaleHolderLinks(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HolderLinkRefreshService>()
            .RunIfStale(DateOnly.FromDateTime(DateTime.UtcNow), cancellationToken);
    }

    private async Task RefreshHolderSuccessions(CancellationToken cancellationToken)
    {
        await using var scope = ScopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HolderSuccessionRefreshService>()
            .Run(DateOnly.FromDateTime(DateTime.UtcNow), cancellationToken);
    }
}
