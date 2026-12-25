using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// A line its exchange replaced with a new ISIN of the same company and share class under another symbol, and the
/// listing that trades on for it. Read only to answer the replaced line's symbol: the two stay separate securities,
/// and no price, holding, identifier or trading period passes between them.
/// </summary>
[PrimaryKey(nameof(MarketIdentifierCode), nameof(ReplacedIsin))]
[Index(nameof(Ticker), nameof(MarketIdentifierCode))]
public class EquityListingSuccession
{
    [Required, MaxLength(4)]
    public string MarketIdentifierCode { get; set; }

    [Required, MaxLength(12)]
    public string ReplacedIsin { get; set; }

    // The symbol the replaced line had on the venue.
    [Required, MaxLength(32)]
    public string Ticker { get; set; }

    public Guid EquityListingId { get; set; }
    public virtual EquityListing Listing { get; set; }

    // What the evidence proved the listing to be. A directory can later move a listing to another security, a security to
    // another ISIN or company; the claim answers only while the listing is still this one. No foreign key: a move
    // leaves the claim silent rather than blocked, and an issuer merge carries it by its merge rule.
    [Required, MaxLength(12)]
    public string SuccessorIsin { get; set; }
    public Guid EquityIssuerId { get; set; }

    public EquityListingSuccessionEvidence Evidence { get; set; }

    // The notice's address, or the register rows the succession was read from.
    [Required, MaxLength(256)]
    public string EvidenceSource { get; set; }

    // The first day the venue admits the new ISIN; the register's date can precede the first trade.
    public DateOnly EffectiveOn { get; set; }

    public DateTime RecordedAt { get; set; } = DateTime.UtcNow;
}
