using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Data.Models;

/// <summary>
/// A compact book of an issuer's as-filed common-share lines. The arrays share one ordinal per
/// source line: summing raw shares first would change the rounding of split-adjusted positions.
/// Holder identity, metrics, filing coverage and splits are resolved by the reader in its snapshot.
/// </summary>
[PrimaryKey(nameof(EquityIssuerId), nameof(ReportDate))]
[Index(nameof(ReportDate))]
public class Stock13FQuarterSummary
{
    public Guid EquityIssuerId { get; set; }
    public DateOnly ReportDate { get; set; }
    public long PositionRevision { get; set; }
    public long TruncateRevision { get; set; }
    public string TriggerGeneration { get; set; }
    public DateTime? AttemptedAt { get; set; }
    public bool IsOversized { get; set; }
    public Guid[] Holders { get; set; }
    public string[] ListedTickers { get; set; }
    public long[] Shares { get; set; }
    public long[] Values { get; set; }
    public bool[] Unvalued { get; set; }
    public DateOnly[] FilingDates { get; set; }
    public string[] Accessions { get; set; }
}
