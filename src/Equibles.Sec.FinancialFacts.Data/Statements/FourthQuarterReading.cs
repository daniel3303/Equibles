using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>What proves a fourth quarter (<see cref="FourthQuarterProof.Read"/>).</summary>
/// <param name="Witness">The version of the year that proves it: the shown one, or the one first filed.</param>
/// <param name="FirstFiled">The figures of a quarter read as first filed; null where the shown year less the shown quarters stands.</param>
public sealed record FourthQuarterReading(
    FinancialFact Witness,
    FirstFiledYear<FiledFactVersion> FirstFiled = null
)
{
    /// <summary>
    /// Where later filings prove the shown quarters, the repeated total to subtract and date the
    /// calculation by. Null for the ordinary and first-filed readings.
    /// </summary>
    public FinancialFact ConfirmedNineMonths { get; init; }

    /// <summary>
    /// What proves a bank's quarter where its dates are a day apart (<see cref="FourthQuarterProof.ReadBankPeriods"/>).
    /// Null for every other reading.
    /// </summary>
    public BankPeriodMatch BankPeriods { get; init; }

    /// <summary>With <see cref="BankPeriods"/>, the year and then each figure to take from it.</summary>
    public IReadOnlyList<FinancialFact> Sources { get; init; }
}
