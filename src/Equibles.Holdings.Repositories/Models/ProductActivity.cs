namespace Equibles.Holdings.Repositories.Models;

/// <summary>
/// The value and filer figures of one ranked security of an issuer with an exchange-traded
/// product. A null listing is the issuer's other lines, each filer counted once across them.
/// </summary>
public class ProductActivity
{
    public Guid EquityIssuerId { get; set; }
    public Guid? EquityListingId { get; set; }
    public string ProductTicker { get; set; }

    /// <summary>
    /// The security that held the symbol at the previous quarter end, where another holds it now.
    /// Its figures are the previous positions and what the open window carries of them.
    /// </summary>
    public bool IsPredecessor { get; set; }

    /// <summary>Shares reported for the current quarter, nothing carried forward.</summary>
    public long FiledShares { get; set; }
    public long UnmatchedFiledShares { get; set; }
    public long CurrentValue { get; set; }
    public long PreviousValue { get; set; }
    public long UnmatchedCurrentValue { get; set; }
    public long UnmatchedPreviousValue { get; set; }
    public int CurrentFilerCount { get; set; }
    public int PreviousFilerCount { get; set; }
    public int NewFilerCount { get; set; }
    public int SoldOutFilerCount { get; set; }
}
