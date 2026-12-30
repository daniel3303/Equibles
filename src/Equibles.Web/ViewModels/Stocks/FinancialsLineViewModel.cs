using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Web.ViewModels.Stocks;

/// <summary>
/// One rendered row of the selected statement. <see cref="HasValue"/> is false
/// when the company did not report that concept for the selected period — the
/// row still renders (so the statement keeps its shape) with a placeholder.
/// </summary>
public class FinancialsLineViewModel
{
    public string Label { get; set; }

    public bool HasValue { get; set; }

    public decimal Value { get; set; }

    public bool Derived { get; set; }

    /// <summary>
    /// True for a line derived from other figures in the same filing (such as normalized net interest
    /// income computed from gross interest less interest expense).
    /// </summary>
    public bool Calculated { get; set; }

    /// <summary>Explanatory footnote for a <see cref="Calculated"/> line.</summary>
    public string CalculationNote { get; set; }

    /// <summary>
    /// True for a depreciation and amortization summed from its reported parts
    /// (<c>DepreciationTotal</c>), which is no derived quarter.
    /// </summary>
    public bool Summed { get; set; }

    /// <summary>
    /// True for a depreciation and amortization read from a line that includes impairment
    /// (<c>DepreciationTotal</c>).
    /// </summary>
    public bool WithImpairment { get; set; }

    /// <summary>The anchored stand-in the figure is, or null for a stated one.</summary>
    public AnchoredStandIn StandIn { get; set; }

    /// <summary>
    /// True for a figure the filer gives outside the statement, which adds up without it
    /// (<c>OffStatementFigures</c>).
    /// </summary>
    public bool OffStatement { get; set; }

    public string Unit { get; set; }

    public DateOnly PeriodEnd { get; set; }

    public string Form { get; set; }

    public DateOnly FiledDate { get; set; }
}
