namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Why a European report's per-share figure is in <see cref="Models.FinancialFactRefusal"/>. Its report files it in a
/// way that can make it a hundred, a thousand or a million times too large, so the value as filed is refused either way.
/// </summary>
public enum PerShareScaleRule
{
    /// <summary>The figure is proven too large; the fact is stored at its proven size.</summary>
    CorrectedPerShareScale = 1,

    /// <summary>Nothing proves or refutes the figure; no fact is stored until later evidence does.</summary>
    UnprovenPerShareScale = 2,
}
