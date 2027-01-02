using System.ComponentModel.DataAnnotations;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>The observations keyed by symbol that a reused symbol files under the wrong listing.</summary>
public enum CompanySymbolDataset
{
    [Display(Name = "Daily short volume")]
    DailyShortVolume = 1,

    [Display(Name = "Short interest")]
    ShortInterest = 2,

    [Display(Name = "Weekly off-exchange volume")]
    OffExchangeVolume = 3,

    [Display(Name = "Fails to deliver")]
    FailsToDeliver = 4,
}
