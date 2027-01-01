using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Data.Models;

/// <summary>An issuer awaiting ordered recovery, independent of the CUSIP rescan frontier.</summary>
[PrimaryKey(nameof(EquityIssuerId), nameof(AccessionNumber))]
[Index(nameof(AccessionNumber))]
public class HoldingsLateRecoveryFiling
{
    public Guid EquityIssuerId { get; set; }

    [MaxLength(32)]
    public string AccessionNumber { get; set; }
}
