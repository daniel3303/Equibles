using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using static Equibles.Integrations.Sec.Models.SecArchiveCheckpoint;
using static Equibles.Integrations.Sec.Models.SecArchiveRunResult;

namespace Equibles.Integrations.Sec;

public partial class SecEdgarClient : ISecEdgarStorageAwareArchiveEnumerator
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
        ArgumentNullException.ThrowIfNull(selection.Ciks);
        ArgumentNullException.ThrowIfNull(selection.Forms);
        var ciks = selection
            .Ciks.Select(ValidateSubmissionsCik)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var forms = selection.Forms.ToHashSet(StringComparer.Ordinal);
        if (ciks.Length == 0 || forms.Count == 0 || forms.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("SEC archive selection requires CIKs and forms");
        if (selection.FiledFrom > selection.FiledThrough)
            throw new ArgumentException("SEC archive filing dates are reversed");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _hostStopping
        );
        var token = linked.Token;
        token.ThrowIfCancellationRequested();
        state.Begin(
            selection with
            {
                Ciks = ciks,
                Forms = forms.Order(StringComparer.Ordinal).ToArray(),
            }
        );
        try
        {
            budget.Begin();
            try
            {
                return await RunArchive(
                    selection,
                    ciks,
                    forms,
                    budget,
                    state,
                    findStored,
                    acknowledgeStorage,
                    token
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

    private async Task<SecArchiveRunResult> RunArchive(
        SecArchiveSelection selection,
        string[] ciks,
        HashSet<string> forms,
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
        CancellationToken token
    )
    {
        if (budget.IsExhausted)
            return WithArchiveIssues(new(Outcome.BudgetExhausted), state, selection, forms);

        var selectedCiks = ciks.ToHashSet(StringComparer.Ordinal);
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

        async Task<SecArchiveRunResult> AccountRows(
            IEnumerable<SecArchiveListingEntry> rows,
            Action<SecArchiveListingEntry> account = null
        )
        {
            foreach (var batch in rows.Chunk(128))
            {
                token.ThrowIfCancellationRequested();
                IReadOnlySet<string> stored = null;
                if (findStored != null)
                {
                    var eligible = batch
                        .Where(row =>
                            GetArchiveSkipReason(row, selection, forms) == null
                            && state
                                .GetResolution(ArchiveListingKey(row.Filing.AccessionNumber))
                                ?.Reason != ResolutionReason.Tombstone
                        )
                        .ToArray();
                    if (eligible.Length > 0)
                        stored = await findStored(eligible, token);
                }

                foreach (var row in batch)
                {
                    var stop = await AccountRow(row, stored);
                    if (stop != null)
                        return stop;
                    account?.Invoke(row);
                }
            }

            return null;
        }

        async Task<SecArchiveRunResult> AccountRow(
            SecArchiveListingEntry row,
            IReadOnlySet<string> stored
        )
        {
            token.ThrowIfCancellationRequested();
            var accession = ArchiveListingKey(row.Filing.AccessionNumber);
            var resolution = state.GetResolution(accession);
            if (findStored != null && resolution?.Reason != ResolutionReason.Tombstone)
            {
                if (stored?.Contains(accession) == true)
                {
                    resolution = new(accession, ResolutionReason.AlreadyHeld, row);
                    state.Resolve(resolution);
                }
                else if (IsHeldOrTombstoned(resolution))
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
                return null;

            if (!resolved)
            {
                if (budget.IsExhausted)
                    return new(Outcome.BudgetExhausted) { Accession = accession };

                var skip = GetArchiveSkipReason(row, selection, forms);
                if (skip.HasValue)
                    state.Resolve(new(accession, skip.Value, row));
                else
                {
                    var stop = await ProcessArchiveDocument(
                        row,
                        accession,
                        ciks,
                        budget,
                        state,
                        acknowledgeStorage,
                        token
                    );
                    if (stop != null)
                        return stop;
                }
            }

            if (advances)
                state.Cursor = new(row.Filing.FilingDate.Value, accession);
            return null;
        }

        SecArchiveRunResult result;
        if (state.HasFreshListing)
        {
            var ready = OrderArchiveRows(
                (state.Listing ?? []).Where(row =>
                    ciks.Contains(row.Cik, StringComparer.Ordinal)
                    && ClassifyArchiveRow(row.Filing, selection, forms)
                        != ArchiveEligibility.OutsideWindow
                )
            );
            result = await AccountRows(ready);
        }
        else
        {
            if (!_archiveScans.TryGetValue(state, out var scan))
            {
                scan = await ReadArchiveDirectory(selection, ciks, forms, fresh: false, token);
                _archiveScans.Add(state, scan);
            }
            else if (findStored != null)
            {
                scan.RecheckHeld(state);
            }

            try
            {
                scan.RecheckOversize(budget.MaxDocumentBytes);
                var (stop, unavailablePage) = await DrainArchiveScan(
                    scan,
                    budget,
                    AccountRows,
                    refreshOnMissingPage: true,
                    token
                );
                if (unavailablePage)
                {
                    RememberArchiveScan(state, scan, selection, forms);
                    _archiveScans.Remove(state);
                    scan = await ReadArchiveDirectory(selection, ciks, forms, fresh: true, token);
                    _archiveScans.Add(state, scan);
                    scan.RecheckOversize(budget.MaxDocumentBytes);
                    (stop, _) = await DrainArchiveScan(
                        scan,
                        budget,
                        AccountRows,
                        refreshOnMissingPage: false,
                        token
                    );
                }
                result = stop;
            }
            finally
            {
                RememberArchiveScan(state, scan, selection, forms);
            }
        }

        token.ThrowIfCancellationRequested();
        if (result != null)
            return WithArchiveIssues(result, state, selection, forms);
        if (budget.IsExhausted)
            return WithArchiveIssues(new(Outcome.BudgetExhausted), state, selection, forms);

        var fresh = await ReadArchiveDirectory(selection, ciks, forms, fresh: true, token);
        while (fresh.Pages.TryPeek(out var page))
            await ReadArchivePage(fresh, page, token);

        var rows = OrderArchiveRows(fresh.RelevantRows).ToArray();
        var issues = fresh.GetIssues();
        var changes = ReconcileArchiveListing(state, fresh, rows, selection, forms);
        var changed =
            changes.Count != 0
            || !state.ListingIssues.SequenceEqual(issues, StringComparer.Ordinal);
        state.Listing = rows;
        state.ListingIssues = issues;
        state.HasFreshListing = true;
        _archiveScans.Remove(state);

        var verification = WithArchiveIssues(
            new(changed ? Outcome.ListingChanged : Outcome.Complete) { Changes = changes },
            state,
            selection,
            forms
        );
        return !changed && verification.ListingIssues.Count != 0
            ? verification with
            {
                Status = Outcome.ListingIncomplete,
            }
            : verification;
    }

    private static void RememberArchiveScan(
        SecArchiveResumeState state,
        ArchiveListingScan scan,
        SecArchiveSelection selection,
        HashSet<string> forms
    )
    {
        // A partial scan cannot tell whether earlier observations have disappeared.
        state.Listing = scan
            .RelevantRows.Concat(state.Listing ?? [])
            .Where(row =>
                ClassifyArchiveRow(row.Filing, selection, forms) != ArchiveEligibility.OutsideWindow
            )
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
    }

    private async Task<(SecArchiveRunResult Stop, bool UnavailablePage)> DrainArchiveScan(
        ArchiveListingScan scan,
        SecArchiveBudget budget,
        Func<
            IEnumerable<SecArchiveListingEntry>,
            Action<SecArchiveListingEntry>,
            Task<SecArchiveRunResult>
        > account,
        bool refreshOnMissingPage,
        CancellationToken token
    )
    {
        while (!budget.IsExhausted)
        {
            var stop = await account(scan.ReadyRows(), scan.Account);
            if (stop != null)
                return (stop, false);

            if (budget.IsExhausted || !scan.Pages.TryPeek(out var page))
                break;
            try
            {
                await ReadArchivePage(scan, page, token);
            }
            catch (HttpRequestException ex)
                when (refreshOnMissingPage && IsArchiveMissing(ex.StatusCode))
            {
                return (null, true);
            }
        }
        return (null, false);
    }

    private async Task<SecArchiveRunResult> ProcessArchiveDocument(
        SecArchiveListingEntry row,
        string accession,
        string[] ciks,
        SecArchiveBudget budget,
        SecArchiveResumeState state,
        Func<
            SecArchiveListingEntry,
            ReadOnlyMemory<byte>,
            CancellationToken,
            ValueTask<bool>
        > acknowledgeStorage,
        CancellationToken token
    )
    {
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
            .Where(cik => ciks.Contains(cik, StringComparer.Ordinal))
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
                return await StoreArchiveDocument(
                    response,
                    row,
                    servingRow,
                    accession,
                    budget,
                    state,
                    acknowledgeStorage,
                    token
                );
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
        HttpResponseMessage response,
        SecArchiveListingEntry row,
        SecArchiveListingEntry servingRow,
        string accession,
        SecArchiveBudget budget,
        SecArchiveResumeState state,
        Func<
            SecArchiveListingEntry,
            ReadOnlyMemory<byte>,
            CancellationToken,
            ValueTask<bool>
        > acknowledgeStorage,
        CancellationToken token
    )
    {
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
        if (!await acknowledgeStorage(servingRow, body.Content, token))
            return new(Outcome.StorageUnacknowledged) { Accession = accession };

        state.Resolve(new(accession, ResolutionReason.Stored, servingRow));
        token.ThrowIfCancellationRequested();
        return null;
    }

    private static IReadOnlyList<Change> ReconcileArchiveListing(
        SecArchiveResumeState state,
        ArchiveListingScan fresh,
        IReadOnlyList<SecArchiveListingEntry> freshRows,
        SecArchiveSelection selection,
        HashSet<string> forms
    )
    {
        var before = state.Listing.ToDictionary(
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
                && ClassifyArchiveRow(oldRow.Filing, selection, forms)
                    is ArchiveEligibility.Eligible
                        or ArchiveEligibility.UnknownDateOrForm
            )
                state.MissingAccessions.Add(accession);

            changes.Add(new(accession, oldRow, newRow));
        }
        return changes;
    }

    private static SecArchiveRunResult WithArchiveIssues(
        SecArchiveRunResult result,
        SecArchiveResumeState state,
        SecArchiveSelection selection,
        HashSet<string> forms
    ) =>
        result with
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
                    (state.Listing ?? [])
                        .Where(row =>
                            ClassifyArchiveRow(row.Filing, selection, forms)
                            == ArchiveEligibility.UnknownDateOrForm
                        )
                        .Where(row =>
                            !IsHeldOrTombstoned(
                                state.GetResolution(ArchiveListingKey(row.Filing.AccessionNumber))
                            )
                        )
                        .Select(row =>
                            $"Missing filing date or form: {row.Cik}/{row.Filing.AccessionNumber}"
                        )
                        .Order(StringComparer.Ordinal)
                )
                .ToArray(),
        };

    private static ResolutionReason? GetArchiveSkipReason(
        SecArchiveListingEntry row,
        SecArchiveSelection selection,
        HashSet<string> forms
    ) =>
        ClassifyArchiveRow(row.Filing, selection, forms) switch
        {
            ArchiveEligibility.ExcludedForm => ResolutionReason.ExcludedForm,
            ArchiveEligibility.UnknownDateOrForm => ResolutionReason.UnknownDateOrForm,
            _ => CanonicalArchiveAccession(row.Filing.AccessionNumber) == null
                ? ResolutionReason.InvalidAccession
                : null,
        };

    private static bool IsResolved(Resolution resolution, SecArchiveListingEntry row, int maxBytes)
    {
        if (resolution == null)
            return false;
        if (IsHeldOrTombstoned(resolution))
            return true;
        if (!SameArchiveEntry(resolution.Entry, row))
            return false;
        return resolution.Reason
                is ResolutionReason.DocumentMissing
                    or ResolutionReason.InvalidAccession
                    or ResolutionReason.ExcludedForm
                    or ResolutionReason.UnknownDateOrForm
            || resolution.SizeEvidenceBytes > maxBytes;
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
