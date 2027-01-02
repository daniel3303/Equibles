namespace Equibles.Prices.Repositories.Technicals;

// One daily bar of any market, as the calculator reads it. Volume may be fractional (a coin traded in parts).
public sealed record TechnicalIndicatorBar(
    DateOnly Date,
    decimal? Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal Volume
)
{
    // A high or low stored as 0 was not published. The two count together or not at all.
    public bool HasRange => High > 0m && Low > 0m;

    // An open is missing on its own where it was withheld (null), and beside the range where it was stored as 0.
    public bool HasOpen => Open is > 0m;
}
