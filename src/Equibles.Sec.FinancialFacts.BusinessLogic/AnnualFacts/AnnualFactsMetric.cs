namespace Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;

/// <summary>The annual figures an <see cref="IAnnualFinancialFactsReader"/> can state.</summary>
public enum AnnualFactsMetric
{
    /// <summary>The <c>revenue</c> alias.</summary>
    Revenue,

    /// <summary>The <c>net-income</c> alias.</summary>
    NetIncome,

    /// <summary>The <c>eps-diluted</c> alias.</summary>
    DilutedEps,
}
