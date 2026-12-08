using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// One move of a company's presentation from one line to another, written in the save that makes it by
/// <see cref="EquityPresentationMoveRecorder"/>. A move onto a line of another security, currency or quote unit
/// withholds the presented security's market cap and keeps the withheld pair here until a restatement states it on the
/// new line, or a fresher pair makes it moot (<see cref="SettledAt"/>).
/// </summary>
[Index(nameof(FromListingId))]
[Index(nameof(EquityIssuerId))]
public class EquityPresentationMove
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }

    public virtual EquityIssuer Issuer { get; set; }

    // Plain keys: a listing merge removes the retired line, and the trail outlives it.
    public Guid FromListingId { get; set; }

    public Guid ToListingId { get; set; }

    public DateTime MovedAt { get; set; }

    public long? WithheldSharesOutstanding { get; set; }

    public double? WithheldMarketCapitalization { get; set; }

    public DateTime? SettledAt { get; set; }
}
