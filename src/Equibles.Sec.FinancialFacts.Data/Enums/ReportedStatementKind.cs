using System.ComponentModel.DataAnnotations;

namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>
/// Which financial statement an as-reported <see cref="Models.ReportedFinancialStatement"/>
/// represents, classified from the standard lines it states and, where they prove no kind, from
/// its role name in the filing's FilingSummary.xml. Drives the statement-type tabs on the
/// Financials surfaces. <see cref="Other"/> covers a "Statements"-category report neither decides
/// (rare — e.g. a schedule of investments) so nothing is silently dropped.
/// </summary>
public enum ReportedStatementKind
{
    [Display(Name = "Income Statement")]
    Income = 0,

    [Display(Name = "Balance Sheet")]
    BalanceSheet = 1,

    [Display(Name = "Cash Flow")]
    CashFlow = 2,

    [Display(Name = "Stockholders' Equity")]
    Equity = 3,

    [Display(Name = "Comprehensive Income")]
    ComprehensiveIncome = 4,

    [Display(Name = "Other")]
    Other = 5,
}
