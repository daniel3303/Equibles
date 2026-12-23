namespace Equibles.Integrations.DelayedTrades;

// One file of a venue that publishes its post-trade prints as many small files, each holding the prints published
// in one minute. Name is the venue's own file name and keys the part in the capture ledger; Day is the trading day
// the venue files the part under, and MinuteUtc the publication minute its name states.
public sealed record DelayedTradePart(
    string Name,
    DateOnly Day,
    DateTime MinuteUtc,
    string SourceUrl
);
