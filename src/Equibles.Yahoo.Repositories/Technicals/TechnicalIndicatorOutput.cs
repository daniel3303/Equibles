namespace Equibles.Yahoo.Repositories.Technicals;

// One column an indicator prints. Decimals null prints at price precision; Overlay draws on the price chart
// rather than in its own pane, and ReferenceLevels are the conventional lines a reader compares against.
public sealed record TechnicalIndicatorOutput(
    string Key,
    string Label,
    TechnicalIndicatorUnit Unit,
    int? Decimals,
    bool Overlay = false,
    IReadOnlyList<decimal> ReferenceLevels = null
);
