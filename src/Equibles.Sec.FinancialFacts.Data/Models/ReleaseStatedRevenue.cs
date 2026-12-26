using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.FinancialFacts.Data.Models;

/// <summary>
/// What a company's year-end releases state of one fiscal year's fourth quarter of total revenue, looked up
/// for a year a later report restates (<see cref="Statements.FirstFiledReleaseChecks"/>). A row without
/// figures was looked up too: the releases state none, state two, one still has no text, or none is stored. Amounts are as
/// printed, at the release's own scale.
/// </summary>
[Index(nameof(EquityIssuerId), nameof(PeriodEnd))]
public class ReleaseStatedRevenue
{
    /// <summary>Version of the reading rule. Raising it looks every year up again.</summary>
    public const int CurrentVersion = 2;

    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid EquityIssuerId { get; set; }

    /// <summary>The fiscal year's last day as filed, which is the quarter's.</summary>
    public DateOnly PeriodEnd { get; set; }

    public int Version { get; set; }

    /// <summary>
    /// The stored texts the row was read from. Another one since, by a new release or a replaced text, means the
    /// year is looked up again.
    /// </summary>
    [Required]
    [MaxLength(64)]
    public string TextsFingerprint { get; set; }

    [Column(TypeName = "numeric")]
    public decimal? Quarter { get; set; }

    [Column(TypeName = "numeric")]
    public decimal? Year { get; set; }

    /// <summary>
    /// The currency the year is filed in, which the release was read for; null where the year is filed in two, and
    /// then the figures compare with neither.
    /// </summary>
    [MaxLength(32)]
    public string Unit { get; set; }

    /// <summary>How far the printed quarter can stand from the exact one.</summary>
    [Column(TypeName = "numeric")]
    public decimal QuarterRounding { get; set; }

    [Column(TypeName = "numeric")]
    public decimal YearRounding { get; set; }

    /// <summary>The release's 8-K; null where no release states the quarter.</summary>
    public Guid? DocumentId { get; set; }

    /// <summary>Line of the release text the quoted row stands on (1-based).</summary>
    public int SourceLine { get; set; }

    /// <summary>The row as the release prints it.</summary>
    [MaxLength(512)]
    public string SourceRow { get; set; }

    public DateTime CreationTime { get; set; } = DateTime.UtcNow;
}
