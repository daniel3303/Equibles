namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>The scales a release prints its amounts at, against a finer figure.</summary>
public static class ReleaseScales
{
    public static IReadOnlyList<decimal> All { get; } = [1m, 1_000m, 1_000_000m, 1_000_000_000m];
}
