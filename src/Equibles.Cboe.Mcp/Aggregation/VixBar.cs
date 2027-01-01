namespace Equibles.Cboe.Mcp.Aggregation;

// One aggregated VIX bar: labelled by its last stored session, and Partial when the requested
// window cuts its period or the period is still trading, so an open week or month never reads
// as settled.
public sealed record VixBar(
    DateOnly Date,
    DateOnly PeriodStart,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    bool Partial
);
