namespace Equibles.Sec.Repositories.Models;

/// <summary>
/// The crowdfunding directory's filters, shared by every surface that searches offerings. Blank
/// values do not filter; amounts bound the offering's target amount in US dollars.
/// </summary>
public class CrowdfundingOfferingFilter
{
    /// <summary>Words of the issuer's name, or its CIK.</summary>
    public string Search { get; set; }

    /// <summary>Words of the funding portal's name, or its CIK.</summary>
    public string FundingPortal { get; set; }

    /// <summary>Security type as the notice reports it, e.g. "Common Stock".</summary>
    public string SecurityType { get; set; }

    /// <summary>Two-letter state or country code of the issuer's address, e.g. "CA".</summary>
    public string State { get; set; }

    public decimal? MinTargetAmount { get; set; }
    public decimal? MaxTargetAmount { get; set; }
    public DateOnly? FromDate { get; set; }
    public DateOnly? ToDate { get; set; }
}
