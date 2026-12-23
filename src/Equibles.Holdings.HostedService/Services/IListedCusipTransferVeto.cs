namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// A host's own evidence against moving a retired security's CUSIP onto the listing of a
/// symbol (<see cref="ListedCusipTransferService"/>). With none registered nothing is vetoed.
/// </summary>
public interface IListedCusipTransferVeto
{
    /// <summary>
    /// The pairs the host's evidence contradicts: it knows the CUSIP as a share class trading
    /// under another symbol. A pair it cannot judge is not returned, since only a contradiction
    /// holds a move back.
    /// </summary>
    Task<IReadOnlyCollection<ListedCusipPair>> Contradicted(
        IReadOnlyCollection<ListedCusipPair> pairs,
        CancellationToken cancellationToken
    );
}
