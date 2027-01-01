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
    /// Set where the issuer's listing rows cannot give the security's shares, because one of its
    /// symbols has named more than one security; null when they can.
    /// </summary>
    public ProductShares Shares { get; set; }

    public long CurrentValue { get; set; }
    public long PreviousValue { get; set; }
    public long UnmatchedCurrentValue { get; set; }
    public long UnmatchedPreviousValue { get; set; }
    public int CurrentFilerCount { get; set; }
    public int PreviousFilerCount { get; set; }
    public int NewFilerCount { get; set; }
    public int SoldOutFilerCount { get; set; }
}

public record ProductShares(
    long Current,
    long Previous,
    long UnmatchedCurrent,
    long UnmatchedPrevious
);

/// <summary>
/// The ranked securities of every issuer with an exchange-traded product.
/// </summary>
/// <param name="IssuerIds">
/// The issuers these rows rank, with or without one: none of them ranks by its issuer row.
/// </param>
/// <param name="Symbols">
/// The symbols of their products: a position under one never belongs to the issuer's other lines
/// for want of a row of its own.
/// </param>
/// <param name="UnresolvedPositions">
/// The positions left out of every row, by the reused symbol whose security nothing settles.
/// </param>
public record ProductActivitySet(
    IReadOnlyList<ProductActivity> Rows,
    IReadOnlySet<Guid> IssuerIds,
    IReadOnlySet<(Guid EquityIssuerId, string Ticker)> Symbols,
    IReadOnlyDictionary<(Guid EquityIssuerId, string Ticker), int> UnresolvedPositions
);
