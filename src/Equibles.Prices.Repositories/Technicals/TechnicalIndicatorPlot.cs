namespace Equibles.Prices.Repositories.Technicals;

// How a chart draws one output: a line, bars around zero, one edge of a shaded band (the band fills between the
// lower and upper edges of the same indicator), or not at all, for a figure read from a table rather than a chart.
public enum TechnicalIndicatorPlot
{
    Line,
    Histogram,
    BandLower,
    BandUpper,
    TableOnly,
}
