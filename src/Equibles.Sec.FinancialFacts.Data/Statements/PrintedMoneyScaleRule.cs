namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The verdict on a European inline report's money tags against the units its pages print. Stored by name in
/// <see cref="Models.FinancialFactRefusal.Rule"/>, one row per report, whichever way the verdict goes. It refuses nothing.
/// </summary>
public enum PrintedMoneyScaleRule
{
    /// <summary>The row's evidence holds the verdict: the tags agree with the page, are contradicted by it, or neither.</summary>
    PrintedMoneyScale = 1,
}
