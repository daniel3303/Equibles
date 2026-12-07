using System.ComponentModel.DataAnnotations;
using Equibles.CommonStocks.Data.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// An issuer continued under a successor registrant's CIK, written in the same transaction as the
/// CIK move. <see cref="HandoverOn"/> is the day SEC's directory began listing the ticker under the
/// successor; evidence settled before it describes the predecessor's share. The released CUSIP and
/// ISIN are what the move took off the presentation security, null when nothing was released.
/// </summary>
[Index(nameof(EquityIssuerId), nameof(SuccessorCik), IsUnique = true)]
public class EquityIssuerSuccession
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }

    public virtual EquityIssuer Issuer { get; set; }

    [Required]
    [MaxLength(10)]
    public string PredecessorCik { get; set; }

    [Required]
    [MaxLength(10)]
    public string SuccessorCik { get; set; }

    [Required]
    [MaxLength(TickerNormalizer.MaxListedLength)]
    public string Ticker { get; set; }

    public DateOnly HandoverOn { get; set; }

    [MaxLength(9)]
    public string ReleasedCusip { get; set; }

    [MaxLength(12)]
    public string ReleasedIsin { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
