using Equibles.Sec.FinancialFacts.Data.Models;
using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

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
    /// <summary>The one amount a filing's column states under the tag; null where it states none, or two.</summary>
    public static BankLineReading Of(BankSumEvidence evidence, Column column, string tag)
    {
        if (evidence.Amount(column, tag) is not { } amount)
            return null;
        var facts = evidence.Facts(column, tag);
        var halves = facts.ConvertAll(HalfUnitOf);
        return new(amount, halves.Contains(null) ? null : halves.Max(), facts);
    }

    public static BankLineReading Of(FinancialFact fact) =>
        new(fact.Value, HalfUnitOf(fact), [fact]);

    public BankLineReading Plus(BankLineReading other) =>
        other == null
            ? null
            : new(Value + other.Value, HalfUnit + other.HalfUnit, [.. Facts, .. other.Facts]);

    /// <summary>
    /// The one amount the figures state, allowed only the finest precision among them; null where they state none, or two.
    /// </summary>
    public static BankLineReading Finest(IReadOnlyList<FinancialFact> facts)
    {
        if (facts.Select(f => f.Value).Distinct().ToList() is not [var amount])
            return null;
        var halves = facts.Select(HalfUnitOf).ToList();
        return new(amount, halves.Contains(null) ? null : halves.Min(), facts);
    }

    /// <summary>
    /// Whether two readings are one amount: at most half a unit apart for each figure behind them, or equal where any of
    /// those states no precision.
    /// </summary>
    public bool IsWithinPrecisionOf(BankLineReading other) =>
        other != null && Math.Abs(Value - other.Value) <= (HalfUnit + other.HalfUnit ?? 0m);

    // A copy that holds another amount than its filed figure has no stated precision of its own.
    private static decimal? HalfUnitOf(FinancialFact fact) =>
        fact.Decimals != null && fact.Unmodified(_ => false) != null
            ? CostSign.HalfUnit(fact.Value, fact.Decimals)
            : null;

    public BankLineReading Less(BankLineReading other) =>
        other == null
            ? null
            : new(Value - other.Value, HalfUnit + other.HalfUnit, [.. Facts, .. other.Facts]);
}
