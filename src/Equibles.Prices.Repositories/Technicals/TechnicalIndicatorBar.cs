namespace Equibles.Prices.Repositories.Technicals;

// One daily bar of any market, as the calculator reads it. Volume may be fractional (a coin traded in parts).
public sealed record TechnicalIndicatorBar(
    DateOnly Date,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal Volume
)
{
    // An open, high or low stored as 0 was not published. The three count together or not at all.
    public bool HasRange => Open > 0m && High > 0m && Low > 0m;
}
