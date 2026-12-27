using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Calculations;

/// <summary>
/// A host that stores figures it calculated says which they are, so the statement, fact and comparison tools stop
/// calling them reported. Optional: without one, every stored figure reads as it always has.
/// </summary>
public interface IFactCalculationReader
{
    /// <summary>
    /// How this stored fact was calculated; null for a reported one. It answers for the fact it is given, never for
    /// another of the same period or value. A figure a host states itself is not asked about: it carries its own
    /// calculation (<see cref="AnnualFacts.AnnualFact.Calculation"/>, <see cref="NetIncomeReading.Calculations"/>).
    /// </summary>
    FactCalculation Of(FinancialFact fact);
}
