using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Data.Models;

/// <summary>
/// One security's row in the market-wide 13F rankings for a quarter: each exchange-traded product
/// on its own, and an issuer's other lines together. <see cref="StockQuarterlyActivity"/> sums an
/// issuer's lines, so a fund trust ranks there as one stock with every fund's holders added up;
/// <see cref="StockQuarterlyListingActivity"/> splits every line, so a company with two share
/// classes would rank twice, and distinct filers cannot be added back together.
/// </summary>
/// <remarks>
/// Written beside the issuer rows by HoldingsAggregateRefreshService, in one transaction and with
/// one <see cref="ComputedAt"/>, for the closed quarters and the open filing window. Every figure
/// means what it means on the issuer row. Derived and recomputed with its quarter, so neither id
/// carries a foreign key.
/// </remarks>
[Index(nameof(ReportDate), nameof(IsCombined))]
public class StockQuarterlyRankingActivity
{
    // Set here, since an upsert leaves a database-generated key out of its insert.
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }

    /// <summary>
    /// The product this row ranks, held as its listing so a symbol used again later never renames
    /// it. Null for the row of an issuer's other lines.
    /// </summary>
    public Guid? EquityListingId { get; set; }

    /// <summary>
    /// The product's <see cref="StockQuarterlyListingActivity.PriceSeriesTicker"/>, null with
    /// <see cref="EquityListingId"/>: the issuer's listing rows that no product row names belong
    /// to its other lines, except those under a symbol more than one security has used. There each
    /// security's row holds only the positions a CUSIP or a listing date gives it, and a position
    /// neither settles has no row, so the rows can sum to less than the listing row.
    /// </summary>
    [MaxLength(32)]
    public string ProductTicker { get; set; }

    public DateOnly ReportDate { get; set; }

    /// <summary>The open filing window's carry-forward view, as on the listing row.</summary>
    public bool IsCombined { get; set; }

    public DateOnly? PreviousReportDate { get; set; }

    public long CurrentShares { get; set; }
    public long PreviousShares { get; set; }
    public long CurrentValue { get; set; }
    public long PreviousValue { get; set; }

    public long UnmatchedCurrentShares { get; set; }
    public long UnmatchedPreviousShares { get; set; }
    public long UnmatchedCurrentValue { get; set; }
    public long UnmatchedPreviousValue { get; set; }

    public int CurrentFilerCount { get; set; }
    public int PreviousFilerCount { get; set; }
    public int NewFilerCount { get; set; }
    public int SoldOutFilerCount { get; set; }

    public DateTime ComputedAt { get; set; } = DateTime.UtcNow;
}
