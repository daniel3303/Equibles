namespace Equibles.Sec.Repositories.Models;

/// <summary>The market-wide Form D directory's filters; blank values do not filter.</summary>
public class FormDOfferingFilter
{
    /// <summary>Words of the issuer's name, or its CIK.</summary>
    public string Search { get; set; }

    /// <summary>Industry group as the notice reports it, e.g. "Pooled Investment Fund".</summary>
    public string IndustryGroup { get; set; }

    public DateOnly? FromDate { get; set; }
    public DateOnly? ToDate { get; set; }
}
