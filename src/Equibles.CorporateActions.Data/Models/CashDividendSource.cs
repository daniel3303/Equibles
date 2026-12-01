using System.ComponentModel.DataAnnotations;

namespace Equibles.CorporateActions.Data.Models;

public enum CashDividendSource
{
    // Read from a price chart's event list; first so it keeps ordinal 0 (see ChartFeedSourceConversion for its stored name).
    [Display(Name = "Chart feed")]
    ChartFeed,

    [Display(Name = "Manual")]
    Manual,

    // A non-primary external data integration configured by the hosting deployment.
    [Display(Name = "External")]
    External,

    // The install's Equibles account, the primary price feed of a self-hosted install that mirrors it.
    [Display(Name = "Equibles API")]
    EquiblesApi,
}
