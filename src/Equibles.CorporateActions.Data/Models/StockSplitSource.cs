using System.ComponentModel.DataAnnotations;

namespace Equibles.CorporateActions.Data.Models;

public enum StockSplitSource
{
    // Declaration order also defines capture precedence: Manual > SecFiling > External > EquiblesApi > ChartFeed.
    // A lower-priority refresh must never undo a corrected action definition.
    // Read from a price chart's event list (see ChartFeedSourceConversion for its stored name).
    [Display(Name = "Chart feed")]
    ChartFeed,

    // The install's Equibles account, the primary price feed of a self-hosted install that mirrors it.
    [Display(Name = "Equibles API")]
    EquiblesApi,

    // A non-primary external data integration configured by the hosting deployment.
    [Display(Name = "External")]
    External,

    [Display(Name = "SEC Filing")]
    SecFiling,

    [Display(Name = "Manual")]
    Manual,
}
