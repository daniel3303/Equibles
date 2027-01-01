using System.ComponentModel.DataAnnotations;

namespace Equibles.Holdings.Data.Models;

/// <summary>Why a listing's free float cannot be estimated although its share count divides it.</summary>
public enum FreeFloatUnavailableReason
{
    /// <summary>
    /// Insiders may report one holding more than once, or a 13F filer that manages it may report it
    /// too, and the filings leave more than one possible float; the insider total is withheld with it.
    /// </summary>
    [Display(Name = "Insider holdings may repeat")]
    InsiderHoldingsUnresolved = 1,

    /// <summary>Insiders report at least every share the company counts.</summary>
    [Display(Name = "Insiders hold every counted share")]
    InsidersHoldEveryShare = 2,

    /// <summary>
    /// Some of the quarter's insider filings are still to be read, and no earlier total is on record.
    /// </summary>
    [Display(Name = "Insider filings still being read")]
    InsiderFilingsPending = 3,
}
