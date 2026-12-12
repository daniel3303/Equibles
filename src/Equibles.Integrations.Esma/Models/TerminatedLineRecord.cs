namespace Equibles.Integrations.Esma.Models;

// One share line the register records as terminated on a venue: the latest version it holds of the (ISIN, venue)
// record, with the trading dates the venue reported for it.
public sealed record TerminatedLineRecord(
    string Isin,
    string Mic,
    string Cfi,
    string Lei,
    string FullName,
    string ShortName,
    string Currency,
    bool? IssuerRequested,
    DateTime? TradingStartedAt,
    DateTime TerminatedAt,
    string RelevantTradingVenue,
    string SourceUrl
);
