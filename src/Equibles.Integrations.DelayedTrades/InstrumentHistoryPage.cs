namespace Equibles.Integrations.DelayedTrades;

// One instrument's whole history as the venue answered it under its short name, oldest session first; Rows is empty
// when the venue holds no instrument under the name.
public sealed record InstrumentHistoryPage(
    string Name,
    IReadOnlyList<InstrumentSessionRow> Rows,
    string SourceUrl,
    string Sha256,
    long Bytes,
    DateTime FetchedAtUtc
);
