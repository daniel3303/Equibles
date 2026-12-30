using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The two lines a bank's top line was added up from (<see cref="BankTopLine"/>), with every filed version of
/// each: a report that restates one line alone makes no sum, so the sums cannot show it.
/// </summary>
internal sealed record BankSumParts(
    FinancialFact NetInterestIncome,
    FinancialFact NoninterestIncome,
    IReadOnlyCollection<FinancialFact> NetInterestIncomeVersions,
    IReadOnlyCollection<FinancialFact> NoninterestIncomeVersions
)
{
    /// <summary>
    /// Whether the noninterest line was read off the filing's own statement (<see cref="BankStatedTotals"/>). Nothing is
    /// worked out from such a sum.
    /// </summary>
    public bool IsStated { get; init; }

    internal bool IsVerifiedNegative { get; init; }

    /// <summary>
    /// Whether each line by itself confirms the nine months a sum is taken from its year by
    /// (<see cref="FilingVintage.ConfirmedNineMonths{T}"/>). Then only the addition is ours, and the sum's
    /// fourth quarter is that of the two lines added up. A bank that moved an amount from one line to the
    /// other keeps every total but confirms neither line, so its quarter stays blank.
    /// </summary>
    public static bool Confirm(
        FinancialFact year,
        IReadOnlyList<FinancialFact> quarters,
        FinancialFact nineMonths
    )
    {
        List<FinancialFact> sums = [year, .. quarters, nineMonths];
        return sums.TrueForAll(IsSumOfOneFiling)
            && ConfirmsLine(
                sums.ConvertAll(sum => sum.BankParts.NetInterestIncome),
                year.BankParts.NetInterestIncomeVersions
            )
            && ConfirmsLine(
                sums.ConvertAll(sum => sum.BankParts.NoninterestIncome),
                year.BankParts.NoninterestIncomeVersions
            );
    }

    // The line's year, its three quarters and its nine months, as the sums hold them.
    private static bool ConfirmsLine(
        List<FinancialFact> line,
        IReadOnlyCollection<FinancialFact> versions
    )
    {
        var year = line[0];
        var nineMonths = line[^1];
        return line.TrueForAll(part => IsSameLine(part, year))
            && FilingVintage.ConfirmedNineMonths(
                new FiledFactVersion(year),
                line.Skip(1).SkipLast(1).Select(part => new FiledFactVersion(part)).ToList(),
                FiledFactVersion.OnePerFigure(versions.Where(f => IsSameLine(f, year))),
                inputs => inputs.All(version => IsStored(version.Fact))
            )
                is { } confirmed
            && confirmed.AccessionNumber == nineMonths.AccessionNumber
            && confirmed.Value == nineMonths.Value;
    }

    private static bool IsSumOfOneFiling(FinancialFact sum) =>
        sum.BankParts
            is {
                IsStated: false,
                IsVerifiedNegative: false,
                NetInterestIncome: { } interest,
                NoninterestIncome: { } other
            }
        && interest.FinancialConceptId != other.FinancialConceptId
        && interest.Value + other.Value == sum.Value
        && IsStored(interest)
        && IsStored(other)
        && IsOneReport(interest, other)
        && IsOneReport(interest, sum);

    private static bool IsOneReport(FinancialFact left, FinancialFact right) =>
        left.EquityIssuerId == right.EquityIssuerId
        && left.AccessionNumber == right.AccessionNumber
        && left.Form == right.Form
        && left.FiledDate == right.FiledDate
        && left.Source == right.Source
        && left.Unit == right.Unit
        && left.DimensionsKey == right.DimensionsKey
        && left.PeriodType == right.PeriodType
        && left.PeriodStart == right.PeriodStart
        && left.PeriodEnd == right.PeriodEnd;

    private static bool IsSameLine(FinancialFact left, FinancialFact right) =>
        left.EquityIssuerId == right.EquityIssuerId
        && left.FinancialConceptId == right.FinancialConceptId
        && left.Unit == right.Unit
        && left.DimensionsKey == right.DimensionsKey
        && left.PeriodType == right.PeriodType
        && StatementQuarterDerivation.OneBasis(left, right);

    // The filed row itself: a read model's copy, a sum among them, can carry a filing that never stated it.
    private static bool IsStored(FinancialFact fact) =>
        fact.RestampedFrom == null
        && fact.WorkedOutFrom == null
        && fact.Form != null
        && !string.IsNullOrEmpty(fact.AccessionNumber);
}
