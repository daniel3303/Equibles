using Equibles.Holdings.Data.Models;

namespace Equibles.Holdings.Repositories.Models;

public class MarketWideStockActivity
{
    public Guid CommonStockId { get; set; }

    /// <summary>
    /// The exchange-traded product a ranking row stands for; null for an issuer row and for the
    /// row of an issuer's other lines. One issuer can have many rows, so nothing may key a ranking
    /// by the issuer alone (<see cref="Security"/>).
    /// </summary>
    public Guid? EquityListingId { get; set; }

    /// <summary>The product's symbol when it was ranked, null with the listing.</summary>
    public string ProductTicker { get; set; }

    public long CurrentShares { get; set; }
    public long PreviousShares { get; set; }
    public long CurrentValue { get; set; }
    public long PreviousValue { get; set; }
    public int CurrentFilerCount { get; set; }
    public int PreviousFilerCount { get; set; }

    // The part of each total held by filers without a 13F for the other quarter (a first 13F, a
    // return after a gap, a filer not yet filed or filing under confidential treatment). A
    // missing filing is no trade, so the deltas and the buy and sell boards leave it out.
    public long UnmatchedCurrentShares { get; set; }
    public long UnmatchedPreviousShares { get; set; }
    public long UnmatchedCurrentValue { get; set; }
    public long UnmatchedPreviousValue { get; set; }

    /// <summary>
    /// The parts of the share totals by listed symbol, for restating splits. A ranking row carries
    /// only its own: the lines no product claims, and none for a product.
    /// </summary>
    public IReadOnlyList<StockQuarterlyListingActivity> ListingShares { get; set; } = [];

    /// <summary>
    /// The symbols that a line in a company row's totals shares with another security of the issuer,
    /// so a split under one cannot be told to belong to these shares.
    /// </summary>
    public IReadOnlyList<string> ReusedSymbols { get; set; } = [];

    /// <summary>
    /// The totals hold shares <see cref="ListingShares"/> does not state, as those of a line filed
    /// under a symbol a product uses too: a split of any line then leaves them on no one basis.
    /// </summary>
    public bool HasUnlistedShares { get; set; }

    /// <summary>
    /// The two quarters' share counts cannot be put on one split basis: the share figures hold what
    /// was filed and state no change. The value and filer figures stand.
    /// </summary>
    public bool SharesUnavailable { get; set; }

    public RankedSecurity Security => new(CommonStockId, EquityListingId);

    // Changes over the filers with a 13F in both quarters.
    public long DeltaShares =>
        (CurrentShares - UnmatchedCurrentShares) - (PreviousShares - UnmatchedPreviousShares);
    public long DeltaValue =>
        (CurrentValue - UnmatchedCurrentValue) - (PreviousValue - UnmatchedPreviousValue);
}
