using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Data.Models;

/// <summary>One source leg, before the import combines numbers of the same share.</summary>
[Index(nameof(EquityIssuerId), nameof(Cusip), nameof(ReportDate))]
[Index(nameof(FilerCik), nameof(ReportDate), nameof(FilingDate))]
[Index(nameof(Cusip), nameof(ReportDate))]
[Index(nameof(IsLate), nameof(CheckedAt))]
public class LateCusipPosition
{
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(32)]
    public string AccessionNumber { get; set; }

    [Required, MaxLength(9)]
    public string Cusip { get; set; }

    public ShareType ShareType { get; set; }
    public OptionType? OptionType { get; set; }
    public Guid EquityIssuerId { get; set; }
    public Guid? EquitySecurityId { get; set; }
    public Guid? InstitutionalHolderId { get; set; }

    [Required, MaxLength(16)]
    public string FilerCik { get; set; }

    public DateOnly FilingDate { get; set; }
    public DateOnly ReportDate { get; set; }
    public bool IsAmendment { get; set; }
    public bool IsAddition { get; set; }
    public bool IsLate { get; set; }
    public bool SourceComplete { get; set; }
    public bool Repaired { get; set; }
    public DateTime CheckedAt { get; set; }
    public bool IsApplied { get; set; }

    [MaxLength(32)]
    public string SupersededBy { get; set; }

    // A live-only addition can leave no position evidence of its own. Its absence cannot
    // distinguish a replaced key from a restatement of the entire book.
    public bool? SupersededByAddition { get; set; }

    [MaxLength(32)]
    public string DisplacedAccession { get; set; }
    public DateOnly? DisplacedFilingDate { get; set; }

    // Historical stamps, not foreign keys: a collision can retire the series that made the decision.
    public Guid? SeriesId { get; set; }
    public long? DecisionVersion { get; set; }
    public LatePositionReason Reason { get; set; }
    public bool CarriesOffPrice { get; set; }

    [MaxLength(9)]
    public string LiveCusip { get; set; }

    public decimal? LivePrice { get; set; }
    public decimal? PriorPrice { get; set; }
    public long RawShares { get; set; }
    public long? RawValue { get; set; }
    public bool InDollars { get; set; }
    public bool UnitCorroborated { get; set; }
    public decimal? SplitFactor { get; set; }
    public long AdjustedShares { get; set; }
    public long PublishedShares { get; set; }
    public long? PublishedFiledValue { get; set; }
    public long PublishedValue { get; set; }

    [MaxLength(9)]
    public string StoredCusip { get; set; }

    [MaxLength(32)]
    public string ListedTicker { get; set; }

    /// <summary>Each original manager attribution, discretion, vote, quantity and value.</summary>
    [Required, Column(TypeName = "jsonb")]
    public string SourceLegs { get; set; }
}
