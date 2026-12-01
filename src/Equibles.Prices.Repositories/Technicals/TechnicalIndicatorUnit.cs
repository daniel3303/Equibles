namespace Equibles.Prices.Repositories.Technicals;

// What a value is measured in, so every surface states the same unit: Price is the listing's own price unit,
// Index a 0 to 100 oscillator reading, Ratio a plain number and Shares a running share-volume total.
public enum TechnicalIndicatorUnit
{
    Price,
    Index,
    Ratio,
    Shares,
}
