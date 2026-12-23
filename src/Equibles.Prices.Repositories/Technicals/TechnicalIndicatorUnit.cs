namespace Equibles.Prices.Repositories.Technicals;

// What a value is measured in, so every surface states the same unit: Price is the listing's own price unit per share,
// Index a 0 to 100 oscillator reading, Ratio a plain number, Shares a share volume and Value the price unit times
// shares traded (the force index), which is no price level, so no surface reads it against the close.
public enum TechnicalIndicatorUnit
{
    Price,
    Index,
    Ratio,
    Shares,
    Value,
}
