#nullable enable

using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>
/// The <see cref="FinancialConceptAliases"/> alias each breakdown measure reads, and whether that
/// alias names a value as of a date rather than a flow over a period.
/// </summary>
internal static class RevenueBreakdownMeasureAliases
{
    public static string Alias(this RevenueBreakdownMeasure measure) =>
        measure switch
        {
            RevenueBreakdownMeasure.Revenue => "revenue",
            RevenueBreakdownMeasure.OperatingIncome => OperatingIncomeMistag.OperatingIncomeAlias,
            RevenueBreakdownMeasure.PretaxIncome => "pretax-income",
            RevenueBreakdownMeasure.GrossProfit => "gross-profit",
            RevenueBreakdownMeasure.NetInterestIncome => "net-interest-income",
            RevenueBreakdownMeasure.NoninterestIncome => "noninterest-income",
            RevenueBreakdownMeasure.PremiumsEarned => "premiums-earned",
            RevenueBreakdownMeasure.CapitalExpenditures => "capital-expenditures",
            RevenueBreakdownMeasure.TotalAssets => "total-assets",
            _ => throw new ArgumentOutOfRangeException(nameof(measure)),
        };

    /// <summary>Whether the measure's alias is a point-in-time figure, with no period start.</summary>
    public static bool IsPointInTime(this RevenueBreakdownMeasure measure) =>
        FinancialConceptAliases.IsInstant(measure.Alias());
}
