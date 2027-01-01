using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Microsoft.Extensions.Logging;
using static Equibles.Integrations.Sec.Models.SecArchiveCheckpoint;
using static Equibles.Integrations.Sec.Models.SecArchiveRunResult;

namespace Equibles.Integrations.Sec;

public partial class SecEdgarClient
    : ISecEdgarStorageAwareArchiveEnumerator,
        ISecEdgarArchiveSliceEnumerator
{
    private readonly ConditionalWeakTable<SecArchiveResumeState, ArchiveListingScan> _archiveScans =
        new();

    public Task<SecArchiveRunResult> EnumerateArchive(
        SecArchiveSelection selection,
        SecArchiveBudget budget,
        SecArchiveResumeState state,
        Func<
            SecArchiveListingEntry,
            ReadOnlyMemory<byte>,
            CancellationToken,
            ValueTask<bool>
        > acknowledgeStorage,
        CancellationToken cancellationToken = default
    ) => EnumerateArchive(selection, budget, state, null, acknowledgeStorage, cancellationToken);

    public async Task<SecArchiveRunResult> EnumerateArchive(
        SecArchiveSelection selection,
        SecArchiveBudget budget,
        SecArchiveResumeState state,
        Func<
            IReadOnlyList<SecArchiveListingEntry>,
            CancellationToken,
            Task<IReadOnlySet<string>>
        > findStored,
        Func<
            SecArchiveListingEntry,
            ReadOnlyMemory<byte>,
            CancellationToken,
            ValueTask<bool>
        > acknowledgeStorage,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(acknowledgeStorage);
        selection = selection.Normalize();

        using var linked = LinkShutdownToken(cancellationToken);
        var token = linked.Token;
        token.ThrowIfCancellationRequested();
        state.Begin(selection);
        try
        {
            budget.Begin();
            try
            {
                return await RunArchive(
                    new(selection, budget, state, token)
                    {
                        FindKnown =
                            findStored == null
                                ? null
                                : async (entries, ct) =>
                                    (await findStored(entries, ct)).ToDictionary(
                                        accession => accession,
                                        _ => SecArchiveStoreOutcome.AlreadyHeld,
                                        StringComparer.Ordinal
                                    ),
                        Store = async (entry, submission, ct) =>
                            await acknowledgeStorage(entry, submission, ct)
                                ? SecArchiveStoreOutcome.Stored
                                : SecArchiveStoreOutcome.RetryableFailure,
                    }
                );
            }
            finally
            {
                budget.End();
            }
        }
        finally
        {
            state.End();
        }
    }

    public async Task<SecArchiveSliceRun> EnumerateArchiveSlice(
        SecArchiveSelection selection,
        SecArchiveSliceOptions options,
        SecArchiveResumeState state,
        ISecArchiveSliceStorage storage,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(storage);
        selection = selection.Normalize();
        var budget = options.CreateBudget();
        // A directory has one index per CIK and is not saved part of the way.
        if (options.MaxListingRequests < selection.Ciks.Count)
            throw new ArgumentException(
                "A slice needs at least one listing request per CIK",
                nameof(options)
            );
        // A slice takes neither the work nor the stop of a backoff scope around it. The change ends with
        // this method.
        AmbientBackoffWork.Value = null;
        using var linked = LinkShutdownToken(cancellationToken);
        var token = linked.Token;
        token.ThrowIfCancellationRequested();
        state.Begin(selection);
        var lane = new ArchiveRequestLane(
            options.Gate,
            options.MaxListingRequests,
            _archiveRequestsPerSecond,
            _archiveMaxOutstanding
        );
        try
        {
            ArchiveLane.Value = lane;
            var run = new ArchiveRun(selection, budget, state, token)
            {
                FindKnown = storage.FindKnown,
                Store = storage.Store,
                Slice = new(options, lane, storage.SaveCheckpoint),
            };
            SecArchiveRunResult result;
            TimeSpan? retryAfter = null;
            try
            {
                result = await RunArchive(run);
            }
            catch (ArchiveYieldException)
            {
                result = WithArchiveIssues(new(Outcome.Yielded), run);
            }
            catch (ArchiveListingSpentException ex)
            {
                retryAfter = ex.RetryAfter;
                result = WithArchiveIssues(new(Outcome.ListingDeferred), run);
            }

            await run.SaveCheckpoint();
            return new(
                result,
                options.MaxDocuments - budget.RemainingDocuments,
                options.MaxDecodedBytes - budget.RemainingBytes,
                lane.ListingRequests
            )
            {
                RetryAfter = retryAfter,
            };
        }
        finally
        {
            lane.Close();
            ArchiveLane.Value = null;
            state.End();
        }
    }

    private sealed record ArchiveSlice(
        SecArchiveSliceOptions Options,
        ArchiveRequestLane Lane,
        Func<SecArchiveCheckpoint, CancellationToken, Task> Save
    )
    {
        public bool ListingSpent => Lane.RemainingListingRequests <= 0;
    }

    /// <summary>What one enumeration works on. <see cref="Slice"/> is null for a whole run.</summary>
    private sealed record ArchiveRun(
        SecArchiveSelection Selection,
        SecArchiveBudget Budget,
        SecArchiveResumeState State,
        CancellationToken Token
    )
    {
        public Func<
            IReadOnlyList<SecArchiveListingEntry>,
            CancellationToken,
            Task<IReadOnlyDictionary<string, SecArchiveStoreOutcome>>
        > FindKnown { get; init; }

        public Func<
            SecArchiveListingEntry,
            ReadOnlyMemory<byte>,
            CancellationToken,
            ValueTask<SecArchiveStoreOutcome>
        > Store { get; init; }

        public ArchiveSlice Slice { get; init; }

        /// <summary>
        /// A slice keeps its checkpoint small: rows the selection excludes stay in the listing
        /// being read, and leave no resolution and no entry in the finished listing.
        /// </summary>
        public bool Lists(SecArchiveListingEntry row)
        {
            var match = Selection.Matches(row.Filing);
            return Slice == null ? match != SecArchiveMatch.OutsideWindow : !IsExcluded(match);
        }

        public bool CanReadDirectory =>
            Slice == null || Slice.Lane.RemainingListingRequests >= Selection.Ciks.Count;

        public Task SaveCheckpoint() =>
            Slice?.Save(State.GetCheckpoint(), Token) ?? Task.CompletedTask;

        public Task SaveListing(ArchiveListingScan scan, bool verifying)
        {
            if (Slice != null)
                State.PartialListing = scan.Save(verifying);
            return SaveCheckpoint();
        }
    }

    private async Task<SecArchiveRunResult> RunArchive(ArchiveRun run)
    {
        var (selection, budget, state, token) = run;
        if (budget.IsExhausted)
            return WithArchiveIssues(new(Outcome.BudgetExhausted), run);

        var selectedCiks = selection.Ciks.ToHashSet(StringComparer.Ordinal);
        if (state.Listing != null)
        {
            state.Listing = state
                .Listing.Where(row =>
                    row?.Filing != null
                    && IsNumericSubmissionsCik(row.Cik)
                    && selectedCiks.Contains(FormatCik(row.Cik))
                )
                .Select(row =>
                    row with
                    {
                        Cik = FormatCik(row.Cik),
                        AlternateCiks = (row.AlternateCiks ?? [])
                            .Where(IsNumericSubmissionsCik)
                            .Select(FormatCik)
                            .Where(cik => selectedCiks.Contains(cik) && cik != FormatCik(row.Cik))
                            .Distinct(StringComparer.Ordinal)
                            .ToArray(),
                    }
                )
                .ToArray();
        }

        // Only a slice records a partial listing, so only a slice can continue one.
        var saved = run.Slice == null ? null : RestoreArchiveScan(run);
        var fresh = saved is { Fresh: true } ? saved : null;
        SecArchiveRunResult result;
        if (state.HasFreshListing || fresh != null)
        {
            var ready = OrderArchiveRows((state.Listing ?? []).Where(run.Lists));
            result = await AccountArchiveRows(run, ready, null);
        }
        else if (run.Slice != null)
        {
            result = await ScanArchive(run, saved);
        }
        else
        {
            result = await ScanArchive(
                run,
                _archiveScans.TryGetValue(state, out var remembered) ? remembered : null
            );
        }

        token.ThrowIfCancellationRequested();
        if (result != null)
            return WithArchiveIssues(result, run);
        if (budget.IsExhausted)
            return WithArchiveIssues(new(Outcome.BudgetExhausted), run);

        if (fresh == null)
        {
            if (!run.CanReadDirectory)
                return WithArchiveIssues(new(Outcome.ListingDeferred), run);
            fresh = await ReadArchiveDirectory(selection, fresh: true, token);
            await run.SaveListing(fresh, verifying: true);
        }
        while (fresh.Pages.TryPeek(out var page))
        {
            if (run.Slice?.ListingSpent == true)
                return WithArchiveIssues(new(Outcome.ListingDeferred), run);
            try
            {
                await ReadArchivePage(fresh, page, token);
            }
            catch (HttpRequestException ex)
                when (run.Slice != null && IsArchiveMissing(ex.StatusCode))
            {
                // SEC re-cut its pages since the directory was read, so the next slice reads both.
                state.PartialListing = null;
                await run.SaveCheckpoint();
                throw;
            }
            await run.SaveListing(fresh, verifying: true);
        }

        var rows = OrderArchiveRows(fresh.RelevantRows.Where(run.Lists)).ToArray();
        var issues = fresh.GetIssues();
        var changes = ReconcileArchiveListing(run, fresh, rows);
        var changed =
            changes.Count != 0
            || !state.ListingIssues.SequenceEqual(issues, StringComparer.Ordinal);
        state.Listing = rows;
        state.ListingIssues = issues;
        state.HasFreshListing = true;
        state.PartialListing = null;
        _archiveScans.Remove(state);

        var verification = WithArchiveIssues(
            new(changed ? Outcome.ListingChanged : Outcome.Complete) { Changes = changes },
            run
        );
        return !changed && verification.ListingIssues.Count != 0
            ? verification with
            {
                Status = Outcome.ListingIncomplete,
            }
            : verification;
    }

    private static ArchiveListingScan RestoreArchiveScan(ArchiveRun run)
    {
        var state = run.State;
        var scan = ArchiveListingScan.Restore(run.Selection, state.PartialListing);
        var usable =
            scan != null
            && (
                scan.Fresh
                    ? state.PartialListing.StartedAt
                        >= DateTime.UtcNow - run.Slice.Options.LongestVerification
                    : !state.HasFreshListing
            );
        if (!usable)
        {
            state.PartialListing = null;
            return null;
        }
        if (!scan.Fresh)
            scan.RecheckRetries(state);
        return scan;
    }

    private async Task<SecArchiveRunResult> ScanArchive(ArchiveRun run, ArchiveListingScan scan)
    {
        var (selection, budget, state, token) = run;

        async Task<ArchiveListingScan> Start(bool refresh)
        {
            var started = await ReadArchiveDirectory(selection, refresh, token);
            if (run.Slice == null)
                _archiveScans.AddOrUpdate(state, started);
            started.RecheckOversize(budget.MaxDocumentBytes);
            await run.SaveListing(started, verifying: false);
            return started;
        }

        if (scan == null)
            scan = await Start(refresh: false);
        else if (run.Slice == null && run.FindKnown != null)
            scan.RecheckHeld(state);

        try
        {
            scan.RecheckOversize(budget.MaxDocumentBytes);
            var (stop, unavailablePage) = await DrainArchiveScan(
                run,
                scan,
                refreshOnMissingPage: true
            );
            if (unavailablePage)
            {
                RememberArchiveScan(run, scan);
                _archiveScans.Remove(state);
                scan = null;
                if (run.Slice != null)
                {
                    // The directory that named the page is out of date, for a later slice too.
                    state.PartialListing = null;
                    ForgetCachedSubmissions();
                    await run.SaveCheckpoint();
                    if (!run.CanReadDirectory)
                        throw new ArchiveListingSpentException(TimeSpan.Zero);
                }
                scan = await Start(refresh: true);
                (stop, _) = await DrainArchiveScan(run, scan, refreshOnMissingPage: false);
            }
            return stop;
        }
        finally
        {
            if (scan != null)
                RememberArchiveScan(run, scan);
        }
    }

    private async Task<SecArchiveRunResult> AccountArchiveRows(
        ArchiveRun run,
        IEnumerable<SecArchiveListingEntry> rows,
        ArchiveListingScan scan
    )
    {
        var state = run.State;
        Task Save() =>
            scan == null ? run.SaveCheckpoint() : run.SaveListing(scan, verifying: false);

        foreach (var batch in rows.Chunk(128))
        {
            run.Token.ThrowIfCancellationRequested();
            IReadOnlyDictionary<string, SecArchiveStoreOutcome> known = null;
            if (run.FindKnown != null)
            {
                var eligible = batch
                    .Where(row =>
                        GetArchiveSkipReason(row, run.Selection) == null
                        && state
                            .GetResolution(ArchiveListingKey(row.Filing.AccessionNumber))
                            ?.Reason != ResolutionReason.Tombstone
                    )
                    .ToArray();
                if (eligible.Length > 0)
                    known = await run.FindKnown(eligible, run.Token);
            }

            var unsaved = false;
            foreach (var row in batch)
            {
                var (stop, step) = await AccountArchiveRow(run, row, known);
                if (stop != null)
                    return stop;
                scan?.Account(row);
                unsaved |= step != ArchiveRowStep.None;
                if (step == ArchiveRowStep.Downloaded)
                {
                    await Save();
                    unsaved = false;
                }
            }
            if (unsaved)
                await Save();
        }

        return null;
    }

    private enum ArchiveRowStep
    {
        None,
        Recorded,
        Downloaded,
    }

    private async Task<(SecArchiveRunResult Stop, ArchiveRowStep Step)> AccountArchiveRow(
        ArchiveRun run,
        SecArchiveListingEntry row,
        IReadOnlyDictionary<string, SecArchiveStoreOutcome> known
    )
    {
        var (selection, budget, state, token) = run;
        token.ThrowIfCancellationRequested();
        run.Slice?.Lane.ThrowIfEnded();
        var accession = ArchiveListingKey(row.Filing.AccessionNumber);
        var resolution = state.GetResolution(accession);
        var step = ArchiveRowStep.None;
        if (run.FindKnown != null && resolution?.Reason != ResolutionReason.Tombstone)
        {
            if (known != null && known.TryGetValue(accession, out var outcome))
            {
                var reason = ToResolution(outcome);
                if (resolution?.Reason != reason)
                    step = ArchiveRowStep.Recorded;
                resolution = new(accession, reason, row);
                state.Resolve(resolution);
            }
            else if (
                IsHeldOrTombstoned(resolution)
                || resolution?.Reason
                    is ResolutionReason.AssociationOnly
                        or ResolutionReason.ItemsDisagree
            )
            {
                state.ReopenMissingDocument(accession);
                resolution = null;
            }
        }

        var resolved = IsResolved(resolution, row, budget.MaxDocumentBytes);
        var advances =
            row.Filing.FilingDate.HasValue
            && CanonicalArchiveAccession(accession) != null
            && IsAfterArchiveCursor(row.Filing, state.Cursor);

        // Rows at or behind the cursor still need a matching ledger entry.
        if (!advances && resolved)
            return (null, step);

        if (!resolved)
        {
            var skip = GetArchiveSkipReason(row, selection);
            var excluded = skip is ResolutionReason.ExcludedForm or ResolutionReason.ExcludedItem;
            if (run.Slice != null && excluded)
            {
                state.Forget(accession);
            }
            else if (budget.IsExhausted)
            {
                return (new(Outcome.BudgetExhausted) { Accession = accession }, step);
            }
            else if (skip.HasValue)
            {
                state.Resolve(new(accession, skip.Value, row));
                step = ArchiveRowStep.Recorded;
            }
            else
            {
                var stop = await AttemptArchiveDocument(run, row, accession);
                if (stop != null)
                    return (stop, step);
                step = ArchiveRowStep.Downloaded;
            }
        }

        if (advances)
            state.Cursor = new(row.Filing.FilingDate.Value, accession);
        return (null, step);
    }

    private static void RememberArchiveScan(ArchiveRun run, ArchiveListingScan scan)
    {
        var state = run.State;
        // A partial scan cannot tell whether earlier observations have disappeared.
        state.Listing = scan
            .RelevantRows.Concat(state.Listing ?? [])
            .Where(run.Lists)
            .GroupBy(row => ArchiveListingKey(row.Filing.AccessionNumber), StringComparer.Ordinal)
            .Select(group =>
            {
                var preferred = group.First();
                var alternates = group
                    .SelectMany(row => row.AlternateCiks.Prepend(row.Cik))
                    .Where(cik => cik != preferred.Cik)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .ToArray();
                return alternates.SequenceEqual(preferred.AlternateCiks, StringComparer.Ordinal)
                    ? preferred
                    : preferred with
                    {
                        AlternateCiks = alternates,
                    };
            })
            .ToArray();
        state.ListingIssues = scan.GetIssues();
        if (run.Slice != null)
            state.PartialListing = scan.Save(verifying: false);
    }

    private async Task<(SecArchiveRunResult Stop, bool UnavailablePage)> DrainArchiveScan(
        ArchiveRun run,
        ArchiveListingScan scan,
        bool refreshOnMissingPage
    )
    {
        while (!run.Budget.IsExhausted)
        {
            var stop = await AccountArchiveRows(run, scan.ReadyRows(), scan);
            if (stop != null)
                return (stop, false);

            if (run.Budget.IsExhausted || !scan.Pages.TryPeek(out var page))
                break;
            if (run.Slice?.ListingSpent == true)
                return (new(Outcome.ListingDeferred), false);
            try
            {
                await ReadArchivePage(scan, page, run.Token);
            }
            catch (HttpRequestException ex)
                when (refreshOnMissingPage && IsArchiveMissing(ex.StatusCode))
            {
                return (null, true);
            }
            await run.SaveListing(scan, verifying: false);
        }
        return (null, false);
    }

    /// <summary>
    /// In a slice a failed download is recorded against its own accession, so an unreadable
    /// filing is tried again later without holding back the ones after it.
    /// </summary>
    private async Task<SecArchiveRunResult> AttemptArchiveDocument(
        ArchiveRun run,
        SecArchiveListingEntry row,
        string accession
    )
    {
        if (run.Slice == null)
            return await ProcessArchiveDocument(run, row, accession);

        try
        {
            return await ProcessArchiveDocument(run, row, accession);
        }
        catch (Exception ex)
            when (ex
                    is HttpRequestException
                        or IOException
                        or InvalidDataException
                        or OperationCanceledException
                && !IsStopping(run.Token)
            )
        {
            _logger.LogWarning(ex, "Archive submission {Accession} was not read", accession);
            RecordArchiveFailure(run, row, accession);
            return null;
        }
        finally
        {
            run.Slice.Lane.FinishReading();
        }
    }

    private static void RecordArchiveFailure(
        ArchiveRun run,
        SecArchiveListingEntry row,
        string accession
    )
    {
        var policy = run.Slice.Options.Retry;
        var prior = run.State.GetResolution(accession);
        var attempts =
            1 + (prior?.Reason == ResolutionReason.RetryableFailure ? prior.Attempts : 0);
        run.State.Resolve(
            new(accession, ResolutionReason.RetryableFailure, row)
            {
                Attempts = attempts,
                RetryAt =
                    attempts < policy.MaxDocumentAttempts
                        ? DateTime.UtcNow + policy.DelayAfter(attempts)
                        : null,
            }
        );
    }

    private async Task<SecArchiveRunResult> ProcessArchiveDocument(
        ArchiveRun run,
        SecArchiveListingEntry row,
        string accession
    )
    {
        var (selection, budget, state, token) = run;
        var advertised = Math.Max(0, row.Filing.SizeBytes.GetValueOrDefault());
        var priorRead = state.GetReadBound(accession);
        if (advertised > budget.MaxDocumentBytes)
        {
            state.Resolve(new(accession, ResolutionReason.AdvertisedOversize, row, advertised));
            return null;
        }
        if (priorRead?.ObservedBytes > budget.MaxDocumentBytes)
        {
            state.Resolve(
                new(accession, ResolutionReason.DecodedOversize, row, priorRead.ObservedBytes)
            );
            return null;
        }
        var requiredBudget = Math.Max(advertised, priorRead?.RequiredBudget ?? 0);
        if (requiredBudget > budget.RemainingBytes)
            return DeferredArchiveDocument(accession, requiredBudget);

        if (
            state.GetResolution(accession) is { Reason: ResolutionReason.DocumentMissing } missing
            && missing.Entry?.Filing != row.Filing
        )
            state.ReopenMissingDocument(accession);

        var locators = row
            .AlternateCiks.Prepend(row.Cik)
            .Where(cik => selection.Ciks.Contains(cik, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var retryBudget = Math.Max(1, requiredBudget);
        foreach (var cik in locators)
        {
            token.ThrowIfCancellationRequested();
            if (state.IsMissingLocator(accession, cik))
                continue;
            if (budget.IsExhausted)
                return new(Outcome.BudgetExhausted) { Accession = accession };
            if (requiredBudget > budget.RemainingBytes)
                return DeferredArchiveDocument(accession, requiredBudget);

            var (response, retryDeferred) = await RequestArchiveDocument(
                cik,
                accession,
                budget,
                retryBudget,
                token
            );
            using (response)
            {
                if (retryDeferred)
                    return DeferredArchiveDocument(accession, retryBudget);
                if (IsArchiveMissing(response.StatusCode))
                {
                    state.RecordMissingLocator(accession, cik);
                    continue;
                }

                var servingRow =
                    cik == row.Cik
                        ? row
                        : row with
                        {
                            Cik = cik,
                            AlternateCiks = locators
                                .Where(other => other != cik)
                                .Order(StringComparer.Ordinal)
                                .ToArray(),
                        };
                return await StoreArchiveDocument(run, response, row, servingRow, accession);
            }
        }

        state.Resolve(new(accession, ResolutionReason.DocumentMissing, row));
        return null;
    }

    private async Task<(HttpResponseMessage Response, bool RetryDeferred)> RequestArchiveDocument(
        string cik,
        string accession,
        SecArchiveBudget budget,
        long retryBudget,
        CancellationToken token
    )
    {
        budget.ReserveDocument();
        var retryDeferred = false;
        var response = await SendWithRetryAsync(
            BuildArchiveUrl(cik, accession, accession + ".txt"),
            HttpCompletionOption.ResponseHeadersRead,
            token,
            readForbiddenBody: async (forbidden, cancellation) =>
            {
                var prefix = await ReadBoundedArchiveBody(
                    forbidden,
                    budget,
                    null,
                    cancellation,
                    prefixOnly: true
                );
                return Encoding.UTF8.GetString(prefix.Content);
            },
            canRetryForbidden: () =>
            {
                retryDeferred = budget.RemainingBytes < retryBudget;
                return !retryDeferred;
            }
        );
        return (response, retryDeferred);
    }

    private static async Task<SecArchiveRunResult> StoreArchiveDocument(
        ArchiveRun run,
        HttpResponseMessage response,
        SecArchiveListingEntry row,
        SecArchiveListingEntry servingRow,
        string accession
    )
    {
        var (_, budget, state, token) = run;
        response.EnsureSuccessStatusCode();
        if (
            response.StatusCode != HttpStatusCode.OK
            || response.Content.Headers.ContentRange != null
        )
            throw new InvalidDataException("SEC did not return a complete submission document");

        var body = await ReadBoundedArchiveBody(
            response,
            budget,
            (observed, required) => state.RecordRead(accession, observed, required),
            token
        );
        if (body.Resolution is { } oversize)
        {
            state.Resolve(new(accession, oversize, row, body.RequiredBytes));
            return null;
        }
        if (body.Content == null)
            return DeferredArchiveDocument(accession, body.RequiredBytes);

        if (body.Content.Length == 0)
            throw new InvalidDataException("SEC returned an empty submission document");

        token.ThrowIfCancellationRequested();
        run.Slice?.Lane.FinishReading();
        var outcome = await run.Store(servingRow, body.Content, token);
        if (outcome == SecArchiveStoreOutcome.RetryableFailure)
        {
            if (run.Slice == null)
                return new(Outcome.StorageUnacknowledged) { Accession = accession };
            RecordArchiveFailure(run, row, accession);
            return null;
        }

        var held = outcome is SecArchiveStoreOutcome.Stored or SecArchiveStoreOutcome.AlreadyHeld;
        state.Resolve(new(accession, ToResolution(outcome), held ? servingRow : row));
        token.ThrowIfCancellationRequested();
        return null;
    }

    private static ResolutionReason ToResolution(SecArchiveStoreOutcome outcome) =>
        outcome switch
        {
            SecArchiveStoreOutcome.Stored => ResolutionReason.Stored,
            SecArchiveStoreOutcome.AlreadyHeld => ResolutionReason.AlreadyHeld,
            SecArchiveStoreOutcome.AssociationOnly => ResolutionReason.AssociationOnly,
            SecArchiveStoreOutcome.OwnershipConflict => ResolutionReason.OwnershipConflict,
            SecArchiveStoreOutcome.UnresolvedIssuer => ResolutionReason.UnresolvedIssuer,
            SecArchiveStoreOutcome.HeldWithoutContent => ResolutionReason.HeldWithoutContent,
            SecArchiveStoreOutcome.InvalidContent => ResolutionReason.InvalidContent,
            SecArchiveStoreOutcome.ItemsDisagree => ResolutionReason.ItemsDisagree,
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
        };

    private static IReadOnlyList<Change> ReconcileArchiveListing(
        ArchiveRun run,
        ArchiveListingScan fresh,
        IReadOnlyList<SecArchiveListingEntry> freshRows
    )
    {
        var state = run.State;
        if (run.Slice != null)
        {
            // A row the fresh listing excludes is no longer the selection's gap. One that is gone
            // from the listing, or still undecided, keeps its record.
            foreach (
                var accession in state.ResolvedAccessions.Where(accession =>
                    fresh.GetRow(accession) is { } row
                    && IsExcluded(run.Selection.Matches(row.Filing))
                    && !IsHeldOrTombstoned(state.GetResolution(accession))
                )
            )
                state.Forget(accession);
        }
        var before = (state.Listing ?? []).ToDictionary(
            row => ArchiveListingKey(row.Filing.AccessionNumber),
            StringComparer.Ordinal
        );
        var changes = new List<Change>();
        var accessions = before
            .Keys.Concat(freshRows.Select(row => ArchiveListingKey(row.Filing.AccessionNumber)))
            .Concat(state.MissingAccessions)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        foreach (var accession in accessions)
        {
            var oldRow = before.GetValueOrDefault(accession);
            var newRow = fresh.GetRow(accession);
            var filing = newRow?.Filing;
            if (filing is { FilingDate: not null } && !string.IsNullOrWhiteSpace(filing.Form))
                state.MissingAccessions.Remove(accession);

            if (SameArchiveEntry(oldRow, newRow))
                continue;
            if (
                oldRow != null
                && newRow == null
                && CanonicalArchiveAccession(accession) != null
                && run.Selection.Matches(oldRow.Filing)
                    is SecArchiveMatch.Selected
                        or SecArchiveMatch.UnknownDateOrForm
                        or SecArchiveMatch.UnknownItems
            )
                state.MissingAccessions.Add(accession);

            changes.Add(new(accession, oldRow, newRow));
        }
        return changes;
    }

    private static SecArchiveRunResult WithArchiveIssues(SecArchiveRunResult result, ArchiveRun run)
    {
        var state = run.State;
        IEnumerable<string> Unreadable(SecArchiveMatch match, string missing) =>
            (state.Listing ?? [])
                .Where(row => run.Selection.Matches(row.Filing) == match)
                .Where(row =>
                    !IsHeldOrTombstoned(
                        state.GetResolution(ArchiveListingKey(row.Filing.AccessionNumber))
                    )
                )
                .Select(row => $"{missing}: {row.Cik}/{row.Filing.AccessionNumber}")
                .Order(StringComparer.Ordinal);

        return result with
        {
            ListingIssues = state
                .ListingIssues.Concat(
                    state
                        .MissingAccessions.Where(accession =>
                            state.GetResolution(accession)?.Reason != ResolutionReason.Tombstone
                        )
                        .Order(StringComparer.Ordinal)
                        .Select(accession => $"Accession missing from fresh listing: {accession}")
                )
                .Concat(
                    Unreadable(SecArchiveMatch.UnknownDateOrForm, "Missing filing date or form")
                )
                .Concat(Unreadable(SecArchiveMatch.UnknownItems, "Missing or malformed item codes"))
                .ToArray(),
        };
    }

    private static ResolutionReason? GetArchiveSkipReason(
        SecArchiveListingEntry row,
        SecArchiveSelection selection
    ) =>
        selection.Matches(row.Filing) switch
        {
            SecArchiveMatch.ExcludedForm => ResolutionReason.ExcludedForm,
            SecArchiveMatch.ExcludedItem => ResolutionReason.ExcludedItem,
            SecArchiveMatch.UnknownDateOrForm => ResolutionReason.UnknownDateOrForm,
            SecArchiveMatch.UnknownItems => ResolutionReason.UnknownItems,
            SecArchiveMatch.InvalidAccession => ResolutionReason.InvalidAccession,
            _ => null,
        };

    private static bool IsResolved(Resolution resolution, SecArchiveListingEntry row, int maxBytes)
    {
        if (resolution == null)
            return false;
        if (IsHeldOrTombstoned(resolution))
            return true;
        if (!SameArchiveEntry(resolution.Entry, row))
            return false;
        return resolution.Reason switch
        {
            ResolutionReason.AdvertisedOversize
            or ResolutionReason.IdentityLengthOversize
            or ResolutionReason.DecodedOversize => resolution.SizeEvidenceBytes > maxBytes,
            ResolutionReason.RetryableFailure => !SecArchiveResumeState.IsRetryDue(
                resolution,
                DateTime.UtcNow
            ),
            _ => true,
        };
    }

    private static bool SameArchiveEntry(
        SecArchiveListingEntry first,
        SecArchiveListingEntry second
    ) =>
        first == second
        || (
            first != null
            && second != null
            && first.Cik == second.Cik
            && first.Filing == second.Filing
            && first.AlternateCiks.SequenceEqual(second.AlternateCiks, StringComparer.Ordinal)
        );

    private static bool IsArchiveMissing(HttpStatusCode? status) =>
        status is HttpStatusCode.NotFound or HttpStatusCode.Gone;

    private static bool IsAfterArchiveCursor(SecSubmissionFiling filing, Position cursor) =>
        cursor == null
        || filing.FilingDate > cursor.Filed
        || (
            filing.FilingDate == cursor.Filed
            && string.CompareOrdinal(filing.AccessionNumber, cursor.Accession) > 0
        );

    private static bool IsHeldOrTombstoned(Resolution resolution) =>
        resolution?.Reason
            is ResolutionReason.Stored
                or ResolutionReason.AlreadyHeld
                or ResolutionReason.Tombstone;

    private static SecArchiveRunResult DeferredArchiveDocument(string accession, long required) =>
        new(Outcome.DocumentDeferred) { Accession = accession, RequiredBytes = required };

    private static string ArchiveListingKey(string accession) =>
        CanonicalArchiveAccession(accession) ?? "invalid:" + accession;

    public static string CanonicalArchiveAccession(string accession)
    {
        accession = accession?.Trim();
        if (accession is { Length: 18 } && accession.All(char.IsAsciiDigit))
            return $"{accession[..10]}-{accession[10..12]}-{accession[12..]}";
        if (accession is not { Length: 20 } || accession[10] != '-' || accession[13] != '-')
            return null;
        return
            accession.AsSpan(..10).IndexOfAnyExceptInRange('0', '9') < 0
            && accession.AsSpan(11, 2).IndexOfAnyExceptInRange('0', '9') < 0
            && accession.AsSpan(14).IndexOfAnyExceptInRange('0', '9') < 0
            ? accession
            : null;
    }
}
