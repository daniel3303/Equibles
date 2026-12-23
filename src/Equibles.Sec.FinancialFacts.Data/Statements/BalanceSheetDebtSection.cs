namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>The part of a classified balance sheet that presents a debt alias's line.</summary>
public enum BalanceSheetDebtSection
{
    /// <summary>The current liabilities, between total assets and total current liabilities.</summary>
    Current,

    /// <summary>The non-current liabilities, between total current liabilities and total liabilities.</summary>
    Noncurrent,
}
