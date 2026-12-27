using System.Text.Json;
using Equibles.Data;
using Equibles.Finra.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Equibles.Finra.Repositories;

public class FinraDailyListRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<FinraDailyListHead>(dbContext)
{
    public async Task<FinraDailyListHead> Read(
        string scopeHash,
        CancellationToken cancellationToken
    ) => (await Read([scopeHash], cancellationToken)).SingleOrDefault();

    public Task<List<FinraDailyListHead>> Read(
        string[] scopes,
        CancellationToken cancellationToken
    ) =>
        WithEvidence()
            .Where(head => scopes.Contains(head.ScopeHash))
            .ToListAsync(cancellationToken);

    private IQueryable<FinraDailyListHead> WithEvidence() =>
        GetAll()
            .AsNoTracking()
            .Include(head => head.Snapshot)
                .ThenInclude(snapshot => snapshot.Entries)
            .AsSingleQuery();

    public static HashSet<FinraDailyListObservation> Pending(FinraDailyListHead head) =>
        head?.PendingReconciliationsJson is { } json
            ? JsonSerializer.Deserialize<HashSet<FinraDailyListObservation>>(json)
            : [];

    public async Task Withhold(string scope, DateTimeOffset evidenceAt, bool onlyCertified = false)
    {
        await using var transaction = await Lock(CancellationToken.None);
        if (!onlyCertified)
            await EnsureHead(scope, evidenceAt, CancellationToken.None);

        await GetAll()
            .Where(head =>
                head.ScopeHash == scope
                && (!onlyCertified || head.State == FinraDailyListState.Complete)
            )
            .ExecuteUpdateAsync(setters =>
                setters
                    .SetProperty(head => head.Generation, head => head.Generation + 1)
                    .SetProperty(head => head.State, FinraDailyListState.Disputed)
                    .SetProperty(head => head.VerifiedThrough, (DateOnly?)null)
                    .SetProperty(
                        head => head.UpdatedAt,
                        head => head.UpdatedAt > evidenceAt ? head.UpdatedAt : evidenceAt
                    )
            );
        await transaction.CommitAsync();
    }

    /// <summary>
    /// Records contrary observations against the heads current under the same lock as publication.
    /// Advancing the archive generation fences captures that started before the dispute.
    /// </summary>
    public async Task<(long Archive, long Scope)?> Observe(
        string scope,
        (long Archive, long Scope)? expected,
        IReadOnlyDictionary<string, FinraDailyListObservedRow> observed,
        string[] coveredAliases,
        DateOnly? from,
        DateOnly? through,
        IReadOnlySet<FinraDailyListObservation> reconciled,
        DateTimeOffset evidenceAt,
        bool retainForClosure = false
    )
    {
        await using var transaction = await Lock(CancellationToken.None);
        var position = await Position(scope, CancellationToken.None);
        var keys = observed.Keys.ToArray();
        DateOnly? firstObserved =
            keys.Length > 0 ? observed.Values.Min(row => row.CalendarDay) : null;
        DateOnly? lastObserved =
            keys.Length > 0 ? observed.Values.Max(row => row.CalendarDay) : null;
        var affected = await GetAll()
            .AsNoTracking()
            .Where(head =>
                head.ScopeHash != FinraDailyListScope.Archive
                && head.SnapshotId != null
                && (
                    head.Snapshot.FromDate <= lastObserved
                        && head.Snapshot.ThroughDate >= firstObserved
                    || head.Snapshot.FromDate <= through && head.Snapshot.ThroughDate >= from
                    || head.Snapshot.Entries.Any(entry => keys.Contains(entry.OtcDailyListId))
                )
            )
            .Select(head => new
            {
                head.ScopeHash,
                head.Snapshot.FromDate,
                head.Snapshot.ThroughDate,
                head.Snapshot.PageManifestJson,
                Entries = head
                    .Snapshot.Entries.Where(entry =>
                        keys.Contains(entry.OtcDailyListId)
                        || coveredAliases.Contains(entry.OldSymbol)
                        || coveredAliases.Contains(entry.NewSymbol)
                    )
                    .Select(entry => new FinraDailyListObservedRow(
                        entry.OtcDailyListId,
                        entry.PayloadDigest,
                        entry.CalendarDay,
                        entry.OldSymbol,
                        entry.NewSymbol
                    ))
                    .ToList(),
            })
            .AsSingleQuery()
            .ToListAsync();
        var byAlias = observed
            .Values.SelectMany(row =>
                new[] { (Alias: row.OldSymbol, Row: row), (Alias: row.NewSymbol, Row: row) }
            )
            .Where(item => !string.IsNullOrWhiteSpace(item.Alias))
            .ToLookup(item => item.Alias, item => item.Row, StringComparer.Ordinal);
        var rootsByScope = byAlias.ToDictionary(
            group => FinraDailyListScope.Connected(group.Key),
            group => group.Key,
            StringComparer.Ordinal
        );

        var disputes = new Dictionary<string, HashSet<FinraDailyListObservation>>(
            StringComparer.Ordinal
        );
        foreach (var head in affected)
        {
            var known = head.Entries.ToDictionary(entry => entry.SourceId, StringComparer.Ordinal);
            var aliases = FinraDailyListScope
                .ReadConnectedAliases(head.PageManifestJson)
                .ToHashSet(StringComparer.Ordinal);
            if (rootsByScope.TryGetValue(head.ScopeHash, out var root))
                aliases.Add(root);

            foreach (var entry in known.Values)
            {
                var old = new FinraDailyListObservation(entry.SourceId, entry.PayloadDigest);
                var contrary = observed.TryGetValue(entry.SourceId, out var seen)
                    ? seen.PayloadDigest != entry.PayloadDigest
                    : InRange(entry.CalendarDay, from, through)
                        && InRange(entry.CalendarDay, head.FromDate, head.ThroughDate);
                if (!contrary)
                    continue;

                // Rows eligible for absence were selected by an attested alias on either side.
                // Reconciliation can clear the replacement's own scope after it commits.
                AddDispute(head.ScopeHash, old);
                if (scope != FinraDailyListScope.Archive && !reconciled.Contains(old))
                    AddDispute(scope, old);
            }

            // A late response for this scope cannot introduce a new ID into a newer
            // capture of the same scope. Other attested scopes still need the positive observation.
            if (
                head.ScopeHash == scope
                && expected is { } started
                && position.Scope != started.Scope
            )
                continue;

            foreach (
                var added in aliases
                    .SelectMany(alias => byAlias[alias])
                    .DistinctBy(row => row.SourceId)
                    .Where(row =>
                        InRange(row.CalendarDay, head.FromDate, head.ThroughDate)
                        && !known.ContainsKey(row.SourceId)
                    )
            )
            {
                // A positive observation contradicts a prior omission. An attested replacement
                // can account for it by including this exact observation.
                AddDispute(
                    head.ScopeHash,
                    new(added.SourceId, added.PayloadDigest, MissingFromCapture: true)
                );
            }
        }

        if (retainForClosure && position == expected)
        {
            var prior = affected.Find(head => head.ScopeHash == scope);
            var priorRows = prior?.Entries.ToDictionary(
                row => row.SourceId,
                StringComparer.Ordinal
            );
            foreach (
                var witness in observed.Values.Where(row =>
                    priorRows?.GetValueOrDefault(row.SourceId)?.PayloadDigest != row.PayloadDigest
                )
            )
            {
                AddDispute(scope, Presence(witness));
            }
        }

        var advanced = false;
        foreach (var (affectedScope, observations) in disputes)
        {
            var head = await GetAll()
                .AsNoTracking()
                .SingleOrDefaultAsync(row => row.ScopeHash == affectedScope);
            var previous = Pending(head);
            var pending = CombineWitnesses(previous.Concat(observations));
            if (pending.SetEquals(previous) && head?.State == FinraDailyListState.Disputed)
                continue;

            await EnsureHead(affectedScope, evidenceAt, CancellationToken.None);
            await GetAll()
                .Where(row => row.ScopeHash == affectedScope)
                .ExecuteUpdateAsync(setters =>
                    setters
                        .SetProperty(row => row.Generation, row => row.Generation + 1)
                        .SetProperty(row => row.State, FinraDailyListState.Disputed)
                        .SetProperty(row => row.VerifiedThrough, (DateOnly?)null)
                        .SetProperty(
                            row => row.PendingReconciliationsJson,
                            JsonSerializer.Serialize(pending)
                        )
                        .SetProperty(
                            row => row.UpdatedAt,
                            row => row.UpdatedAt > evidenceAt ? row.UpdatedAt : evidenceAt
                        )
                );
            advanced = true;
        }

        if (advanced)
            await AdvanceArchive(evidenceAt, CancellationToken.None);

        (long Archive, long Scope)? next =
            position == expected ? await Position(scope, CancellationToken.None) : null;
        await transaction.CommitAsync();
        return next;

        void AddDispute(string affectedScope, FinraDailyListObservation observation)
        {
            if (!disputes.TryGetValue(affectedScope, out var set))
                disputes[affectedScope] = set = [];
            set.Add(observation);
        }
    }

    private static bool InRange(DateOnly day, DateOnly? from, DateOnly? through) =>
        from <= day && day <= through;

    public async Task<(long Archive, long Scope)> Position(
        string scope,
        CancellationToken cancellationToken
    )
    {
        var generations = await GetAll()
            .AsNoTracking()
            .Where(head => head.ScopeHash == scope || head.ScopeHash == FinraDailyListScope.Archive)
            .ToDictionaryAsync(head => head.ScopeHash, head => head.Generation, cancellationToken);
        return (
            generations.GetValueOrDefault(FinraDailyListScope.Archive),
            generations.GetValueOrDefault(scope)
        );
    }

    public async Task<bool> TryPublish(
        (long Archive, long Scope) expected,
        FinraDailyListSnapshot snapshot,
        IReadOnlySet<FinraDailyListObservation> reconciled,
        CancellationToken cancellationToken
    )
    {
        if (
            snapshot.State == FinraDailyListState.Complete
            && (
                snapshot.ScopeHash == FinraDailyListScope.Archive
                || !snapshot.FromDate.HasValue
                || !snapshot.ThroughDate.HasValue
                || snapshot.FromDate > snapshot.ThroughDate
                || snapshot.SourceTotal != snapshot.ReceivedTotal
                || snapshot.ReceivedTotal != snapshot.Entries.Count
            )
        )
            throw new ArgumentException(
                "Verified coverage requires bounded, reconciled connected evidence.",
                nameof(snapshot)
            );

        await using var transaction = await Lock(cancellationToken);
        if (await Position(snapshot.ScopeHash, cancellationToken) != expected)
            return false;

        var head = await Read(snapshot.ScopeHash, cancellationToken);
        if (head?.UpdatedAt > snapshot.RetrievedAt)
            return false;

        var pending = Pending(head);
        if (snapshot.State == FinraDailyListState.Complete)
        {
            var included = snapshot
                .Entries.Where(entry =>
                    InRange(entry.CalendarDay, snapshot.FromDate, snapshot.ThroughDate)
                )
                .Select(entry => new FinraDailyListObservation(
                    entry.OtcDailyListId,
                    entry.PayloadDigest
                ))
                .ToHashSet();
            var acknowledged = FinraDailyListScope
                .ReadArchiveReconciliations(head?.Snapshot?.PageManifestJson)
                .Select(observation => observation.Key())
                .ToHashSet();
            acknowledged.UnionWith(reconciled);
            var archived = await ArchiveWitnesses(snapshot, cancellationToken);
            pending = CombineWitnesses(
                pending.Concat(
                    archived
                        .Select(Presence)
                        .Where(observation =>
                            !included.Contains(observation.Key())
                            && !acknowledged.Contains(observation.Key())
                        )
                )
            );
            pending.RemoveWhere(observation =>
                reconciled.Contains(observation.Key())
                || observation.MissingFromCapture && included.Contains(observation.Key())
            );
        }

        if (
            pending.Any(observation =>
                observation.Witness is not { } witness
                || InRange(witness.CalendarDay, snapshot.FromDate, snapshot.ThroughDate)
            )
        )
            snapshot.State = FinraDailyListState.Disputed;
        if (
            head is { Snapshot: { } current }
            && current.Digest == snapshot.Digest
            && head.State == snapshot.State
            && Pending(head).SetEquals(pending)
        )
            return true;

        var through = snapshot.State == FinraDailyListState.Complete ? snapshot.ThroughDate : null;
        var pendingJson = pending.Count > 0 ? JsonSerializer.Serialize(pending) : null;
        await EnsureHead(snapshot.ScopeHash, snapshot.RetrievedAt, cancellationToken);
        var existingId =
            snapshot.State == FinraDailyListState.Complete
                ? await DbContext
                    .Set<FinraDailyListSnapshot>()
                    .Where(row =>
                        row.ScopeHash == snapshot.ScopeHash
                        && row.Digest == snapshot.Digest
                        && row.Revision == snapshot.Revision
                        && row.State == FinraDailyListState.Complete
                    )
                    .Select(row => (Guid?)row.Id)
                    .SingleOrDefaultAsync(cancellationToken)
                : null;
        try
        {
            if (existingId == null)
            {
                DbContext.Set<FinraDailyListSnapshot>().Add(snapshot);
                await DbContext.SaveChangesAsync(cancellationToken);
            }

            await GetAll()
                .Where(row => row.ScopeHash == snapshot.ScopeHash)
                .ExecuteUpdateAsync(
                    setters =>
                        setters
                            .SetProperty(row => row.SnapshotId, existingId ?? snapshot.Id)
                            .SetProperty(row => row.Generation, row => row.Generation + 1)
                            .SetProperty(row => row.State, snapshot.State)
                            .SetProperty(row => row.VerifiedThrough, through)
                            .SetProperty(row => row.PendingReconciliationsJson, pendingJson)
                            .SetProperty(row => row.UpdatedAt, snapshot.RetrievedAt),
                    cancellationToken
                );
            // Publication changes the evidence a concurrent capture must reconcile, even
            // when its connected scope differs from this one.
            if (snapshot.ScopeHash != FinraDailyListScope.Archive)
                await AdvanceArchive(snapshot.RetrievedAt, cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        finally
        {
            if (existingId == null)
            {
                foreach (var entry in snapshot.Entries)
                    DbContext.Entry(entry).State = EntityState.Detached;
                DbContext.Entry(snapshot).State = EntityState.Detached;
            }
        }
    }

    private static FinraDailyListObservation Presence(FinraDailyListObservedRow row) =>
        new(row.SourceId, row.PayloadDigest, MissingFromCapture: true, Witness: row);

    private static HashSet<FinraDailyListObservation> CombineWitnesses(
        IEnumerable<FinraDailyListObservation> observations
    ) =>
        observations
            .GroupBy(observation =>
                (observation.SourceId, observation.PayloadDigest, observation.MissingFromCapture)
            )
            .Select(group =>
                group.FirstOrDefault(observation => observation.Witness != null) ?? group.First()
            )
            .ToHashSet();

    private Task<List<FinraDailyListObservedRow>> ArchiveWitnesses(
        FinraDailyListSnapshot connected,
        CancellationToken cancellationToken
    )
    {
        var aliases = FinraDailyListScope.ReadConnectedAliases(connected.PageManifestJson);
        var ids = connected.Entries.Select(entry => entry.OtcDailyListId).ToArray();
        // Archived pages contribute only records actually seen. They supply no date
        // attestation, and a later archive capture may omit a record from an earlier one.
        return DbContext
            .Set<FinraDailyListSnapshot>()
            .AsNoTracking()
            .Where(snapshot => snapshot.ScopeHash == FinraDailyListScope.Archive)
            .SelectMany(snapshot => snapshot.Entries)
            .Where(entry =>
                entry.CalendarDay >= connected.FromDate
                && entry.CalendarDay <= connected.ThroughDate
                && (
                    ids.Contains(entry.OtcDailyListId)
                    || aliases.Contains(entry.OldSymbol)
                    || aliases.Contains(entry.NewSymbol)
                )
            )
            .Select(entry => new FinraDailyListObservedRow(
                entry.OtcDailyListId,
                entry.PayloadDigest,
                entry.CalendarDay,
                entry.OldSymbol,
                entry.NewSymbol
            ))
            .Distinct()
            .ToListAsync(cancellationToken);
    }

    private async Task AdvanceArchive(
        DateTimeOffset evidenceAt,
        CancellationToken cancellationToken
    )
    {
        await EnsureHead(FinraDailyListScope.Archive, evidenceAt, cancellationToken);
        await GetAll()
            .Where(row => row.ScopeHash == FinraDailyListScope.Archive)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(row => row.Generation, row => row.Generation + 1),
                cancellationToken
            );
    }

    private Task<int> EnsureHead(
        string scope,
        DateTimeOffset at,
        CancellationToken cancellationToken
    ) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "FinraDailyListHead" ("ScopeHash", "Generation", "State", "UpdatedAt")
            VALUES ({scope}, 0, {(int)FinraDailyListState.Unverified}, {at})
            ON CONFLICT ("ScopeHash") DO NOTHING
            """,
            cancellationToken
        );

    private async Task<IDbContextTransaction> Lock(CancellationToken cancellationToken)
    {
        var transaction = await DbContext.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            await DbContext.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({FinraDailyListScope.Dataset}, 0))",
                cancellationToken
            );
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }
}
