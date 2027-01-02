namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// One column of a filed income statement whose own rows show that its depreciation and
/// amortization stands apart from its operating costs: revenue less every row printed between it
/// and the profit before tax, the cost line and the charge each one of them, is that profit to the
/// last place printed. Every one of those rows, both ends included, states the whole company, and
/// the charge is not zero: without one, the figure is the operating income as well.
/// <see cref="OperatingIncomeMistag"/> matches the three figures to the same filing's facts. Public
/// and unsealed because the lazy-loading proxy convention validates every type a SqlQuery
/// materialises.
/// </summary>
public class PresentedCharge
{
    /// <summary>The stored statement the column was read from.</summary>
    public Guid StatementId { get; set; }

    public Guid EquityIssuerId { get; set; }

    public string AccessionNumber { get; set; }

    public DateOnly PeriodStart { get; set; }

    public DateOnly PeriodEnd { get; set; }

    public string Currency { get; set; }

    public decimal Revenue { get; set; }

    public decimal Costs { get; set; }

    public decimal Charge { get; set; }
}
