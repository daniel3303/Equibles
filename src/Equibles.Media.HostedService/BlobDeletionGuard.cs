using Equibles.Data;
using Equibles.Media.BusinessLogic.Storage;
using Equibles.Media.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Media.HostedService;

/// <summary>
/// What keeps the deletion sweep from trashing a blob: a live row that names it, or a deletion
/// queued inside the grace window. The two stay apart because only a live row may bring back a
/// blob an earlier run trashed; a queued deletion only delays the trashing of a live one.
///
/// Live rows are always read before queued deletions. A delete commits its queue entry together
/// with the row's removal, so a read that misses the row finds the entry; read the other way
/// round, a delete that commits between the two is missed by both.
/// </summary>
internal sealed class BlobDeletionGuard
{
    private readonly EquiblesFinancialDbContext _dbContext;
    private readonly IReadOnlyList<IBlobReferenceChecker> _checkers;
    private readonly DateTime _graceCutoff;

    public BlobDeletionGuard(
        EquiblesFinancialDbContext dbContext,
        IReadOnlyList<IBlobReferenceChecker> checkers,
        DateTime graceCutoff
    )
    {
        _dbContext = dbContext;
        _checkers = checkers;
        _graceCutoff = graceCutoff;
    }

    /// <summary>Whether a live row names the blob or its deletion is still inside the grace window.</summary>
    public async Task<bool> IsProtected(string contentHash, CancellationToken cancellationToken) =>
        await IsReferenced(contentHash, cancellationToken)
        || await IsInGrace(contentHash, cancellationToken);

    public async Task<bool> IsReferenced(string contentHash, CancellationToken cancellationToken)
    {
        foreach (var checker in _checkers)
        {
            if (await checker.IsReferenced(contentHash, cancellationToken))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<HashSet<string>> GetReferenced(
        IReadOnlyCollection<string> contentHashes,
        CancellationToken cancellationToken
    )
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var checker in _checkers)
        {
            referenced.UnionWith(await checker.GetReferenced(contentHashes, cancellationToken));
        }

        return referenced;
    }

    public Task<bool> IsInGrace(string contentHash, CancellationToken cancellationToken) =>
        _dbContext
            .Set<PendingBlobDeletion>()
            .AnyAsync(
                p => p.ContentHash == contentHash && p.QueuedAt >= _graceCutoff,
                cancellationToken
            );

    /// <summary>
    /// The subset of <paramref name="contentHashes"/> whose deletion was queued inside the grace
    /// window. Call it after <see cref="GetReferenced"/>, never before.
    /// </summary>
    public async Task<HashSet<string>> GetInGrace(
        IReadOnlyCollection<string> contentHashes,
        CancellationToken cancellationToken
    )
    {
        if (contentHashes.Count == 0)
        {
            return [];
        }

        var inGrace = await _dbContext
            .Set<PendingBlobDeletion>()
            .Where(p => p.QueuedAt >= _graceCutoff && contentHashes.Contains(p.ContentHash))
            .Select(p => p.ContentHash)
            .Distinct()
            .ToListAsync(cancellationToken);
        return inGrace.ToHashSet(StringComparer.Ordinal);
    }
}
