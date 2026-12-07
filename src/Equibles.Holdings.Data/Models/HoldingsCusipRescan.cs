using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Data.Models;

[Index(nameof(CompletedAt), nameof(RequestedAt))]
public class HoldingsCusipRescan
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid EquityIssuerId { get; set; }

    [MaxLength(32)]
    public string Ticker { get; set; }

    [MaxLength(32)]
    public string PreviousCusip { get; set; }

    [MaxLength(32)]
    public string Cusip { get; set; }

    /// <summary>The CUSIPs whose resolved security the change altered, with the other CUSIPs of the listings they left or joined; null or empty on a request that does not say, which is scanned for every CUSIP its issuer claims.</summary>
    public List<string> ChangedCusips { get; set; } = [];
    public DateTime RequestedAt { get; set; } = DateTime.UtcNow;
    public DateOnly? ScannedThrough { get; set; }

    /// <summary>The scan rule that wrote <see cref="ScannedThrough"/> and <see cref="CompletedAt"/>; neither is trusted under an older rule.</summary>
    public int ScanRuleVersion { get; set; }
    public DateTime? CompletedAt { get; set; }
}
