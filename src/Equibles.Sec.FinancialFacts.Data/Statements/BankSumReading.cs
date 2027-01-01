using static Equibles.Sec.FinancialFacts.Data.Statements.BankSumEvidence;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>Both lines of a bank's sum over one span, each by itself.</summary>
/// <param name="Columns">The filed columns they are read from: one, or two where the span is one less the other.</param>
internal sealed record BankSumReading(
    BankLineReading Interest,
    BankLineReading Noninterest,
    IReadOnlyList<Column> Columns
)
{
    public decimal Total => Interest.Value + Noninterest.Value;

    /// <summary>
    /// Whether both lines hold the same amounts. An equal total is not enough: a bank can move an amount from one
    /// line to the other.
    /// </summary>
    public bool StatesSameLines(BankSumReading other) =>
        Interest.Value == other.Interest.Value && Noninterest.Value == other.Noninterest.Value;

    public BankSumReading Less(BankSumReading other) =>
        new(
            Interest.Less(other.Interest),
            Noninterest.Less(other.Noninterest),
            [.. Columns, .. other.Columns]
        );

    /// <summary>
    /// Whether each line by itself is the sum of <paramref name="parts"/>: exactly, or within the rounding that all
    /// the filings state for it.
    /// </summary>
    public bool IsSumOf(IReadOnlyList<BankSumReading> parts)
    {
        return AddsUp(Interest, parts.Select(part => part.Interest))
            && AddsUp(Noninterest, parts.Select(part => part.Noninterest));

        static bool AddsUp(BankLineReading whole, IEnumerable<BankLineReading> parts)
        {
            var left = parts.Aggregate(whole, (rest, part) => rest.Less(part));
            return Math.Abs(left.Value) <= (left.HalfUnit ?? 0m);
        }
    }
}
