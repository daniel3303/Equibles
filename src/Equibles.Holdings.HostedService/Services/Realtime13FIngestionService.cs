using System.Data;
using System.Text;
using System.Xml;
using Equibles.Core.AutoWiring;
using Equibles.Holdings.BusinessLogic;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.HostedService.Extensions;
using Equibles.Holdings.HostedService.Models;
using Equibles.Holdings.Repositories;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Near-real-time 13F-HR ingestion. Discovers freshly accepted 13F-HR /
/// 13F-HR/A submissions from EDGAR's daily index, parses their raw XML, and
/// feeds them through the existing bulk-dataset import pipeline so they
/// reconcile cleanly when the authoritative quarterly data set lands.
/// </summary>
[Service]
public class Realtime13FIngestionService
{
    private readonly ISecEdgarClient _edgarClient;
    private readonly Filing13FXmlParser _parser;
    private readonly Realtime13FArchiveBuilder _archiveBuilder;
    private readonly HoldingsImportService _importService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<Realtime13FIngestionService> _logger;

    public Realtime13FIngestionService(
        ISecEdgarClient edgarClient,
        Filing13FXmlParser parser,
        Realtime13FArchiveBuilder archiveBuilder,
        HoldingsImportService importService,
        IServiceScopeFactory scopeFactory,
        ILogger<Realtime13FIngestionService> logger
    )
    {
        _edgarClient = edgarClient;
        _parser = parser;
        _archiveBuilder = archiveBuilder;
        _importService = importService;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>
    /// Sweeps the last <paramref name="lookbackDays"/> days of EDGAR's daily
    /// index (inclusive of <paramref name="today"/>), ingesting every new
    /// 13F-HR submission whose report period is on/after
    /// <paramref name="minReportDate"/>. Returns the number of filings handed
    /// to the import pipeline.
    /// </summary>
    public async Task<RealtimeIngestionResult> IngestRecentFilings(
        DateOnly today,
        int lookbackDays,
        DateOnly minReportDate,
        CancellationToken cancellationToken,
        RealtimeSweepState sweepState = null,
        int maxFilings = int.MaxValue
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFilings, 1);
        var (entries, earliestFailedDate) = await DiscoverEntries(
            today,
            lookbackDays,
            cancellationToken
        );
        if (entries.Count == 0)
        {
            _logger.LogInformation("No 13F-HR submissions found in daily index window");
            return new RealtimeIngestionResult(0, earliestFailedDate);
        }

        var alreadyProcessed = await LoadProcessedAccessions(
            entries.Select(e => e.AccessionNumber),
            cancellationToken
        );

        await using var failureScope = _scopeFactory.CreateAsyncScope();
        var failures =
            failureScope.ServiceProvider.GetRequiredService<HoldingsImportFailureRepository>();
        var pendingRows = await failures
            .GetAll()
            .Where(row => row.ResolvedAt == null)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var recoveringManagers = pendingRows.Select(row => row.Cik.TrimStart('0')).ToHashSet();
        var retained = await LoadRetainedAccessions(
            entries
                .Where(e =>
                    recoveringManagers.Contains(e.Cik.TrimStart('0'))
                    && !alreadyProcessed.Contains(e.AccessionNumber)
                )
                .Select(e => e.AccessionNumber)
                .ToList(),
            cancellationToken
        );
        var retryFrom = new Dictionary<string, DateOnly>();

        // Sort chronologically so originals are always imported before their
        // amendments — HandleAmendments in the import pipeline deletes prior
        // holdings for the same holder+period before inserting the amendment.
        var sorted = entries
            .OrderBy(e => e.DateFiled)
            .ThenBy(e => e.AccessionNumber, StringComparer.Ordinal)
            .ToList();

        // Seeded with the discovery-phase failure; per-filing import failures
        // below pull it further back so the watermark re-covers them too.
        var earliestRetryDate = earliestFailedDate;

        var totalImported = 0;
        var holdingsMayHaveChanged = false;
        RealtimeIngestionResult SweepResult(DateOnly? retryDate, bool hasMore = false) =>
            new(totalImported, retryDate, hasMore)
            {
                HoldingsMayHaveChanged = holdingsMayHaveChanged,
            };

        var attempted = 0;
        foreach (var entry in sorted)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Recovery owns the complete ordered tail for these managers. Persist new
            // discoveries before advancing the sweep, including filings older than its floor.
            if (recoveringManagers.Contains(entry.Cik.TrimStart('0')))
            {
                if (!alreadyProcessed.Contains(entry.AccessionNumber))
                    await failures.EnqueueRecovery(
                        entry.AccessionNumber,
                        entry.Cik.TrimStart('0'),
                        entry.DateFiled,
                        cancellationToken,
                        reason: retained.Contains(entry.AccessionNumber)
                            ? HoldingsImportFailureReason.StoredReplay
                            : HoldingsImportFailureReason.PendingRecovery
                    );
                continue;
            }

            if (
                alreadyProcessed.Contains(entry.AccessionNumber)
                && !(
                    retryFrom.TryGetValue(entry.Cik.TrimStart('0'), out var retryDate)
                    && entry.DateFiled >= retryDate
                )
            )
            {
                _logger.LogDebug(
                    "Skipping already-processed filing {Accession}",
                    entry.AccessionNumber
                );
                continue;
            }

            // Persist progress only before the first unattempted date. The accession
            // ledger resumes a partly processed day without losing its amendments.
            if (attempted == maxFilings)
            {
                var resumeFrom =
                    earliestRetryDate.HasValue && earliestRetryDate.Value < entry.DateFiled
                        ? earliestRetryDate.Value
                        : entry.DateFiled;
                _logger.LogInformation(
                    "13F real-time ingestion yielded after {Count} attempts; resuming from {Date:yyyy-MM-dd}",
                    attempted,
                    resumeFrom
                );
                return SweepResult(resumeFrom, true);
            }

            attempted++;
            var attempt = await ImportEntry(entry, minReportDate, cancellationToken);
            holdingsMayHaveChanged |=
                !attempt.HoldingsUntouched && !attempt.ClosedWithoutRows.HasValue;
            var outcome = attempt.Outcome;
            if (outcome is EntryImportOutcome.Failed or EntryImportOutcome.Incomplete)
            {
                retryFrom[entry.Cik.TrimStart('0')] = entry.DateFiled;
            }
            if (outcome == EntryImportOutcome.Failed)
            {
                // Hold the watermark back to this day so the filing is re-swept
                // next cycle even after it ages out of the trailing window
                // (EquiblesCommercial#2850).
                if (earliestRetryDate == null || entry.DateFiled < earliestRetryDate)
                    earliestRetryDate = entry.DateFiled;
                continue;
            }
            if (outcome is not (EntryImportOutcome.Imported or EntryImportOutcome.Skipped))
                continue;

            // A source-confirmed out-of-range filing is complete too; otherwise it
            // consumes every bounded pass without ever moving the daily frontier.
            if (!await RecordProcessed([entry.AccessionNumber], cancellationToken, sweepState))
                return SweepResult(entry.DateFiled);
            if (outcome == EntryImportOutcome.Imported)
                totalImported++;
        }

        // Daily indexes can be incomplete even when every discovered filing imports.
        // Only complete company-tail recovery may resolve durable failure records.

        _logger.LogInformation(
            "13F real-time ingestion cycle complete: {Count} filings imported",
            totalImported
        );

        return SweepResult(earliestRetryDate);
    }

    /// <summary>
    /// Queues for recovery, without importing, every filing in the window that is neither processed
    /// nor stored. A rewound sweep reaches these days last, and importing a filing here would let
    /// the sweep re-apply an older one over it; recovery walks each manager's tail in order.
    /// Returns the earliest day whose index could not be read.
    /// </summary>
    public virtual async Task<DateOnly?> QueueUnseenFilings(
        DateOnly today,
        int lookbackDays,
        CancellationToken cancellationToken
    )
    {
        var (entries, earliestFailedDate) = await DiscoverEntries(
            today,
            lookbackDays,
            cancellationToken
        );
        var queued = await QueueUnstored(entries, cancellationToken);
        if (queued > 0)
            _logger.LogInformation(
                "13F discovery queued {Count} unstored filings ahead of the sweep",
                queued
            );
        return earliestFailedDate;
    }

    /// <summary>
    /// Queues for recovery the 13F filings EDGAR's latest-filings feed just listed, hours before
    /// the day's index exists. Returns how many were queued; a filing already processed, stored
    /// or queued is left alone.
    /// </summary>
    public virtual async Task<int> QueueFeedFilings(
        IReadOnlyCollection<EdgarRecentFilingEntry> feedEntries,
        CancellationToken cancellationToken
    )
    {
        var entries = feedEntries
            .Where(entry =>
                entry.FormType is "13F-HR" or "13F-HR/A"
                && !string.IsNullOrEmpty(entry.AccessionNumber)
                && !string.IsNullOrEmpty(entry.Cik)
            )
            .DistinctBy(entry => entry.AccessionNumber, StringComparer.OrdinalIgnoreCase)
            .Select(entry => new EdgarDailyIndexEntry
            {
                FormType = entry.FormType,
                CompanyName = entry.CompanyName,
                Cik = entry.Cik,
                AccessionNumber = entry.AccessionNumber,
                // The acceptance day in SEC's own offset. A filing accepted after 17:30 ET is
                // dated the next business day, so this is never later than its filing date.
                DateFiled = DateOnly.FromDateTime((entry.Updated ?? DateTimeOffset.UtcNow).Date),
            })
            .ToList();
        if (entries.Count == 0)
            return 0;
        var queued = await QueueUnstored(entries, cancellationToken);
        if (queued > 0)
            _logger.LogInformation(
                "13F live feed queued {Count} newly filed 13F filings for import",
                queued
            );
        return queued;
    }

    // Queues the entries that are neither processed, stored nor already queued; returns how many.
    private async Task<int> QueueUnstored(
        IReadOnlyCollection<EdgarDailyIndexEntry> entries,
        CancellationToken cancellationToken
    )
    {
        var processed = await LoadProcessedAccessions(
            entries.Select(e => e.AccessionNumber),
            cancellationToken
        );
        var unseen = entries.Where(e => !processed.Contains(e.AccessionNumber)).ToList();
        var retained = await LoadRetainedAccessions(
            unseen.Select(e => e.AccessionNumber).ToList(),
            cancellationToken
        );
        // A stored filing is the rewound sweep's to re-apply; only one never stored is owed now.
        unseen.RemoveAll(e => retained.Contains(e.AccessionNumber));
        if (unseen.Count == 0)
            return 0;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var failures = scope.ServiceProvider.GetRequiredService<HoldingsImportFailureRepository>();
        var queued = 0;
        foreach (var entry in unseen)
            queued += await failures.EnqueueRecovery(
                entry.AccessionNumber,
                entry.Cik.TrimStart('0'),
                // A filing EDGAR lists again on a later day is recovered from the day it was
                // filed: the manager's tail is read from this date on.
                entry.StatedFilingDate
                    ?? entry.DateFiled,
                cancellationToken
            );
        return queued;
    }

    /// <summary>
    /// Force-imports a specific set of filings discovered out of band — the
    /// reconciliation worker re-feeding 13F-HRs that EDGAR lists but our holdings
    /// are missing. Unlike <see cref="IngestRecentFilings"/> this does NOT consult
    /// the processed-accession set: a filing recorded "processed" yet holding no
    /// rows (e.g. one a cross-type amendment wiped) must stay re-importable. The
    /// shared import path is idempotent on its upsert key, so re-importing a
    /// filing whose rows are already present is a no-op. Returns the number of
    /// filings that imported with holdings.
    /// </summary>
    public virtual async Task<int> IngestSpecificFilings(
        IReadOnlyCollection<EdgarDailyIndexEntry> entries,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        // Originals before amendments — same ordering contract as the sweep.
        var sorted = entries
            .OrderBy(e => e.DateFiled)
            .ThenBy(e => e.AccessionNumber, StringComparer.Ordinal)
            .ToList();

        var imported = 0;
        foreach (var entry in sorted)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var outcome = (await ImportEntry(entry, minReportDate, cancellationToken)).Outcome;
            if (outcome != EntryImportOutcome.Imported)
                continue;

            await RecordProcessed([entry.AccessionNumber], cancellationToken);
            imported++;
        }

        // A caller may supply only a subset of the manager's filings. Recovery owns
        // resolution after verifying and importing the complete later filing tail.
        return imported;
    }

    /// <summary>
    /// Recovery's ordered pass over one manager's verified filing tail. Pending and never-processed
    /// filings always import; a processed filing is re-applied only when an earlier filing in the
    /// pass may have changed its quarter (or its immediate prior quarter arrived newly stored), so
    /// unrelated quarters stay untouched.
    /// </summary>
    public virtual async Task<RecoveryReplayResult> ReplayRecoveryTail(
        IReadOnlyCollection<EdgarDailyIndexEntry> entries,
        IReadOnlySet<string> pendingAccessions,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        // Originals before amendments — same ordering contract as the sweep.
        var sorted = entries
            .OrderBy(e => e.DateFiled)
            .ThenBy(e => e.AccessionNumber, StringComparer.Ordinal)
            .ToList();
        var accessions = sorted.Select(e => e.AccessionNumber).ToList();
        var processed = await LoadProcessedAccessions(accessions, cancellationToken);
        var (storedDatesByAccession, unstoredBeforeWalk) = await LoadRecoveryBookState(
            accessions,
            pendingAccessions,
            cancellationToken
        );
        return await WalkRecoveryTail(
            sorted,
            pendingAccessions,
            processed,
            entry => ImportEntry(entry, minReportDate, cancellationToken),
            recorded => RecordProcessed(recorded, cancellationToken),
            cancellationToken,
            storedDatesByAccession,
            unstoredBeforeWalk,
            toPersist => EnqueueReplayObligations(toPersist, cancellationToken),
            (entry, tail, token) => EarlierBookRowsCleared(entry, tail, token)
        );
    }

    private async Task EnqueueReplayObligations(
        IReadOnlyList<EdgarDailyIndexEntry> entries,
        CancellationToken cancellationToken
    )
    {
        if (entries.Count == 0)
            return;
        await using var scope = _scopeFactory.CreateAsyncScope();
        var failures = scope.ServiceProvider.GetRequiredService<HoldingsImportFailureRepository>();
        foreach (var entry in entries)
            await failures.EnqueueRecovery(
                entry.AccessionNumber,
                entry.Cik.TrimStart('0'),
                entry.DateFiled,
                cancellationToken,
                reason: HoldingsImportFailureReason.StoredReplay
            );
    }

    private async Task<(
        Dictionary<string, IReadOnlySet<DateOnly>> StoredDatesByAccession,
        HashSet<string> UnstoredBeforeWalk
    )> LoadRecoveryBookState(
        IReadOnlyCollection<string> accessions,
        IReadOnlySet<string> pendingAccessions,
        CancellationToken cancellationToken
    )
    {
        var storedDates = new Dictionary<string, HashSet<DateOnly>>(
            StringComparer.OrdinalIgnoreCase
        );
        var storedHoldings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (accessions.Count > 0)
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var holdings =
                scope.ServiceProvider.GetRequiredService<InstitutionalHoldingRepository>();
            var rows = await holdings.GetStored13FReportDates(accessions, cancellationToken);
            foreach (var row in rows)
            {
                if (!storedDates.TryGetValue(row.AccessionNumber, out var dates))
                {
                    dates = [];
                    storedDates[row.AccessionNumber] = dates;
                }
                if (row.ReportDate != default)
                    dates.Add(row.ReportDate);
                if (row.HasStoredHoldings)
                    storedHoldings.Add(row.AccessionNumber);
            }
        }
        var unstoredBeforeWalk = pendingAccessions
            .Where(accession => !storedHoldings.Contains(accession))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (
            storedDates.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlySet<DateOnly>)pair.Value,
                StringComparer.OrdinalIgnoreCase
            ),
            unstoredBeforeWalk
        );
    }

    internal static async Task<RecoveryReplayResult> WalkRecoveryTail(
        IReadOnlyList<EdgarDailyIndexEntry> sorted,
        IReadOnlySet<string> pendingAccessions,
        IReadOnlySet<string> processedAccessions,
        Func<EdgarDailyIndexEntry, Task<EntryImport>> import,
        Func<IReadOnlyCollection<string>, Task> recordProcessed,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, IReadOnlySet<DateOnly>> storedDatesByAccession = null,
        IReadOnlySet<string> unstoredBeforeWalk = null,
        Func<IReadOnlyList<EdgarDailyIndexEntry>, Task> enqueueReplay = null,
        Func<
            EdgarDailyIndexEntry,
            IReadOnlyList<EdgarDailyIndexEntry>,
            CancellationToken,
            Task<bool>
        > earlierBookCleared = null
    )
    {
        var candidateDates = new HashSet<DateOnly>[sorted.Count];
        for (var i = 0; i < sorted.Count; i++)
        {
            var dates = new HashSet<DateOnly>();
            if (sorted[i].ReportDate is { } entryDate && entryDate != default)
                dates.Add(entryDate);
            if (
                storedDatesByAccession != null
                && storedDatesByAccession.TryGetValue(
                    sorted[i].AccessionNumber,
                    out var storedForAccession
                )
            )
            {
                foreach (var storedDate in storedForAccession)
                {
                    if (storedDate != default)
                        dates.Add(storedDate);
                }
            }
            candidateDates[i] = dates;
        }

        var activePending = new HashSet<string>(
            pendingAccessions,
            StringComparer.OrdinalIgnoreCase
        );
        var enqueuedReplay = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var enqueuedAttemptedAt = new Dictionary<string, DateTime>(
            StringComparer.OrdinalIgnoreCase
        );

        async Task EnsureLaterReplaysPersisted(
            int afterIndex,
            IReadOnlySet<DateOnly> books,
            bool allLater
        )
        {
            if (enqueueReplay == null)
                return;
            if (!allLater && (books == null || books.Count == 0))
                return;
            List<EdgarDailyIndexEntry> toPersist = null;
            for (var j = afterIndex + 1; j < sorted.Count; j++)
            {
                var later = sorted[j];
                if (
                    activePending.Contains(later.AccessionNumber)
                    || !processedAccessions.Contains(later.AccessionNumber)
                )
                    continue;
                var laterDates = candidateDates[j];
                if (!allLater && laterDates.Count > 0 && !laterDates.Overlaps(books))
                    continue;
                toPersist ??= [];
                toPersist.Add(later);
            }
            if (toPersist == null)
                return;
            await enqueueReplay(toPersist);
            foreach (var persisted in toPersist)
            {
                activePending.Add(persisted.AccessionNumber);
                enqueuedReplay.Add(persisted.AccessionNumber);
            }
        }

        var dirtyBooks = new HashSet<DateOnly>();
        var replayingAll = false;
        var skipped = 0;
        var attempts =
            new List<(
                string Accession,
                bool Settled,
                bool Imported,
                HoldingsImportFailureReason? Closure,
                HashSet<DateOnly> Dates,
                bool ProvisionalUntracked,
                bool SourceVerifiedRestatement
            )>();
        for (var i = 0; i < sorted.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = sorted[i];
            var entryDates = candidateDates[i];
            var isOriginalPending = pendingAccessions.Contains(entry.AccessionNumber);
            var isActivePending = activePending.Contains(entry.AccessionNumber);
            var dirty = replayingAll || dirtyBooks.Count > 0;
            if (
                !isActivePending
                && processedAccessions.Contains(entry.AccessionNumber)
                && (
                    !dirty
                    || (!replayingAll && entryDates.Count > 0 && !entryDates.Overlaps(dirtyBooks))
                )
            )
            {
                skipped++;
                continue;
            }

            // Persist later processed obligations before an import can overwrite an already-applied
            // book or delete stale rows from a vacated period, closing the crash window on resume.
            if (!isOriginalPending && processedAccessions.Contains(entry.AccessionNumber))
            {
                var preBooks = new HashSet<DateOnly>(dirtyBooks);
                preBooks.UnionWith(entryDates);
                await EnsureLaterReplaysPersisted(
                    i,
                    preBooks,
                    allLater: replayingAll || entryDates.Count == 0
                );
            }
            else if (
                storedDatesByAccession != null
                && storedDatesByAccession.TryGetValue(entry.AccessionNumber, out var preStoredDates)
                && preStoredDates.Count > 0
            )
            {
                await EnsureLaterReplaysPersisted(i, preStoredDates, allLater: false);
            }

            if (enqueuedReplay.Contains(entry.AccessionNumber))
                enqueuedAttemptedAt[entry.AccessionNumber] = DateTime.UtcNow;

            var result = await import(entry);
            var settled =
                result.Outcome is EntryImportOutcome.Imported or EntryImportOutcome.Skipped;
            var imported = result.Outcome == EntryImportOutcome.Imported;
            var wasReplayingAll = replayingAll;
            var newlyDirtied = new HashSet<DateOnly>();
            if (!settled && !result.HoldingsUntouched)
            {
                // A failed or incomplete attempt that may have written can have reordered unknown
                // quarters; fail safe and replay every later filing.
                replayingAll = true;
            }
            else if (!result.HoldingsUntouched)
            {
                if (result.AffectedDates.Count == 0)
                {
                    replayingAll = true;
                }
                else
                {
                    foreach (var date in result.AffectedDates)
                    {
                        if (dirtyBooks.Add(date))
                            newlyDirtied.Add(date);
                    }

                    // A previously unstored, never-processed quarter that actually stored positions
                    // supplies the immediate next quarter's split-basis neighbour; skip already-
                    // processed replay rows (such as a StoredReplay whose rows were temporarily
                    // overwritten mid-walk) so resuming a replay never cascades further.
                    if (
                        result.StoredPositions
                        && isOriginalPending
                        && !processedAccessions.Contains(entry.AccessionNumber)
                        && unstoredBeforeWalk != null
                        && unstoredBeforeWalk.Contains(entry.AccessionNumber)
                    )
                    {
                        for (var next = i + 1; next < sorted.Count; next++)
                        {
                            foreach (var nextDate in candidateDates[next])
                            {
                                foreach (var affectedDate in result.AffectedDates)
                                {
                                    if (
                                        nextDate > affectedDate
                                        && nextDate.DayNumber - affectedDate.DayNumber
                                            <= SplitBasisShareCountRepairer.NeighbourWindowDays
                                    )
                                    {
                                        if (dirtyBooks.Add(nextDate))
                                            newlyDirtied.Add(nextDate);
                                    }
                                }
                            }
                        }
                    }
                }
            }

            if ((!wasReplayingAll && replayingAll) || newlyDirtied.Count > 0)
                await EnsureLaterReplaysPersisted(i, newlyDirtied, allLater: replayingAll);

            var attemptDates = new HashSet<DateOnly>(entryDates);
            foreach (var affectedDate in result.AffectedDates)
            {
                if (affectedDate != default)
                    attemptDates.Add(affectedDate);
            }
            attempts.Add(
                (
                    entry.AccessionNumber,
                    settled,
                    imported,
                    settled ? result.ClosedWithoutRows : null,
                    attemptDates,
                    result.ProvisionalUntracked,
                    result.SourceVerifiedRestatement
                )
            );
        }

        // A pending filing settles once it and every later attempt on its book(s) settled; a
        // failure with no known dates blocks every earlier pending filing as a fail-safe.
        // Untouched untracked intermediates stay provisional until a later verified restatement
        // and the rest of that book's tail succeed and the earlier rows are gone.
        var resolvable = new List<string>();
        var enqueuedResolvable = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        var closedWithoutRows = new Dictionary<string, HoldingsImportFailureReason>(
            StringComparer.OrdinalIgnoreCase
        );
        var failedBooks = new HashSet<DateOnly>();
        var laterFailedAll = false;
        var allSettled = true;
        var newlySettled = new List<string>();
        for (var index = attempts.Count - 1; index >= 0; index--)
        {
            var (accession, settled, imported, closure, attemptDates, provisional, _) = attempts[
                index
            ];
            if (!settled)
            {
                if (
                    provisional
                    && await CanSettleSupersededIntermediate(
                        index,
                        sorted,
                        attempts,
                        earlierBookCleared,
                        cancellationToken
                    )
                )
                {
                    settled = true;
                    imported = false;
                    closure = HoldingsImportFailureReason.SupersededByRestatement;
                    attempts[index] = (
                        accession,
                        settled,
                        imported,
                        closure,
                        attemptDates,
                        provisional,
                        attempts[index].SourceVerifiedRestatement
                    );
                    newlySettled.Add(accession);
                }
                else
                {
                    allSettled = false;
                    if (attemptDates.Count == 0)
                        laterFailedAll = true;
                    else
                        failedBooks.UnionWith(attemptDates);
                    continue;
                }
            }

            if (closure == HoldingsImportFailureReason.SupersededByRestatement)
                closedWithoutRows[accession] = closure.Value;

            var isOriginalPending = pendingAccessions.Contains(accession);
            var isWalkEnqueued = enqueuedReplay.Contains(accession);
            if (!isOriginalPending && !isWalkEnqueued)
                continue;

            var blocked =
                laterFailedAll
                || (
                    attemptDates.Count == 0
                        ? failedBooks.Count > 0
                        : attemptDates.Overlaps(failedBooks)
                );
            if (blocked)
                continue;

            if (isOriginalPending)
                resolvable.Add(accession);
            else if (enqueuedAttemptedAt.TryGetValue(accession, out var attemptedAt))
                enqueuedResolvable[accession] = attemptedAt;

            if (closure is { } reason)
                closedWithoutRows[accession] = reason;
        }
        resolvable.Reverse();

        // Mark only after the whole walk: a marker written before the replay behind it finished
        // would let an interrupted walk skip that filing and leave it over a later amendment.
        await recordProcessed(
            attempts
                .Where(attempt => attempt.Settled)
                .Select(attempt => attempt.Accession)
                .Concat(newlySettled)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
        );

        return new RecoveryReplayResult(
            attempts.Count,
            attempts.Count(attempt => attempt.Imported),
            skipped,
            resolvable,
            Complete: allSettled
        )
        {
            ClosedWithoutRows = closedWithoutRows,
            EnqueuedResolvable = enqueuedResolvable,
        };
    }

    // HoldingsUntouched: the attempt returned before any holdings write. ClosedWithoutRows names
    // the source proof when a settled attempt stored nothing, so the ledger never reads as an
    // import that wrote rows. AffectedDates lists every report period the attempt read or touched
    // (its period of report plus any vacated dates). StoredPositions is true only when holding rows
    // were actually written.
    internal readonly record struct EntryImport(
        EntryImportOutcome Outcome,
        bool HoldingsUntouched,
        HoldingsImportFailureReason? ClosedWithoutRows = null,
        IReadOnlyList<DateOnly> AffectedDates = null,
        bool StoredPositions = false,
        bool ProvisionalUntracked = false,
        bool SourceVerifiedRestatement = false
    )
    {
        public IReadOnlyList<DateOnly> AffectedDates { get; init; } = AffectedDates ?? [];
    }

    internal enum EntryImportOutcome
    {
        // Source confirms the filing is outside the configured history boundary.
        Skipped,

        // Imported but the service flagged it incomplete (retry-later, e.g. CUSIPs
        // not seeded). A durable record keeps it retryable outside the sweep window.
        Incomplete,

        // The import threw, or a non-amendment original imported "complete" yet
        // inserted zero holdings — treat as transient and retry.
        Failed,

        // Imported successfully with holdings (or a holdings-removing amendment).
        Imported,
    }

    /// <summary>
    /// Parses, validates and imports one daily-index entry through the shared
    /// bulk-dataset pipeline, free of the caller's bookkeeping (processed-set,
    /// watermark) so the sweep and the reconciliation re-feed share one path.
    /// </summary>
    private async Task<EntryImport> ImportEntry(
        EdgarDailyIndexEntry entry,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        var filing = await TryParseAndValidateEntry(entry, minReportDate, cancellationToken);
        if (filing == null)
        {
            await RecordFailure(
                entry,
                null,
                HoldingsImportFailureReason.UnreadableSource,
                cancellationToken
            );
            return new EntryImport(EntryImportOutcome.Failed, true);
        }
        if (filing.PeriodOfReport < minReportDate)
            return new EntryImport(
                EntryImportOutcome.Skipped,
                true,
                HoldingsImportFailureReason.OutsideHistoryWindow,
                [filing.PeriodOfReport]
            );
        var form = IsAmendmentForm(filing) ? "13F-HR/A" : "13F-HR";
        if (!HoldingsCorpusCoverage.IsCalendarQuarterEnd(filing.PeriodOfReport))
        {
            // Form 13F reports as of a calendar quarter end; storing any other period publishes a
            // phantom quarter on every stock the filer holds.
            _logger.LogWarning(
                "Refusing {Form} {Accession} (CIK {Cik}): period of report {Period} is not a calendar quarter end",
                form,
                entry.AccessionNumber,
                entry.Cik,
                filing.PeriodOfReport
            );
            await RecordFailure(
                entry,
                filing.PeriodOfReport,
                HoldingsImportFailureReason.OffQuarterReportPeriod,
                cancellationToken
            );
            return new EntryImport(
                EntryImportOutcome.Failed,
                true,
                AffectedDates: [filing.PeriodOfReport]
            );
        }

        _logger.LogInformation(
            "Importing {Form} {Accession} (CIK {Cik}, period {Period})",
            form,
            entry.AccessionNumber,
            entry.Cik,
            filing.PeriodOfReport
        );
        if (filing.ConfidentialOmitted)
            await RecordConfidentialFiling(entry, filing, cancellationToken);

        ImportResult importResult;
        try
        {
            using var archive = _archiveBuilder.Build([filing]);
            importResult = Filing13FZeroPositionEvidence.IsRestatement(filing)
                ? await _importService.ImportZeroRestatement(
                    filing,
                    minReportDate,
                    cancellationToken
                )
                : await _importService.ImportDataSet(archive, minReportDate, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A poisoned filing must cost only its own rows, never the sweep
            // (EquiblesCommercial#2510): skip it and leave it unrecorded so a
            // later cycle retries it.
            _logger.LogError(
                ex,
                "Failed to import {Form} {Accession} (CIK {Cik}); skipping filing",
                form,
                entry.AccessionNumber,
                entry.Cik
            );
            await RecordFailure(
                entry,
                filing.PeriodOfReport,
                HoldingsImportFailureReason.ImportFailed,
                cancellationToken
            );
            return new EntryImport(
                EntryImportOutcome.Failed,
                false,
                AffectedDates: [filing.PeriodOfReport]
            );
        }

        var affectedDates = CombineAffectedDates(filing.PeriodOfReport, importResult.VacatedDates);

        if (importResult.ConflictedFilings.Count > 0)
        {
            await RecordFailure(
                entry,
                filing.PeriodOfReport,
                HoldingsImportFailureReason.IdentityConflict,
                cancellationToken
            );
            return new EntryImport(EntryImportOutcome.Failed, false, AffectedDates: affectedDates);
        }
        if (!importResult.IsComplete)
        {
            if (
                importResult.NoTrackedStocks
                && IsSourceConfirmedZeroOriginal(filing)
                && !await HasUnsupersededBook(filing, entry, cancellationToken)
            )
            {
                _logger.LogInformation(
                    "Completed source-confirmed zero-position 13F {Accession} (CIK {Cik})",
                    entry.AccessionNumber,
                    entry.Cik
                );
                return await Completed(
                    entry,
                    new EntryImport(
                        EntryImportOutcome.Imported,
                        false,
                        HoldingsImportFailureReason.NoTrackedPositions,
                        affectedDates,
                        SourceVerifiedRestatement: IsSourceVerifiedRestatement(filing)
                    ),
                    cancellationToken
                );
            }
            // Nothing to store: a NEW HOLDINGS amendment adds no tracked position whatever the
            // book holds, while an original or restatement completes only when the quarter retains
            // no rows it or an earlier filing wrote (a later filing's rows are its own to shape).
            // Nothing was written, so the recovery tail behind it need not replay.
            if (
                importResult.UntrackedPositionsOnly
                && (
                    IsNewHoldingsAmendment(filing)
                    || !await HasUnsupersededBook(filing, entry, cancellationToken)
                )
            )
            {
                _logger.LogInformation(
                    "Completed 13F {Accession} (CIK {Cik}) with no tracked positions: none of its {Count} source position(s) resolves to a tracked security",
                    entry.AccessionNumber,
                    entry.Cik,
                    filing.Holdings.Count
                );
                return await Completed(
                    entry,
                    new EntryImport(
                        EntryImportOutcome.Imported,
                        importResult.HoldingsUntouched,
                        UntrackedClosure(filing),
                        affectedDates,
                        SourceVerifiedRestatement: IsSourceVerifiedRestatement(filing)
                    ),
                    cancellationToken
                );
            }
            if (importResult.UntrackedPositionsOnly)
                _logger.LogInformation(
                    "13F {Accession} (CIK {Cik}) resolves to no tracked position but stays pending: its {Period} book retains rows this filing or an earlier one wrote",
                    entry.AccessionNumber,
                    entry.Cik,
                    filing.PeriodOfReport
                );
            await RecordFailure(
                entry,
                filing.PeriodOfReport,
                HoldingsImportFailureReason.Incomplete,
                cancellationToken
            );
            return new EntryImport(
                EntryImportOutcome.Incomplete,
                importResult.HoldingsUntouched,
                AffectedDates: affectedDates,
                ProvisionalUntracked: importResult.UntrackedPositionsOnly
                    && importResult.HoldingsUntouched
                    && filing.IsAmendment
            );
        }

        // A non-amendment original that imported "complete" yet inserted zero
        // holdings is suspect: recording it would consume the filing forever even
        // though we hold none of its positions (the silent permanent loss behind
        // the missing-BlackRock gap). Treat it as transient so the sweep retries
        // and holds the watermark back. Amendments legitimately remove holdings,
        // so they are exempt.
        if (
            !IsAmendmentForm(filing)
            && importResult.InsertedHoldings == 0
            && !importResult.IntentionalExclusion
        )
        {
            _logger.LogWarning(
                "13F-HR {Accession} (CIK {Cik}) imported as complete but inserted no holdings; not recording so a later cycle retries",
                entry.AccessionNumber,
                entry.Cik
            );
            await RecordFailure(
                entry,
                filing.PeriodOfReport,
                HoldingsImportFailureReason.EmptyImport,
                cancellationToken
            );
            return new EntryImport(EntryImportOutcome.Failed, false, AffectedDates: affectedDates);
        }

        return await Completed(
            entry,
            new EntryImport(
                EntryImportOutcome.Imported,
                false,
                AffectedDates: affectedDates,
                StoredPositions: importResult.InsertedHoldings > 0,
                SourceVerifiedRestatement: IsSourceVerifiedRestatement(filing)
            ),
            cancellationToken
        );
    }

    private static IReadOnlyList<DateOnly> CombineAffectedDates(
        DateOnly periodOfReport,
        IReadOnlyList<DateOnly> vacatedDates
    )
    {
        if (vacatedDates == null || vacatedDates.Count == 0)
            return periodOfReport == default ? [] : [periodOfReport];
        var dates = new HashSet<DateOnly>();
        if (periodOfReport != default)
            dates.Add(periodOfReport);
        foreach (var date in vacatedDates)
        {
            if (date != default)
                dates.Add(date);
        }
        return dates.ToList();
    }

    // A filing replayed after its ledger row closed (a rescan's realtime replay, a recovery tail)
    // restates that row, so a closure reason never stands beside the holdings a later write stored.
    // A row still pending is untouched here; recovery's Resolve names its reason afterwards.
    private async Task<EntryImport> Completed(
        EdgarDailyIndexEntry entry,
        EntryImport result,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HoldingsImportFailureRepository>()
            .RestateResolved(entry.AccessionNumber, result.ClosedWithoutRows, cancellationToken);
        return result;
    }

    // A confidential-treatment original publishes only placeholder rows; its positions arrive in
    // the amendment filed once the treatment lapses, which imports as its own filing.
    internal static HoldingsImportFailureReason UntrackedClosure(Parsed13FFiling filing) =>
        filing.ConfidentialOmitted
            ? HoldingsImportFailureReason.ConfidentialTreatment
            : HoldingsImportFailureReason.NoTrackedPositions;

    internal static bool IsSourceConfirmedZeroOriginal(Parsed13FFiling filing) =>
        Filing13FZeroPositionEvidence.IsOriginal(filing);

    private static bool IsAmendmentForm(Parsed13FFiling filing) =>
        filing.FormType.ToHoldingsFilingType() == FilingType.Form13F
            ? filing.FormType.IsAmendmentFormType()
            : filing.IsAmendment;

    internal static bool IsNewHoldingsAmendment(Parsed13FFiling filing) =>
        filing.IsAmendment
        && string.Equals(
            filing.AmendmentType?.Trim(),
            "NEW HOLDINGS",
            StringComparison.OrdinalIgnoreCase
        );

    internal static bool IsSourceVerifiedRestatement(Parsed13FFiling filing) =>
        filing.CompleteSubmissionVerified
        && filing.IsAmendment
        && string.Equals(filing.AmendmentType, "RESTATEMENT", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the filer's quarter retains tracked rows written by this filing or an earlier one.
    /// Rows a later filing wrote are its own, so this filing cannot shape them whatever it
    /// resolves to.
    /// </summary>
    private async Task<bool> HasUnsupersededBook(
        Parsed13FFiling filing,
        EdgarDailyIndexEntry entry,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var holdings = scope.ServiceProvider.GetRequiredService<InstitutionalHoldingRepository>();
        // Same ordering key as the recovery walk: filing date, then ordinal accession.
        return await holdings
            .GetAll()
            .AnyAsync(
                h =>
                    h.InstitutionalHolder.Cik == filing.Cik
                    && h.ReportDate == filing.PeriodOfReport
                    && h.FilingType == FilingType.Form13F
                    && (
                        h.FilingDate < entry.DateFiled
                        || (
                            h.FilingDate == entry.DateFiled
                            && (
                                h.AccessionNumber == null
                                || string.Compare(h.AccessionNumber, entry.AccessionNumber) <= 0
                            )
                        )
                    ),
                cancellationToken
            );
    }

    private async Task<bool> EarlierBookRowsCleared(
        EdgarDailyIndexEntry entry,
        IReadOnlyList<EdgarDailyIndexEntry> tail,
        CancellationToken cancellationToken
    )
    {
        var reportDate = entry.ReportDate ?? default;
        if (reportDate == default)
            return false;
        var earlierBookAccessions = tail.Where(candidate =>
                candidate.ReportDate == reportDate
                && (
                    candidate.DateFiled < entry.DateFiled
                    || (
                        candidate.DateFiled == entry.DateFiled
                        && string.Compare(
                            candidate.AccessionNumber,
                            entry.AccessionNumber,
                            StringComparison.Ordinal
                        ) <= 0
                    )
                )
            )
            .Select(candidate => candidate.AccessionNumber)
            .ToList();
        await using var scope = _scopeFactory.CreateAsyncScope();
        var holdings = scope.ServiceProvider.GetRequiredService<InstitutionalHoldingRepository>();
        var cik = entry.Cik.TrimStart('0');
        return !await holdings
            .GetAll()
            .AnyAsync(
                h =>
                    h.InstitutionalHolder.Cik == cik
                    && h.FilingType == FilingType.Form13F
                    && (
                        (
                            h.ReportDate == reportDate
                            && (
                                h.FilingDate < entry.DateFiled
                                || (
                                    h.FilingDate == entry.DateFiled
                                    && (
                                        h.AccessionNumber == null
                                        || string.Compare(h.AccessionNumber, entry.AccessionNumber)
                                            <= 0
                                    )
                                )
                            )
                        )
                        || (
                            h.ReportDate != reportDate
                            && h.AccessionNumber != null
                            && earlierBookAccessions.Contains(h.AccessionNumber)
                        )
                    ),
                cancellationToken
            );
    }

    private static async Task<bool> CanSettleSupersededIntermediate(
        int index,
        IReadOnlyList<EdgarDailyIndexEntry> sorted,
        List<(
            string Accession,
            bool Settled,
            bool Imported,
            HoldingsImportFailureReason? Closure,
            HashSet<DateOnly> Dates,
            bool ProvisionalUntracked,
            bool SourceVerifiedRestatement
        )> attempts,
        Func<
            EdgarDailyIndexEntry,
            IReadOnlyList<EdgarDailyIndexEntry>,
            CancellationToken,
            Task<bool>
        > earlierBookCleared,
        CancellationToken cancellationToken
    )
    {
        if (earlierBookCleared == null)
            return false;
        var entry = sorted.First(candidate =>
            string.Equals(
                candidate.AccessionNumber,
                attempts[index].Accession,
                StringComparison.OrdinalIgnoreCase
            )
        );
        var book = attempts[index].Dates;
        if (book.Count == 0)
            return false;
        var laterRestatement = -1;
        for (var later = index + 1; later < attempts.Count; later++)
        {
            if (
                !attempts[later].Dates.Overlaps(book)
                || !attempts[later].SourceVerifiedRestatement
                || !attempts[later].Settled
            )
                continue;
            var tailSucceeded = true;
            for (var after = later + 1; after < attempts.Count; after++)
            {
                if (attempts[after].Dates.Overlaps(book) && !attempts[after].Settled)
                {
                    tailSucceeded = false;
                    break;
                }
            }
            if (tailSucceeded)
            {
                laterRestatement = later;
                break;
            }
        }
        if (laterRestatement < 0)
            return false;
        var attempted = attempts
            .Select(attempt => attempt.Accession)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entryIndex = sorted
            .Select((candidate, position) => (candidate, position))
            .First(pair =>
                string.Equals(
                    pair.candidate.AccessionNumber,
                    entry.AccessionNumber,
                    StringComparison.OrdinalIgnoreCase
                )
            )
            .position;
        for (var later = entryIndex + 1; later < sorted.Count; later++)
        {
            var laterEntry = sorted[later];
            if (
                laterEntry.ReportDate is { } laterDate
                && book.Contains(laterDate)
                && !attempted.Contains(laterEntry.AccessionNumber)
            )
                return false;
        }
        return await earlierBookCleared(entry, sorted, cancellationToken);
    }

    // Recorded before the import: a report that withholds its whole book stores no holdings, and
    // this row then is the only trace that the filer reported the quarter.
    private async Task RecordConfidentialFiling(
        EdgarDailyIndexEntry entry,
        Parsed13FFiling filing,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<Form13FConfidentialFilingRepository>()
            .Record(
                entry.AccessionNumber,
                filing.Cik,
                filing.PeriodOfReport,
                entry.StatedFilingDate ?? entry.DateFiled,
                filing.IsAmendment,
                filing.TableEntryTotal,
                filing.Holdings.Count(holding => holding.Shares > 0 || holding.Value > 0),
                cancellationToken
            );
    }

    /// <summary>
    /// Records the confidential-treatment report of filings the recovery queue closed as
    /// withholding their positions before such reports were recorded. Each one leaves the set
    /// once recorded, here or by the data set that carries its summary page, so the pass ends by
    /// itself.
    /// </summary>
    public virtual async Task<int> RecordClosedConfidentialFilings(
        int limit,
        CancellationToken cancellationToken
    )
    {
        List<HoldingsImportFailure> closed;
        await using (var scope = _scopeFactory.CreateAsyncScope())
            closed = await scope
                .ServiceProvider.GetRequiredService<HoldingsImportFailureRepository>()
                .GetConfidentialClosuresWithoutReport()
                .AsNoTracking()
                .OrderByDescending(row => row.FilingDate)
                .ThenBy(row => row.AccessionNumber)
                .Take(limit)
                .ToListAsync(cancellationToken);

        var recorded = 0;
        foreach (var row in closed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = new EdgarDailyIndexEntry
            {
                AccessionNumber = row.AccessionNumber,
                Cik = row.Cik,
                DateFiled = row.FilingDate,
                FormType = "13F-HR",
            };
            try
            {
                if (await RecordConfidentialFilingOf(entry, cancellationToken))
                    recorded++;
            }
            catch (HttpRequestException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Failed to fetch 13F {Accession} for its confidential-treatment report; the rest waits for the next cycle",
                    row.AccessionNumber
                );
                break;
            }
        }

        if (recorded > 0)
            _logger.LogInformation(
                "Recorded the confidential-treatment report of {Count} earlier 13F filings",
                recorded
            );
        return recorded;
    }

    // EDGAR publishes a day's index that night, so an empty one this recent may be unpublished.
    internal const int DailyIndexPublicationDays = 3;

    /// <summary>
    /// Records the confidential-treatment reports among one day's filings that the sweep imported,
    /// before such reports were recorded, without storing a row: a withheld book stores none, and
    /// a filing with stored rows is left to the data set that carries its summary page. Returns
    /// false when the day could not be read whole, so the caller retries it.
    /// </summary>
    public virtual async Task<bool> RecordConfidentialFilingsOf(
        DateOnly day,
        CancellationToken cancellationToken
    )
    {
        List<EdgarDailyIndexEntry> entries;
        try
        {
            entries = await _edgarClient.GetDailyIndex(day, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Failed to fetch the {Date:yyyy-MM-dd} daily index for confidential-treatment reports",
                day
            );
            return false;
        }
        if (
            entries.Count == 0
            && day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
            && day.DayNumber
                >= DateOnly.FromDateTime(DateTime.UtcNow).DayNumber - DailyIndexPublicationDays
        )
            return false;

        var imported = await LoadProcessedAccessions(
            entries
                .Where(entry => !string.IsNullOrEmpty(entry.AccessionNumber))
                .Select(entry => entry.AccessionNumber),
            cancellationToken
        );
        var stored = await LoadRetainedAccessions(imported.ToList(), cancellationToken);
        HashSet<string> reported;
        await using (var scope = _scopeFactory.CreateAsyncScope())
            reported = (
                await scope
                    .ServiceProvider.GetRequiredService<Form13FConfidentialFilingRepository>()
                    .GetAll()
                    .Where(report => imported.Contains(report.AccessionNumber))
                    .Select(report => report.AccessionNumber)
                    .ToListAsync(cancellationToken)
            ).ToHashSet();

        var recorded = 0;
        foreach (
            var entry in entries.Where(entry =>
                imported.Contains(entry.AccessionNumber)
                && !stored.Contains(entry.AccessionNumber)
                && !reported.Contains(entry.AccessionNumber)
            )
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await RecordConfidentialFilingOf(entry, cancellationToken))
                    recorded++;
            }
            catch (HttpRequestException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Failed to fetch 13F {Accession} for its confidential-treatment report; retrying the day",
                    entry.AccessionNumber
                );
                return false;
            }
        }

        if (recorded > 0)
            _logger.LogInformation(
                "Recorded {Count} confidential-treatment 13F reports filed {Date:yyyy-MM-dd}",
                recorded,
                day
            );
        return true;
    }

    // An unreadable filing stays to the data set that carries its summary page; an unreachable
    // source throws, so the caller retries.
    private async Task<bool> RecordConfidentialFilingOf(
        EdgarDailyIndexEntry entry,
        CancellationToken cancellationToken
    )
    {
        Parsed13FFiling filing;
        try
        {
            filing = await ParseFiling(entry, cancellationToken);
        }
        catch (Exception exception)
            when (exception is not (OperationCanceledException or HttpRequestException))
        {
            _logger.LogWarning(
                exception,
                "Could not read 13F {Accession} for its confidential-treatment report",
                entry.AccessionNumber
            );
            return false;
        }
        if (
            filing is not { ConfidentialOmitted: true }
            || filing.PeriodOfReport == DateOnly.MinValue
        )
            return false;
        await RecordConfidentialFiling(entry, filing, cancellationToken);
        return true;
    }

    private async Task RecordFailure(
        EdgarDailyIndexEntry entry,
        DateOnly? reportDate,
        HoldingsImportFailureReason reason,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<HoldingsImportFailureRepository>()
            .Record(
                entry.AccessionNumber,
                entry.Cik.TrimStart('0'),
                entry.DateFiled,
                reportDate,
                reason,
                cancellationToken
            );
    }

    private async Task<Parsed13FFiling> TryParseAndValidateEntry(
        EdgarDailyIndexEntry entry,
        DateOnly minReportDate,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var filing = await ParseFiling(entry, cancellationToken);
            if (filing == null)
                return null;

            if (filing.PeriodOfReport == DateOnly.MinValue)
            {
                _logger.LogWarning(
                    "Skipping filing {Accession}: unparseable report period",
                    entry.AccessionNumber
                );
                return null;
            }

            return filing;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // One malformed filing must not abort the whole sweep — the
            // quarterly bulk import will still reconcile it later.
            _logger.LogError(
                ex,
                "Failed to ingest 13F filing {Accession} (CIK {Cik}), continuing",
                entry.AccessionNumber,
                entry.Cik
            );
            return null;
        }
    }

    private async Task<(
        List<EdgarDailyIndexEntry> Entries,
        DateOnly? EarliestFailedDate
    )> DiscoverEntries(DateOnly today, int lookbackDays, CancellationToken cancellationToken)
    {
        // Deduplicate by accession across the window: an amendment carries a
        // distinct accession number, so this only collapses the same filing
        // re-listed across overlapping sweeps, never an original vs amendment.
        var byAccession = new Dictionary<string, EdgarDailyIndexEntry>(
            StringComparer.OrdinalIgnoreCase
        );

        // The oldest day this cycle failed to fetch. Offsets increase (dates run
        // backwards), so the last failure seen is the earliest date — the worker
        // holds the sweep watermark back to before it so it is re-swept next time.
        DateOnly? earliestFailed = null;

        for (var offset = 0; offset < lookbackDays; offset++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var date = today.AddDays(-offset);

            // One day's fetch failing (a transient error, or SEC throttling that
            // outlasts the client's retries) must not abort the whole sweep and
            // lose every other day. Log it, remember it, and move on.
            List<EdgarDailyIndexEntry> indexEntries;
            try
            {
                indexEntries = await _edgarClient.GetDailyIndex(date, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to fetch the {Date:yyyy-MM-dd} daily index; skipping this day",
                    date
                );
                earliestFailed = date;
                continue;
            }

            // The client already filters to 13F-HR / 13F-HR/A; only guard
            // against a malformed row with no accession number here.
            foreach (var entry in indexEntries)
            {
                if (string.IsNullOrEmpty(entry.AccessionNumber))
                    continue;
                if (
                    byAccession.TryGetValue(entry.AccessionNumber, out var existing)
                    && entry.StatedFilingDate == null
                    && existing.StatedFilingDate is { } stated
                    && entry.DateFiled >= stated
                )
                {
                    byAccession[entry.AccessionNumber] = new EdgarDailyIndexEntry
                    {
                        FormType = entry.FormType,
                        CompanyName = entry.CompanyName,
                        Cik = entry.Cik,
                        DateFiled = entry.DateFiled,
                        StatedFilingDate = stated,
                        AccessionNumber = entry.AccessionNumber,
                    };
                    continue;
                }
                byAccession[entry.AccessionNumber] = entry;
            }
        }

        return (byAccession.Values.ToList(), earliestFailed);
    }

    private async Task<HashSet<string>> LoadProcessedAccessions(
        IEnumerable<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<ProcessedFilingRepository>();

        return await LoadProcessedSet(repo, accessionNumbers, cancellationToken);
    }

    private async Task<HashSet<string>> LoadRetainedAccessions(
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        if (accessionNumbers.Count == 0)
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var scope = _scopeFactory.CreateAsyncScope();
        var holdings = scope.ServiceProvider.GetRequiredService<InstitutionalHoldingRepository>();
        return new HashSet<string>(
            await holdings
                .GetRetained13FAccessionsAmong(accessionNumbers)
                .ToListAsync(cancellationToken),
            StringComparer.OrdinalIgnoreCase
        );
    }

    internal async Task<bool> RecordProcessed(
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken,
        RealtimeSweepState sweepState = null
    )
    {
        if (accessionNumbers.Count == 0)
            return true;

        await using var scope = _scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<ProcessedFilingRepository>();

        await using var transaction =
            sweepState == null
                ? null
                : await repo.CreateTransaction(IsolationLevel.ReadCommitted, cancellationToken);
        if (sweepState != null)
        {
            // Serialize only the completion write with identity resets, never the SEC request.
            var states = scope.ServiceProvider.GetRequiredService<RealtimeSweepStateRepository>();
            var current = await states.Lock(sweepState.Id, cancellationToken);
            if (
                current == null
                || current.UpdatedAt != sweepState.UpdatedAt
                || current.SweptThrough != sweepState.SweptThrough
            )
                return false;
        }

        // Re-check inside the write scope: a parallel sweep (or the quarterly
        // worker) may have recorded some of these between discovery and now.
        var existingSet = await LoadProcessedSet(repo, accessionNumbers, cancellationToken);

        foreach (var accession in accessionNumbers)
        {
            if (existingSet.Add(accession))
                repo.Add(new ProcessedFiling { AccessionNumber = accession });
        }

        await repo.SaveChanges();
        if (transaction != null)
            await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task<HashSet<string>> LoadProcessedSet(
        ProcessedFilingRepository repo,
        IEnumerable<string> accessionNumbers,
        CancellationToken cancellationToken
    )
    {
        var processed = await repo.GetByAccessionNumbers(accessionNumbers.ToList())
            .Select(p => p.AccessionNumber)
            .ToListAsync(cancellationToken);

        return new HashSet<string>(processed, StringComparer.OrdinalIgnoreCase);
    }

    // A surviving holding can name only the last addition to a manager's book. Read the
    // earlier submissions too, without marking them processed or entering the import path.
    internal async Task<List<Parsed13FFiling>> ReadLateBook(
        string cik,
        DateOnly report,
        DateOnly through,
        CancellationToken token
    )
    {
        var listed = await _edgarClient.GetCompanyFilings(cik, null, report, through);
        var result = new List<Parsed13FFiling>();
        foreach (
            var source in listed
                .Where(f => f.Form is "13F-HR" or "13F-HR/A")
                .Where(f => f.ReportDate == report || f.ReportDate == default)
                .DistinctBy(f => f.AccessionNumber)
                .OrderBy(f => f.FilingDate)
                .ThenBy(f => f.AccessionNumber, StringComparer.Ordinal)
        )
        {
            token.ThrowIfCancellationRequested();
            var filing = await ParseFiling(
                new EdgarDailyIndexEntry
                {
                    Cik = cik,
                    AccessionNumber = source.AccessionNumber,
                    DateFiled = source.FilingDate,
                    FormType = source.Form,
                },
                token
            );
            if (filing == null)
                throw new InvalidDataException("A filing in the 13F evidence book is unreadable.");
            if (filing.PeriodOfReport == report)
                result.Add(filing);
        }
        return result;
    }

    internal async Task<Parsed13FFiling> ParseFiling(
        EdgarDailyIndexEntry entry,
        CancellationToken cancellationToken
    )
    {
        var submission = await TryReadSubmission(entry, cancellationToken);
        if (submission?.Filing != null)
            return submission.Filing;

        var artifacts =
            submission?.ArtifactNames
            ?? await _edgarClient.GetFilingArtifactNames(
                entry.Cik,
                entry.AccessionNumber,
                cancellationToken
            );

        var primaryDocName = SelectCoverPage(artifacts);
        if (primaryDocName == null)
        {
            _logger.LogWarning(
                "Filing {Accession} has no primary_doc.xml, skipping",
                entry.AccessionNumber
            );
            return null;
        }

        var primaryDocXml = await DownloadText(
            entry.Cik,
            entry.AccessionNumber,
            primaryDocName,
            cancellationToken
        );
        if (string.IsNullOrWhiteSpace(primaryDocXml))
            return null;

        var filing = _parser.ParseCoverPage(
            primaryDocXml,
            entry.AccessionNumber,
            entry.Cik,
            entry.DateFiled
        );
        if (entry.FormType.ToHoldingsFilingType() == FilingType.Form13F)
            filing.FormType = entry.FormType;
        filing.StatedFilingDate = entry.StatedFilingDate;

        filing.Holdings = await ResolveHoldings(entry, artifacts, cancellationToken);
        if (filing.Holdings.Count == 0 && submission?.ArtifactNames != null)
        {
            // EDGAR publishes some information tables as "<accession>-<name>.xml" while the
            // envelope keeps the bare name, so envelope names can miss; the directory has the
            // real ones, and a published table beats the envelope's unreconciled positions.
            var unseen = (await TryListPublishedArtifacts(entry, cancellationToken))
                ?.Except(artifacts, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (unseen is { Count: > 0 })
                filing.Holdings = await ResolveHoldings(entry, unseen, cancellationToken);
        }

        // A non-amendment with no parseable holdings means we picked the wrong
        // artifact or the table failed to parse — never feed an empty original
        // through (it would be a no-op at best, masking a real gap). Skip it and
        // let the authoritative quarterly bulk import reconcile it later.
        if (filing.Holdings.Count == 0 && !IsAmendmentForm(filing))
        {
            if (submission?.OriginalFallback != null)
            {
                _logger.LogInformation(
                    "Using complete-submission positions for original 13F {Accession}; standalone table unavailable and cover totals unreconciled",
                    entry.AccessionNumber
                );
                return submission.OriginalFallback;
            }
            _logger.LogWarning(
                "Filing {Accession} yielded no holdings and is not an amendment — skipping",
                entry.AccessionNumber
            );
            return null;
        }

        return filing;
    }

    // The directory can be unavailable while the envelope was readable; that is the envelope
    // route's reason to exist, so a bounded listing failure keeps what the envelope names produced.
    private async Task<List<string>> TryListPublishedArtifacts(
        EdgarDailyIndexEntry entry,
        CancellationToken cancellationToken
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            return await _edgarClient.GetFilingArtifactNames(
                entry.Cik,
                entry.AccessionNumber,
                timeout.Token
            );
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation(
                "Filing directory timed out for {Accession}; keeping the envelope's artifact names",
                entry.AccessionNumber
            );
            return null;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException)
        {
            _logger.LogInformation(
                exception,
                "Filing directory unavailable for {Accession}; keeping the envelope's artifact names",
                entry.AccessionNumber
            );
            return null;
        }
    }

    // Complete submissions stay available when the artifact directory returns server errors.
    // Bound this first route so unavailable text never starves the existing XML-artifact route.
    private async Task<Parsed13FSubmission> TryReadSubmission(
        EdgarDailyIndexEntry entry,
        CancellationToken cancellationToken
    )
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var content = await _edgarClient.GetDocumentContent(
                entry.AccessionNumber,
                entry.Cik,
                timeout.Token
            );
            cancellationToken.ThrowIfCancellationRequested();
            return Filing13FSubmissionParser.Parse(content, entry, _parser);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation(
                "Complete 13F submission timed out for {Accession}; trying artifacts",
                entry.AccessionNumber
            );
            return null;
        }
        catch (Exception exception)
            when (exception is HttpRequestException or XmlException or FormatException)
        {
            _logger.LogInformation(
                exception,
                "Complete 13F submission unavailable for {Accession}; trying artifacts",
                entry.AccessionNumber
            );
            return null;
        }
    }

    /// <summary>
    /// Downloads candidate information-table XML artifacts and returns the
    /// first that actually parses to one or more <c>&lt;infoTable&gt;</c> rows.
    /// An empty result is only legitimate for a holdings-removing amendment —
    /// the caller enforces that.
    /// </summary>
    private async Task<List<Parsed13FHolding>> ResolveHoldings(
        EdgarDailyIndexEntry entry,
        List<string> artifacts,
        CancellationToken cancellationToken
    )
    {
        foreach (var name in OrderedInfoTableCandidates(artifacts))
        {
            var xml = await DownloadText(entry.Cik, entry.AccessionNumber, name, cancellationToken);
            if (string.IsNullOrWhiteSpace(xml))
                continue;

            var holdings = _parser.ParseInformationTable(xml);
            if (holdings.Count > 0)
                return holdings;
        }

        return [];
    }

    private async Task<string> DownloadText(
        string cik,
        string accessionNumber,
        string fileName,
        CancellationToken cancellationToken
    )
    {
        var bytes = await _edgarClient.GetDocumentFileBytes(
            cik,
            accessionNumber,
            fileName,
            cancellationToken
        );
        return bytes.Length == 0 ? null : Encoding.UTF8.GetString(bytes);
    }

    private static string SelectCoverPage(List<string> artifacts) =>
        artifacts.FirstOrDefault(a =>
            a.Equals("primary_doc.xml", StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>
    /// The information table is one of the filing's non-cover <c>.xml</c>
    /// artifacts; SEC names it inconsistently (<c>infotable.xml</c>,
    /// <c>form13fInfoTable.xml</c>, <c>&lt;accession&gt;.xml</c>) and filings
    /// can also ship rendering/schema XML. Yield the table-looking names first,
    /// then the rest, so the caller can validate by content rather than trust
    /// a single name guess.
    /// </summary>
    private static IEnumerable<string> OrderedInfoTableCandidates(List<string> artifacts)
    {
        var candidates = artifacts
            .Where(a =>
                a.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                && !a.Equals("primary_doc.xml", StringComparison.OrdinalIgnoreCase)
            )
            .ToList();

        return candidates
            .OrderByDescending(a =>
                a.Contains("info", StringComparison.OrdinalIgnoreCase)
                || a.Contains("table", StringComparison.OrdinalIgnoreCase)
                || a.Contains("13f", StringComparison.OrdinalIgnoreCase)
            )
            .ToList();
    }
}
