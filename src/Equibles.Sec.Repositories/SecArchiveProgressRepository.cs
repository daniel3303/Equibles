using Equibles.Data;
using Equibles.Sec.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace Equibles.Sec.Repositories;

/// <summary>
/// Leased progress rows. Every write names the lease it was granted and answers false when another
/// writer has since claimed the row, so a worker that outlived its lease cannot overwrite newer
/// progress. Each write is one statement: no transaction stays open while SEC is read.
/// </summary>
public class SecArchiveProgressRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<SecArchiveProgress>(dbContext)
{
    /// <summary>Selections of a scope that are due and unclaimed, for the host to order.</summary>
    public IQueryable<SecArchiveProgress> GetDue(string callerScope, DateTime now) =>
        GetAll()
            .Where(row =>
                row.CallerScope == callerScope
                && row.NextAttemptAt <= now
                && (row.LeaseToken == null || row.LeaseExpiresAt <= now)
            );

    /// <summary>
    /// Registers the selection on first use, then claims it when it is due and no live lease holds
    /// it; null otherwise. <paramref name="evenIfNotDue"/> ignores the schedule, never a lease.
    /// </summary>
    public async Task<SecArchiveProgress> TryClaim(
        SecArchiveProgress selection,
        Guid lease,
        DateTime now,
        DateTime leaseExpiresAt,
        bool evenIfNotDue,
        CancellationToken token
    )
    {
        var phase = nameof(SecArchivePhase.Enumerating);
        await DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "SecArchiveProgress" (
                "Id", "CallerScope", "SelectionKey", "Cik", "SelectionVersion", "SelectionDigest",
                "FiledFrom", "FiledThrough", "Phase", "NextAttemptAt", "ConsecutiveFailures",
                "SelectedCount", "VerifiedCount", "AssociationOnlyCount", "UnresolvedCount",
                "AwaitingChunksCount"
            )
            VALUES (
                {selection.Id}, {selection.CallerScope}, {selection.SelectionKey}, {selection.Cik},
                {selection.SelectionVersion}, {selection.SelectionDigest}, {selection.FiledFrom},
                {selection.FiledThrough}, {phase}, {now}, 0, 0, 0, 0, 0, 0
            )
            ON CONFLICT ("CallerScope", "SelectionKey") DO NOTHING
            """,
            token
        );

        var claimed = await GetAll()
            .Where(row =>
                row.CallerScope == selection.CallerScope
                && row.SelectionKey == selection.SelectionKey
                && row.SelectionVersion == selection.SelectionVersion
                && row.SelectionDigest == selection.SelectionDigest
                && (evenIfNotDue || row.NextAttemptAt <= now)
                && (row.LeaseToken == null || row.LeaseExpiresAt <= now)
            )
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(row => row.LeaseToken, lease)
                        .SetProperty(row => row.LeaseExpiresAt, leaseExpiresAt),
                token
            );
        return claimed == 0
            ? null
            : await GetAll().AsNoTracking().SingleOrDefaultAsync(r => r.LeaseToken == lease, token);
    }

    /// <summary>
    /// Makes a settled selection work again, due at once. Call it in the transaction that claimed
    /// the row, so a worker that dies right after leaves work another one picks up, never a
    /// settled phase over an unfinished listing.
    /// </summary>
    public Task<bool> Reopen(
        Guid lease,
        string checkpoint,
        int gaps,
        DateTime now,
        CancellationToken token
    ) =>
        Write(
            lease,
            set =>
                set.SetProperty(row => row.Checkpoint, checkpoint)
                    .SetProperty(row => row.UnresolvedCount, gaps)
                    .SetProperty(row => row.Phase, SecArchivePhase.Enumerating)
                    .SetProperty(row => row.NextAttemptAt, now),
            token
        );

    /// <summary>Saves the checkpoint and extends the lease.</summary>
    public Task<bool> SaveCheckpoint(
        Guid lease,
        string checkpoint,
        DateTime now,
        DateTime leaseExpiresAt,
        CancellationToken token
    ) =>
        Write(
            lease,
            set =>
                set.SetProperty(row => row.Checkpoint, checkpoint)
                    .SetProperty(row => row.LastProgressAt, now)
                    .SetProperty(row => row.LeaseExpiresAt, leaseExpiresAt),
            token
        );

    /// <summary>
    /// Saves a checkpoint whose ledger names a new gap together with the number of gaps, so a
    /// selection that is still being read already shows them.
    /// </summary>
    public Task<bool> RecordGap(
        Guid lease,
        string checkpoint,
        int gaps,
        DateTime now,
        DateTime leaseExpiresAt,
        CancellationToken token
    ) =>
        Write(
            lease,
            set =>
                set.SetProperty(row => row.Checkpoint, checkpoint)
                    .SetProperty(row => row.UnresolvedCount, gaps)
                    .SetProperty(row => row.LastProgressAt, now)
                    .SetProperty(row => row.LeaseExpiresAt, leaseExpiresAt),
            token
        );

    /// <summary>Records that every selected filing's content was just proven held and searchable.</summary>
    public Task<bool> MarkVerified(
        Guid lease,
        SecArchiveCoverage coverage,
        DateTime now,
        CancellationToken token
    ) =>
        Write(
            lease,
            set =>
                set.SetProperty(row => row.Phase, SecArchivePhase.Verified)
                    .SetProperty(row => row.LastVerifiedAt, now)
                    .SetProperty(row => row.SelectedCount, coverage.Selected)
                    .SetProperty(row => row.VerifiedCount, coverage.Verified)
                    .SetProperty(row => row.AssociationOnlyCount, coverage.AssociationOnly)
                    .SetProperty(row => row.UnresolvedCount, coverage.Unresolved)
                    .SetProperty(row => row.AwaitingChunksCount, coverage.AwaitingChunks),
            token
        );

    /// <summary>
    /// Frees the row with the phase the slice reached and the next time it is due. A null
    /// <paramref name="coverage"/> keeps the recorded counts.
    /// </summary>
    public Task<bool> ReleaseClaim(
        Guid lease,
        SecArchivePhase phase,
        DateTime? nextAttemptAt,
        int consecutiveFailures,
        SecArchiveCoverage coverage,
        CancellationToken token
    ) =>
        Write(
            lease,
            set =>
            {
                set.SetProperty(row => row.Phase, phase)
                    .SetProperty(row => row.NextAttemptAt, nextAttemptAt)
                    .SetProperty(row => row.ConsecutiveFailures, consecutiveFailures)
                    .SetProperty(row => row.LeaseToken, (Guid?)null)
                    .SetProperty(row => row.LeaseExpiresAt, (DateTime?)null);
                if (coverage == null)
                    return;
                set.SetProperty(row => row.SelectedCount, coverage.Selected)
                    .SetProperty(row => row.VerifiedCount, coverage.Verified)
                    .SetProperty(row => row.AssociationOnlyCount, coverage.AssociationOnly)
                    .SetProperty(row => row.UnresolvedCount, coverage.Unresolved)
                    .SetProperty(row => row.AwaitingChunksCount, coverage.AwaitingChunks);
            },
            token
        );

    private async Task<bool> Write(
        Guid lease,
        Action<UpdateSettersBuilder<SecArchiveProgress>> set,
        CancellationToken token
    ) => await GetAll().Where(row => row.LeaseToken == lease).ExecuteUpdateAsync(set, token) == 1;
}
