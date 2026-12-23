namespace Equibles.Holdings.Repositories.Models;

/// <summary>How many distinct 13F filers gave one issuer's CUSIP this title of class.</summary>
public class ClassTitleFilers
{
    public Guid EquityIssuerId { get; set; }

    public string Cusip { get; set; }

    public string Title { get; set; }

    public int Filers { get; set; }
}
