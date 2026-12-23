using Equibles.CommonStocks.Data.Helpers;
using Equibles.Integrations.Sec;
using Equibles.Integrations.Sec.Contracts;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Contracts;
using Equibles.Sec.HostedService.Models;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using static Equibles.Integrations.Sec.Models.SecArchiveCheckpoint;
using static Equibles.Integrations.Sec.Models.SecArchiveRunResult;
using static Equibles.Sec.HostedService.Models.SecArchiveSliceResult;

namespace Equibles.Sec.HostedService.Services;

public sealed partial class SecArchiveStorage
{
    /// <summary>
    /// Advances one durable selection by one slice: waits for live work to leave room, claims the
    /// selection, continues its listing and documents where the last slice stopped, and records
    /// what that proves. It never touches the full-sync stamp, the live retry records or the
    /// issuer. A selection becomes <see cref="SecArchivePhase.Verified"/> only after a fresh
    /// listing and a look at the committed content, never because its cursor reached the end.
    /// </summary>
    public async Task<SecArchiveSliceResult> RunSlice(
        SecArchiveSliceRequest request,
        CancellationToken token = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Selection);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.CallerScope);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SelectionKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxNotifications);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(request.LeaseDuration, TimeSpan.Zero);
        var selection = request.Selection.Normalize();
        if (selection.Ciks.Count != 1)
            throw new ArgumentException("A slice selection has exactly one CIK", nameof(request));
        if (selection.Forms.Any(form => SecArchiveDocumentStore.GetDocumentType(form) == null))
            throw new ArgumentException("A selected form has no document type", nameof(request));

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var signal = services.GetRequiredService<ISecArchiveWorkSignal>();
        await signal.WaitUntilAvailableAsync(token);
        using var permit = signal.TryEnterArchive(selection.Ciks.Single(), request.LongestPause);
        if (permit == null)
            return new(SliceStatus.Yielded);

        var progress = services.GetRequiredService<SecArchiveProgressRepository>();
        var claim = await Claim(progress, request, selection, token);
        if (claim == null)
            return new(SliceStatus.NotClaimed);

        var slice = new Slice(this, progress, claim, request with { Selection = selection });
        try
        {
            return await slice.Run(
                services.GetRequiredService<ISecEdgarArchiveSliceEnumerator>(),
                permit,
                token
            );
        }
        catch (LeaseLostException)
        {
            return new(SliceStatus.LeaseLost);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            await slice.Free();
            throw;
        }
        catch (Exception ex)
        {
            services
                .GetRequiredService<ILogger<SecArchiveStorage>>()
                .LogError(
                    ex,
                    "SEC archive slice {CallerScope}/{SelectionKey} failed",
                    request.CallerScope,
                    request.SelectionKey
                );
            return await slice.Fail();
        }
    }

    private static async Task<SecArchiveProgress> Claim(
        SecArchiveProgressRepository progress,
        SecArchiveSliceRequest request,
        SecArchiveSelection selection,
        CancellationToken token
    )
    {
        var row = new SecArchiveProgress
        {
            CallerScope = request.CallerScope,
            SelectionKey = request.SelectionKey,
            Cik = CikNormalizer.Canonicalize(selection.Ciks.Single()),
            SelectionVersion = selection.FilterVersion,
            SelectionDigest = selection.Digest(),
            FiledFrom = selection.FiledFrom,
            FiledThrough = selection.FiledThrough,
        };
        var now = DateTime.UtcNow;
        var claim = await progress.TryClaim(
            row,
            Guid.NewGuid(),
            now,
            now + request.LeaseDuration,
            request.Reopen,
            token
        );
        if (claim != null)
            return claim;

        var recorded = await progress
            .GetAll()
            .AsNoTracking()
            .Where(r => r.CallerScope == row.CallerScope && r.SelectionKey == row.SelectionKey)
            .Select(r => r.SelectionDigest)
            .SingleAsync(token);
        return recorded == row.SelectionDigest
            ? null
            : throw new ArgumentException(
                "The selection key already records another selection",
                nameof(request)
            );
    }

    private sealed class LeaseLostException()
        : Exception("Another worker has claimed the SEC archive selection");

    /// <summary>One claimed slice: the storage its enumeration writes to and the claim it holds.</summary>
    private sealed class Slice(
        SecArchiveStorage storage,
        SecArchiveProgressRepository progress,
        SecArchiveProgress claim,
        SecArchiveSliceRequest request
    ) : ISecArchiveSliceStorage
    {
        private readonly Guid _lease = claim.LeaseToken.Value;
        private readonly HashSet<string> _ciks = request
            .Selection.Ciks.Select(RequireFilerCik)
            .ToHashSet(StringComparer.Ordinal);
        private int _gaps = claim.UnresolvedCount;

        // A listing already verified is only looked at again, without a request, until reopened.
        private readonly bool _settled =
            !request.Reopen
            && claim.Phase
                is SecArchivePhase.EnumeratedWithGaps
                    or SecArchivePhase.AwaitingChunks
                    or SecArchivePhase.Verified;

        public async Task<SecArchiveSliceResult> Run(
            ISecEdgarArchiveSliceEnumerator enumerator,
            ISecArchiveRequestGate gate,
            CancellationToken token
        )
        {
            var saved = SecArchiveCheckpointSerializer.Deserialize(claim.Checkpoint);
            var state = new SecArchiveResumeState(request.Reopen ? Reopen(saved) : saved);
            var enumeration = _settled
                ? null
                : await enumerator.EnumerateArchiveSlice(
                    request.Selection,
                    request.Options with
                    {
                        Gate = gate,
                    },
                    state,
                    this,
                    token
                );
            var checkpoint = state.GetCheckpoint();
            var notifications = await Replay(checkpoint, token);

            var listed =
                _settled
                || enumeration.Result.Status is Outcome.Complete or Outcome.ListingIncomplete;
            var verification = listed
                ? await storage.VerifyStorage(request.Selection, checkpoint, token)
                : null;
            var (phase, next) = listed
                ? Conclude(checkpoint, verification, notifications)
                : (SecArchivePhase.Enumerating, DateTime.UtcNow);
            var yielded = enumeration?.Result.Status == Outcome.Yielded;
            await Release(
                phase,
                next,
                yielded ? claim.ConsecutiveFailures : 0,
                verification,
                token
            );
            return new(yielded ? SliceStatus.Yielded : SliceStatus.Advanced)
            {
                Phase = phase,
                NextAttemptAt = next,
                Enumeration = enumeration,
                Storage = verification,
                Notifications = notifications,
            };
        }

        public async Task<IReadOnlyDictionary<string, SecArchiveStoreOutcome>> FindKnown(
            IReadOnlyList<SecArchiveListingEntry> entries,
            CancellationToken token
        )
        {
            await using var scope = storage.NewScope();
            var store = scope.ServiceProvider.GetRequiredService<SecArchiveDocumentStore>();
            var known = (await store.FindStored(entries, _ciks, token)).ToDictionary(
                accession => accession,
                _ => SecArchiveStoreOutcome.AlreadyHeld,
                StringComparer.Ordinal
            );
            foreach (var accession in await store.FindAssociated(entries, _ciks, token))
                known.TryAdd(accession, SecArchiveStoreOutcome.AssociationOnly);
            return known;
        }

        public async ValueTask<SecArchiveStoreOutcome> Store(
            SecArchiveListingEntry entry,
            ReadOnlyMemory<byte> submission,
            CancellationToken token
        )
        {
            try
            {
                var result = await storage.StoreAndNotify(
                    entry,
                    submission,
                    _ciks,
                    recordParties: true,
                    token
                );
                return result.Outcome;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                await using var scope = storage.NewScope();
                scope
                    .ServiceProvider.GetRequiredService<ILogger<SecArchiveStorage>>()
                    .LogWarning(
                        ex,
                        "Archive submission {Accession} was not stored",
                        entry.Filing.AccessionNumber
                    );
                return SecArchiveStoreOutcome.RetryableFailure;
            }
        }

        public async Task SaveCheckpoint(SecArchiveCheckpoint checkpoint, CancellationToken token)
        {
            var text = SecArchiveCheckpointSerializer.Serialize(checkpoint);
            var gaps = checkpoint.Gaps().Count();
            var now = DateTime.UtcNow;
            var expires = now + request.LeaseDuration;
            RequireLease(
                gaps == _gaps
                    ? await progress.SaveCheckpoint(_lease, text, now, expires, token)
                    : await progress.RecordGap(_lease, text, gaps, now, expires, token)
            );
            _gaps = gaps;
        }

        /// <summary>Frees the claim of a slice that was stopped, with the work still due.</summary>
        public Task Free() =>
            progress.ReleaseClaim(
                _lease,
                _settled ? claim.Phase : SecArchivePhase.Enumerating,
                DateTime.UtcNow,
                claim.ConsecutiveFailures,
                null,
                CancellationToken.None
            );

        public async Task<SecArchiveSliceResult> Fail()
        {
            var failures = claim.ConsecutiveFailures + 1;
            var next = DateTime.UtcNow + request.Options.Retry.DelayAfter(failures);
            var phase = _settled ? claim.Phase : SecArchivePhase.RetryDue;
            return await progress.ReleaseClaim(
                _lease,
                phase,
                next,
                failures,
                null,
                CancellationToken.None
            )
                ? new(SliceStatus.Failed) { Phase = phase, NextAttemptAt = next }
                : new(SliceStatus.LeaseLost);
        }

        // Gaps judged by size stay: a larger budget reopens them by itself. The rest may have
        // been answered since, by a new issuer or a served document.
        private static SecArchiveCheckpoint Reopen(SecArchiveCheckpoint saved) =>
            saved == null
                ? null
                : saved with
                {
                    Resolutions = saved
                        .Resolutions.Where(row =>
                            row.Reason
                                is not (
                                    ResolutionReason.DocumentMissing
                                    or ResolutionReason.OwnershipConflict
                                    or ResolutionReason.UnresolvedIssuer
                                    or ResolutionReason.HeldWithoutContent
                                    or ResolutionReason.InvalidContent
                                    or ResolutionReason.RetryableFailure
                                )
                        )
                        .ToArray(),
                    MissingLocators = [],
                };

        private Task<SecArchiveReplayResult> Replay(
            SecArchiveCheckpoint checkpoint,
            CancellationToken token
        )
        {
            var held = checkpoint
                .Resolutions.Where(row =>
                    row.Reason is ResolutionReason.Stored or ResolutionReason.AlreadyHeld
                )
                .Select(row => row.Accession)
                .ToArray();
            return storage.Resend(request.Selection, request.MaxNotifications, held, token);
        }

        private (SecArchivePhase Phase, DateTime? Next) Conclude(
            SecArchiveCheckpoint checkpoint,
            SecArchiveStorageVerification verification,
            SecArchiveReplayResult notifications
        )
        {
            var now = DateTime.UtcNow;
            // Content that vanished, or a filing nothing was recorded for yet, is work and no gap.
            var explained = checkpoint
                .Gaps()
                .Select(gap => gap.Accession)
                .Concat(checkpoint.MissingAccessions)
                .ToHashSet(StringComparer.Ordinal);
            if (!verification.UnresolvedAccessions.All(explained.Contains))
                return (SecArchivePhase.Enumerating, now);

            // A failure whose row has left the listing has nothing to try again.
            var listed = (checkpoint.Listing ?? [])
                .Select(row => SecEdgarClient.CanonicalArchiveAccession(row.Filing.AccessionNumber))
                .ToHashSet(StringComparer.Ordinal);
            var retry = checkpoint
                .Gaps()
                .Where(gap => listed.Contains(gap.Accession))
                .Min(gap => gap.RetryAt);
            if (retry != null)
                return (SecArchivePhase.RetryDue, retry);

            var awaitsChunks = verification.AwaitingChunksAccessions.Count > 0;
            DateTime? next = awaitsChunks ? now + request.ChunkCheckDelay : null;
            if (notifications.Failed > 0)
                next = Earlier(next, now + request.Options.Retry.FirstDelay);
            else if (notifications.Examined == request.MaxNotifications)
                next = now;

            if (verification.UnresolvedAccessions.Count > 0 || checkpoint.ListingIssues.Count > 0)
                return (SecArchivePhase.EnumeratedWithGaps, next);
            return (awaitsChunks ? SecArchivePhase.AwaitingChunks : SecArchivePhase.Verified, next);
        }

        private static DateTime Earlier(DateTime? first, DateTime second) =>
            first < second ? first.Value : second;

        private async Task Release(
            SecArchivePhase phase,
            DateTime? next,
            int consecutiveFailures,
            SecArchiveStorageVerification verification,
            CancellationToken token
        )
        {
            var coverage =
                verification == null
                    ? null
                    : new SecArchiveCoverage(
                        verification.SelectedAccessions.Count,
                        verification.StoredAccessions.Count,
                        verification.AssociationOnlyAccessions.Count,
                        verification.UnresolvedAccessions.Count,
                        verification.AwaitingChunksAccessions.Count
                    );
            if (phase == SecArchivePhase.Verified)
                RequireLease(await progress.MarkVerified(_lease, coverage, DateTime.UtcNow, token));
            RequireLease(
                await progress.ReleaseClaim(
                    _lease,
                    phase,
                    next,
                    consecutiveFailures,
                    coverage,
                    token
                )
            );
        }

        private static void RequireLease(bool held)
        {
            if (!held)
                throw new LeaseLostException();
        }
    }

    private AsyncServiceScope NewScope() => scopes.CreateAsyncScope();

    private Task<SecArchiveReplayResult> Resend(
        SecArchiveSelection selection,
        int limit,
        string[] accessions,
        CancellationToken token
    ) => sender.ReplayPending(selection, limit, accessions, null, token);
}
