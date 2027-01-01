using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// The stored rows of one dataset that share one outcome under an
/// <see cref="EquityListingCompanySymbolStart"/>, as the last refresh found them: what it would move,
/// and what it leaves alone with the reason. An enabled refresh lists only what is left after it.
/// </summary>
[Index(nameof(EquityListingId), nameof(Ticker))]
public class EquityListingCompanySymbolRows
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityListingId { get; set; }
    public virtual EquityListing Listing { get; set; }

    [Required, MaxLength(32)]
    public string Ticker { get; set; }

    public CompanySymbolDataset Dataset { get; set; }

    public CompanySymbolRowOutcome Outcome { get; set; }

    // The closed listing the rows belong to; null when they are unresolved.
    public Guid? ClosedEquityListingId { get; set; }
    public virtual EquityListing ClosedListing { get; set; }

    // The first and the last date of the rows, and how many there are.
    public DateOnly FirstOn { get; set; }
    public DateOnly LastOn { get; set; }
    public int RowCount { get; set; }
}
