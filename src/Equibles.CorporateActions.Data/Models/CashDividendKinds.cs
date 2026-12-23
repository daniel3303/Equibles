using System.ComponentModel.DataAnnotations;

namespace Equibles.CorporateActions.Data.Models;

// What the cash paid on one ex-date is, where the capturing source says so. A dividend row holds everything paid on
// its ex-date, so it can be several kinds at once; None means the source does not classify its payments.
[Flags]
public enum CashDividendKinds
{
    None = 0,

    [Display(Name = "Dividend")]
    Dividend = 1,

    // A distribution of profit that the law of the company's country treats as interest on its equity (Brazil).
    [Display(Name = "Interest on equity")]
    InterestOnEquity = 2,

    // Income that is neither of the two above: a listed fund paying out what it earned, or the correction a company
    // pays on a dividend it declared earlier.
    [Display(Name = "Income")]
    Income = 4,

    [Display(Name = "Interest")]
    Interest = 8,

    // A fund or note repaying part of what its holders paid in.
    [Display(Name = "Amortization")]
    Amortization = 16,

    // A company handing share capital back to its holders.
    [Display(Name = "Capital reduction")]
    CapitalReduction = 32,
}
