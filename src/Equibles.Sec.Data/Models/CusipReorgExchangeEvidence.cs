using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// What one filing states about the exchange of an earlier registrant's shares for the issuer's. It is
/// evidence about a number that is refused as the earlier registrant's, and decides nothing by itself.
/// </summary>
[Index(nameof(EquityIssuerId), nameof(Cusip), nameof(AccessionNumber), IsUnique = true)]
public class CusipReorgExchangeEvidence
{
    public const int ExcerptLength = 4000;
    public const int ClassKeyLength = 48;

    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }

    public virtual EquityIssuer Issuer { get; set; }

    /// <summary>The old number, in uppercase.</summary>
    [Required]
    [MaxLength(9)]
    public string Cusip { get; set; }

    /// <summary>Without leading zeros.</summary>
    [Required]
    [MaxLength(16)]
    public string PredecessorCik { get; set; }

    /// <summary>
    /// The class of the number when the filing was read (<see cref="CusipOneForOneShadow.OldClassKey"/>).
    /// The reading counts only while the number is still read as that class.
    /// </summary>
    [MaxLength(ClassKeyLength)]
    public string OldClassKey { get; set; }

    /// <summary>The last day of the number when the filing was read, on which it depends as well.</summary>
    public DateOnly LastSettledOn { get; set; }

    [Required]
    [MaxLength(32)]
    public string AccessionNumber { get; set; }

    [Required]
    [MaxLength(32)]
    public string Form { get; set; }

    public DateOnly FiledDate { get; set; }

    /// <summary>The passage the reading rests on, as filed.</summary>
    [MaxLength(ExcerptLength)]
    public string Excerpt { get; set; }

    [MaxLength(1000)]
    public string Parties { get; set; }

    [MaxLength(500)]
    public string ShareClasses { get; set; }

    /// <summary>The day the exchange took effect.</summary>
    public DateOnly? EffectiveDate { get; set; }

    public ReorgExchangeStatus Status { get; set; }

    public int ReaderVersion { get; set; }

    /// <summary>When the second reading was made; null while there is one alone.</summary>
    public DateTime? ValidatedAt { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
