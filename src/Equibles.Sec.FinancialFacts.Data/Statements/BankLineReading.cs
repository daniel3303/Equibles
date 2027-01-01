using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>One line of a bank's sum over one span, as <see cref="BankPeriodEvidence"/> reads it.</summary>
/// <param name="Value">The amount.</param>
/// <param name="HalfUnit">How far the filing's stated precision may put it from the exact amount; null where it states none.</param>
/// <param name="Facts">The filed figures it comes from.</param>
internal sealed record BankLineReading(
    decimal Value,
    decimal? HalfUnit,
    IReadOnlyList<FinancialFact> Facts
)
{
    public BankLineReading Less(BankLineReading other) =>
        new(Value - other.Value, HalfUnit + other.HalfUnit, [.. Facts, .. other.Facts]);
}
