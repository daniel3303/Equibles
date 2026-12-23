namespace Equibles.Integrations.DelayedTrades;

// One session date as the venue answered it: HasSession is false for a date it held no session on, and Rows then empty.
public sealed record SessionResultsPage(
    DateOnly SessionDate,
    bool HasSession,
    IReadOnlyList<SessionResultRow> Rows,
    string SourceUrl,
    string Sha256,
    long Bytes,
    DateTime FetchedAtUtc
);
