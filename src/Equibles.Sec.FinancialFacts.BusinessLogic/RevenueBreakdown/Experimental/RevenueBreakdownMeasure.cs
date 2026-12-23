namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>Distinguishes the measures carried by experimental breakdown evidence.</summary>
public enum RevenueBreakdownMeasure
{
    /// <summary>Reported revenue.</summary>
    Revenue,

    /// <summary>Reported operating profit or loss, retaining the reported sign.</summary>
    OperatingIncome,

    /// <summary>Reported income before income taxes, retaining the reported sign.</summary>
    PretaxIncome,

    /// <summary>Reported gross profit, retaining the reported sign.</summary>
    GrossProfit,

    /// <summary>Reported net interest income, retaining the reported sign.</summary>
    NetInterestIncome,

    /// <summary>Reported noninterest income, retaining the reported sign.</summary>
    NoninterestIncome,

    /// <summary>Reported net premiums earned, retaining the reported sign.</summary>
    PremiumsEarned,

    /// <summary>Reported capital expenditure, retaining the reported sign.</summary>
    CapitalExpenditures,

    /// <summary>Reported total assets as of a date, retaining the reported sign.</summary>
    TotalAssets,
}
