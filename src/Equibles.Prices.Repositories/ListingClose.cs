namespace Equibles.Prices.Repositories;

/// <summary>One session's close of a listing.</summary>
public class ListingClose
{
    public Guid EquityListingId { get; set; }

    public DateOnly Date { get; set; }

    public decimal Close { get; set; }
}
