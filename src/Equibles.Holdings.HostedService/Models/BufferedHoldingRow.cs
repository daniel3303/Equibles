using Equibles.Holdings.HostedService.Services;
using Equibles.Holdings.Data.Models;

namespace Equibles.Holdings.HostedService.Models;

/// <summary>
/// One INFOTABLE row parsed for the current filing, buffered until the
/// accession boundary so per-filing sanity checks (the duplicated share-count
/// column repair) can see the whole filing before rows merge into upsert
/// batches.
/// </summary>
public class BufferedHoldingRow
{
    internal LateSourcePart Source { get; set; }
    internal bool IsLateNumber { get; set; }
    internal bool UnreliableCount { get; set; }
    internal bool Dropped { get; set; }
    public InstitutionalHolding Holding { get; set; }
    public HoldingManagerEntry ManagerEntry { get; set; }

    /// <summary>
    /// The position's market value exactly as filed (SEC <c>VALUE</c> column);
    /// 0 when the column is absent. Used only to cross-check the share count —
    /// persisted values are always derived from shares × closing price.
    /// </summary>
    public long ReportedValue { get; set; }
}
