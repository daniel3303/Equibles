using System.ComponentModel.DataAnnotations;

namespace Equibles.CorporateActions.Data.Models;

public enum CashDividendSource
{
    [Display(Name = "Yahoo")]
    Yahoo,

    [Display(Name = "Manual")]
    Manual,

    // A non-primary external data integration configured by the hosting deployment.
    [Display(Name = "External")]
    External,

    // The install's Equibles account, the primary price feed of a self-hosted install that mirrors it.
    [Display(Name = "Equibles API")]
    EquiblesApi,
}
