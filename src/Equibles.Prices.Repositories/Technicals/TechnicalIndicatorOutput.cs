namespace Equibles.Prices.Repositories.Technicals;

// One column an indicator prints. Decimals null prints at price precision; Overlay draws on the price chart
// rather than in its own pane, ReferenceLevels are the conventional lines a reader compares against, and Plot says
// how a chart draws the column.
public sealed record TechnicalIndicatorOutput(
    string Key,
    string Label,
    TechnicalIndicatorUnit Unit,
    int? Decimals,
    bool Overlay = false,
    IReadOnlyList<decimal> ReferenceLevels = null,
    TechnicalIndicatorPlot Plot = TechnicalIndicatorPlot.Line
)
{
    // How the column moves when every price, or every volume, is multiplied by one factor, as the power of that factor:
    // a price level moves with prices, a share total with volumes, the force index with both, an oscillator with
    // neither. The unit says it unless set here; a series priced below the formulas' rounding is computed scaled up
    // and scaled back by these powers.
    public int? PriceDegree { get; init; }

    public int? VolumeDegree { get; init; }

    public int PriceScaling =>
        PriceDegree
        ?? (Unit is TechnicalIndicatorUnit.Price or TechnicalIndicatorUnit.Value ? 1 : 0);

    public int VolumeScaling =>
        VolumeDegree
        ?? (Unit is TechnicalIndicatorUnit.Shares or TechnicalIndicatorUnit.Value ? 1 : 0);
}
