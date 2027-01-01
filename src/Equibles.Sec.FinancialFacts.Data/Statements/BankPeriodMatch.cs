using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The filings that prove a bank's fourth quarter where the dates of its year and quarters are a day apart
/// (<see cref="FourthQuarterProof.ReadBankPeriods"/>).
/// </summary>
/// <param name="Kind">What the proof rests on.</param>
/// <param name="Selected">The figure whose dates are a day off, as shown: the year, or one quarter of it.</param>
/// <param name="Aligned">
/// The bank sum on the exact dates: the same year or quarter in another filing, or the nine months.
/// </param>
/// <param name="Evidence">
/// Every filed line the proof reads, those that reconcile net interest income and the nine months the quarters had to
/// agree with included.
/// </param>
public sealed record BankPeriodMatch(
    BankPeriodMatchKind Kind,
    FinancialFact Selected,
    FinancialFact Aligned,
    IReadOnlyList<FinancialFact> Evidence
)
{
    /// <summary>The day the last of these filings was made. The quarter is not known before it.</summary>
    public DateOnly KnownFrom =>
        Evidence.Append(Selected).Append(Aligned).Max(fact => fact.FiledDate);
}
