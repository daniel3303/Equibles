namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>The fixed sums of an income statement a revenue total is proven by (<see cref="RevenueTotalProof"/>).</summary>
[Flags]
public enum RevenueIdentities
{
    None = 0,

    /// <summary>Revenue less costs and expenses is operating income.</summary>
    CostsAndExpenses = 1,

    /// <summary>Revenue less cost of revenue less operating expenses is operating income.</summary>
    CostOfRevenueAndOperatingExpenses = 2,

    /// <summary>Revenue less costs and expenses plus nonoperating income is pretax income.</summary>
    PretaxIncome = 4,

    /// <summary>Revenue less cost of revenue is gross profit.</summary>
    GrossProfit = 8,

    /// <summary>Revenue less operating expenses is operating income, where no other cost is stated.</summary>
    OperatingExpensesAlone = 16,
}
