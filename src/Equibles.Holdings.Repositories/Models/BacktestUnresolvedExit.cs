namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// A holding whose listing ended while the clone held it. It keeps the close of
/// <paramref name="LastCloseOn"/> until <paramref name="HeldUntil"/>, the next rebalance or the last
/// simulated day. <paramref name="Percent"/> is its share of the clone's value on the day it ended.
/// </summary>
public sealed record BacktestUnresolvedExit(
    string ListedTicker,
    DateOnly EndedOn,
    DateOnly LastCloseOn,
    DateOnly HeldUntil,
    decimal Percent
);
