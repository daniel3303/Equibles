using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// A symbol that named this exact listing before its current one, over the dates its issuer's own
/// SEC cover pages prove. A source row under that symbol dated within the span belongs to the
/// listing, so an import that maps today's symbols onto every historical file files it here too.
/// </summary>
[PrimaryKey(nameof(EquityListingId), nameof(Ticker))]
public class EquityListingFormerSymbol
{
    public Guid EquityListingId { get; set; }
    public virtual EquityListing Listing { get; set; }

    // Separator-free and uppercase, as the cover pages state it.
    [Required, MaxLength(32)]
    public string Ticker { get; set; }

    public DateOnly HeldFrom { get; set; }

    public DateOnly HeldThrough { get; set; }

    [Required, MaxLength(64)]
    public string EvidenceSource { get; set; }

    public DateTime RecordedAt { get; set; } = DateTime.UtcNow;
}
