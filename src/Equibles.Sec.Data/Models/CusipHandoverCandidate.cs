using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// A number the fails archive has and no security, claim or alias holds, offered to one issuer by
/// its own evidence. Nothing here says the number is the issuer's. A row that is no longer offered is
/// closed and keeps what was known of it.
/// </summary>
[Index(nameof(EquityIssuerId), nameof(Cusip), IsUnique = true)]
[Index(nameof(Cusip))]
public class CusipHandoverCandidate
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }

    public virtual EquityIssuer Issuer { get; set; }

    [Required]
    [MaxLength(9)]
    public string Cusip { get; set; }

    /// <summary>The symbol the number is read under, as the fails archive spells it.</summary>
    [Required]
    [MaxLength(32)]
    public string Symbol { get; set; }

    /// <summary>The issuer's own cover page states the symbol while the number traded under it.</summary>
    public bool IsStated { get; set; }

    /// <summary>On one symbol, the number ends where one of the issuer's numbers begins.</summary>
    public bool IsContinued { get; set; }

    /// <summary>First settlement day under <see cref="Symbol"/>.</summary>
    public DateOnly FirstSettledOn { get; set; }

    /// <summary>Last settlement day of the stretch, further symbols of the same number included.</summary>
    public DateOnly LastSettledOn { get; set; }

    /// <summary>The number that begins where this one ends; null when none of the issuer's does.</summary>
    [MaxLength(9)]
    public string NextCusip { get; set; }

    public DateOnly? NextStartsOn { get; set; }

    /// <summary>The number of the chain that trades at <see cref="QuarterAfter"/>.</summary>
    [MaxLength(9)]
    public string NextCusipAtQuarterAfter { get; set; }

    /// <summary>The last quarter-end before the next number's first day, or before the day after the last one.</summary>
    public DateOnly QuarterBefore { get; set; }

    /// <summary>The quarter-end that follows <see cref="QuarterBefore"/>.</summary>
    public DateOnly QuarterAfter { get; set; }

    /// <summary>
    /// The numbers whose 13F filings around the handover are stored beside this one's: those that
    /// follow it, or each of the issuer's own when nothing does.
    /// </summary>
    public List<string> ComparedCusips { get; set; } = [];

    /// <summary>
    /// The number after this one and those that replace it in turn, in the order they start; null in a
    /// row described before rule version 2.
    /// </summary>
    public List<string> ChainCusips { get; set; } = [];

    /// <summary>The first settlement day of each of <see cref="ChainCusips"/>.</summary>
    public List<DateOnly> ChainStartsOn { get; set; } = [];

    /// <summary>Kind, class letter and source of the number's reading; null when unread.</summary>
    [MaxLength(48)]
    public string OldClass { get; set; }

    /// <summary>The number reads as something other than common stock, so no evidence is gathered for it.</summary>
    public bool IsNotCommon { get; set; }

    public int RuleVersion { get; set; }

    public DateOnly FirstSeenOn { get; set; }

    public DateOnly LastSeenOn { get; set; }

    /// <summary>Null while the number is offered.</summary>
    public DateOnly? ClosedOn { get; set; }

    public CusipCandidateClosure? ClosedReason { get; set; }
}
