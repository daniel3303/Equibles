using Equibles.Holdings.BusinessLogic.Ownership.Models;

namespace Equibles.Holdings.BusinessLogic.Ownership;

/// <summary>
/// A lane with an exact version cheaper than its read: the version changes whenever a committed
/// write changes the rows <see cref="IHolderSourceContributor.Read"/> returns for the scope, and is
/// read before them. A lane without one is read on every request and its rows hashed instead. A
/// null version means the lane cannot vouch for one, and the list is then not cached.
/// </summary>
public interface IVersionedHolderSourceContributor : IHolderSourceContributor
{
    /// <summary>
    /// The change log keys the version reads from <see cref="StockOwnershipScope.ChangeDigests"/>,
    /// so the reader reads every lane's digests in its one round trip.
    /// </summary>
    IEnumerable<string> ChangeKeys(StockOwnershipScope scope) => [];

    Task<string> ReadVersion(
        StockOwnershipScope scope,
        CancellationToken cancellationToken = default
    );
}

// A content version may have to read the rows. Return them to the reader so a rebuild
// can use the same rows without another query; null rows leave a rebuild to read them.
internal interface IHolderSourceVersionWithRows
{
    Task<(string Version, IReadOnlyList<StockHolderRow> Rows)> ReadVersionWithRows(
        StockOwnershipScope scope,
        CancellationToken cancellationToken
    );
}
