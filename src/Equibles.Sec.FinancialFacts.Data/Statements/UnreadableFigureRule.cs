namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Why the figure an earlier read stored was withdrawn when its report was read again. Stored by name in
/// <see cref="Models.FinancialFactRefusal.Rule"/>, apart from the other gates' rules, so none of them restores it.
/// </summary>
public enum UnreadableFigureRule
{
    /// <summary>The printed text fits its declared number format in no single way, so no value can be read from it.</summary>
    UnreadableFigure = 1,
}
