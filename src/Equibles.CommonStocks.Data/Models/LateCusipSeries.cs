using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>
/// A replaced number of an issuer whose later 13F positions are watched, while it is a candidate and
/// after it became an alias, with the numbers that followed it. It is evidence only: no holding or
/// resolution follows from it.
/// </summary>
[Index(nameof(EquityIssuerId), nameof(Cusip), IsUnique = true)]
public class LateCusipSeries
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }

    public virtual EquityIssuer Issuer { get; set; }

    /// <summary>In uppercase.</summary>
    [Required]
    [MaxLength(9)]
    public string Cusip { get; set; }

    /// <summary>False once neither a covered candidate nor a proven alias stands behind it.</summary>
    public bool IsActive { get; set; }

    /// <summary>An alias stands behind it. One issuer alone can have such an active row for a number.</summary>
    public bool IsConverted { get; set; }

    /// <summary>Last settlement day of the number. Without it the quarter window stays unknown.</summary>
    public DateOnly? LastSettledOn { get; set; }

    /// <summary>The last quarter-end before the next number's first day, or before the day after the last one.</summary>
    public DateOnly? QuarterBefore { get; set; }

    /// <summary>The quarter-end that follows <see cref="QuarterBefore"/>.</summary>
    public DateOnly? QuarterAfter { get; set; }

    /// <summary>The number after this one and those that replace it in turn, in the order they start.</summary>
    public List<string> ChainCusips { get; set; } = [];

    /// <summary>The first settlement day of each of <see cref="ChainCusips"/>.</summary>
    public List<DateOnly> ChainStartsOn { get; set; } = [];

    /// <summary>Only a complete chain is judged.</summary>
    public LateCusipChainStatus ChainStatus { get; set; }

    /// <summary>
    /// Advances with every change a decision about the number's positions can rest on. Only
    /// <c>EquityIdentityManager</c> and <c>LateCusipQuarterService</c> write it, under the issuer's lock.
    /// </summary>
    public long DecisionVersion { get; set; } = 1;

    /// <summary>
    /// The first elapsed quarter-end after <see cref="LastSettledOn"/> whose archives are not all read;
    /// null when all are.
    /// </summary>
    public DateOnly? StopsBefore { get; set; }

    /// <summary>A digest of the issuer's split events it was last judged with; null before that.</summary>
    [MaxLength(64)]
    public string SplitEvidence { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
