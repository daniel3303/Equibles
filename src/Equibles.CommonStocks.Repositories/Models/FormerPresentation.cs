namespace Equibles.CommonStocks.Repositories.Models;

/// <summary>A line that once presented its company and no longer does.</summary>
public class FormerPresentation
{
    public Guid ListingId { get; set; }

    public Guid EquityIssuerId { get; set; }
}
