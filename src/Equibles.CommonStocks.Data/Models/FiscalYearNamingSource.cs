using System.ComponentModel.DataAnnotations;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>Who settled how a company names its fiscal year (<see cref="EquityIssuer.FiscalYearLabelOffset"/>).</summary>
public enum FiscalYearNamingSource
{
    /// <summary>The fiscal years its annual reports carry, read by the financial facts import.</summary>
    [Display(Name = "Annual reports")]
    AnnualReports = 1,

    /// <summary>
    /// The company's own disclosures, read by a host application. The financial facts import never
    /// overwrites or clears a naming settled this way, a null one included.
    /// </summary>
    [Display(Name = "Company disclosures")]
    CompanyDisclosures = 2,
}
