namespace Equibles.Integrations.Euronext.Models;

public class EuronextProductPage
{
    public int TotalRecords { get; set; }
    public List<EuronextProductListing> Listings { get; set; } = [];
}
