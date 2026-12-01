namespace Equibles.Prices.Repositories.Technicals;

// One daily bar of any market, as the calculator reads it. Volume may be fractional (a coin traded in parts).
public sealed record TechnicalIndicatorBar(
    DateOnly Date,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal Volume
);
