using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// The fourth quarter's earnings per share as a year-end release states it, beside the full-year
/// figures of the same rows. A filer never tags a fourth quarter, so this is the only place the
/// company states it. The release is unaudited: a reader proves the full year and the quarter's
/// income against the periodic reports before using a figure. Amounts are as printed, at the
/// release's own scale and on the share basis of the day it was filed.
/// </summary>
[Index(nameof(ReleaseStatementReadId), IsUnique = true)]
[Index(nameof(EquityIssuerId), nameof(PeriodEnd))]
public class ReleaseStatedQuarter
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ReleaseStatementReadId { get; set; }
    public virtual ReleaseStatementRead Read { get; set; }

    public Guid EquityIssuerId { get; set; }

    /// <summary>The release's 8-K, repeated from the read so a figure cites it without a join.</summary>
    public Guid DocumentId { get; set; }

    public DateOnly FiledDate { get; set; }

    /// <summary>The fiscal year's last day, which is the quarter's.</summary>
    public DateOnly PeriodEnd { get; set; }

    [Column(TypeName = "numeric")]
    public decimal BasicEps { get; set; }

    /// <summary>Null where the release prints no diluted row.</summary>
    [Column(TypeName = "numeric")]
    public decimal? DilutedEps { get; set; }

    [Column(TypeName = "numeric")]
    public decimal YearBasicEps { get; set; }

    [Column(TypeName = "numeric")]
    public decimal? YearDilutedEps { get; set; }

    /// <summary>The quarter's income the basic figure and the basic share count give, as printed.</summary>
    [Column(TypeName = "numeric")]
    public decimal Income { get; set; }

    [Column(TypeName = "numeric")]
    public decimal YearIncome { get; set; }

    /// <summary>Line of the release text the quoted row stands on (1-based).</summary>
    public int SourceLine { get; set; }

    /// <summary>The per-share row as the release prints it.</summary>
    [Required]
    [MaxLength(512)]
    public string SourceRow { get; set; }
}
