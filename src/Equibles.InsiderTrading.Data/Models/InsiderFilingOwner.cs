namespace Equibles.InsiderTrading.Data.Models;

/// <summary>One reporting person of a Form 3, 4 or 5, as the document's reportingOwner names them.</summary>
public class InsiderFilingOwner
{
    /// <summary>The person's CIK without leading zeros.</summary>
    public string Cik { get; set; }

    public string Name { get; set; }
}
