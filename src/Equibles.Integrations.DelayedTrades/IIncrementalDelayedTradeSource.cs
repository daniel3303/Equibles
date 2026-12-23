namespace Equibles.Integrations.DelayedTrades;

// A venue that publishes each session as many small files instead of one: the intraday poll reads only the
// parts it has not read yet, and the settle reads one whole session's parts once, into a local spool file.
public interface IIncrementalDelayedTradeSource : IDelayedTradeSource
{
    // Every part the venue serves now, oldest first; a venue keeps only its newest sessions' parts.
    Task<IReadOnlyList<DelayedTradePart>> ListParts(
        string locationCode,
        CancellationToken cancellationToken
    );

    // One part, held in memory: NoSession when the venue no longer serves it.
    Task<DelayedTradeFile> FetchPart(
        string locationCode,
        DelayedTradePart part,
        CancellationToken cancellationToken
    );

    // The parts appended in order to spoolPath, which the caller owns and deletes; Parse then streams the whole
    // session from disk, so a session is never held in memory. Parts the store holds are taken from it, and every
    // part fetched is handed to it before the next. Throws when a part can no longer be read, because a session
    // missing a part is not the session.
    Task<DelayedTradeFile> FetchSession(
        string locationCode,
        DelayedTradeWindow window,
        IReadOnlyList<DelayedTradePart> parts,
        string spoolPath,
        IDelayedTradePartStore store,
        CancellationToken cancellationToken
    );
}
