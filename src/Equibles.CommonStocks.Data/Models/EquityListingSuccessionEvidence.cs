using System.ComponentModel.DataAnnotations;

namespace Equibles.CommonStocks.Data.Models;

public enum EquityListingSuccessionEvidence
{
    // The exchange's own notice states which ISIN replaced which.
    [Display(Name = "Exchange notice")]
    ExchangeNotice = 1,

    // The market's instrument register ends one line and starts the other as the company's only share there.
    [Display(Name = "Instrument register")]
    InstrumentRegister = 2,
}
