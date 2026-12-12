namespace Equibles.Integrations.DelayedTrades;

// One line of a session's results, in the currency the venue states. A line that did not trade carries zero volume and
// zero open, high and low beside a reference close: it is not a bar. Name is the venue's own short name for the line,
// where its table states one.
public sealed record SessionResultRow(
    string Isin,
    string Currency,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal? ChangePercent,
    long Volume,
    int Trades,
    string Name = null
)
{
    public bool Traded => Volume > 0;

    // The price the venue measured the session's change from (the previous close, adjusted by the venue on an
    // ex-dividend or split day); null when no change is stated.
    public decimal? ReferencePrice =>
        ChangePercent is { } change && change > -100m ? Close / (1m + change / 100m) : null;
}
