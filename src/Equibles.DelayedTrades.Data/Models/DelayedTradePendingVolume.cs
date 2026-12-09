using System.ComponentModel.DataAnnotations;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.DelayedTrades.Data.Models;

// The volume a listing traded in a session before its first price-forming print, held until that print gives it a
// reading. Only a venue read part by part needs it: each poll folds new parts into the readings, and a trade a
// reading cannot yet take (a retail fill before the open) would otherwise drop out of the session's volume.
[Index(nameof(MarketCode))]
public class DelayedTradePendingVolume
{
    [Key]
    public Guid EquityListingId { get; set; }
    public virtual EquityListing Listing { get; set; }

    [Required, MaxLength(32)]
    public string MarketCode { get; set; }

    public DateOnly SessionDate { get; set; }
    public long Volume { get; set; }
    public long LitVolume { get; set; }
    public int PrintCount { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
