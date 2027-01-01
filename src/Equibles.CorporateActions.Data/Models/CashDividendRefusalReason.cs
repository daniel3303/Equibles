using System.ComponentModel.DataAnnotations;

namespace Equibles.CorporateActions.Data.Models;

public enum CashDividendRefusalReason
{
    /// <summary>The amount is not below the last traded close before its ex-date, and nothing else speaks for it.</summary>
    [Display(Name = "Not below the previous close")]
    NotBelowPreviousClose,
}
