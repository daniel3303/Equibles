using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Data.Models;

/// <summary>
/// A filing one <see cref="HoldingsCusipRescan"/> queued and still owes. The row goes with the
/// filing's resolution, so the request's issuers are complete once none is left.
/// </summary>
[PrimaryKey(nameof(RescanId), nameof(AccessionNumber))]
[Index(nameof(AccessionNumber))]
public class HoldingsRescanFiling
{
    public Guid RescanId { get; set; }

    [MaxLength(32)]
    public string AccessionNumber { get; set; }
}
