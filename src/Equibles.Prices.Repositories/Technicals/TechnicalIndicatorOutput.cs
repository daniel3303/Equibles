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
);
