using System.ComponentModel.DataAnnotations;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// Whether the 13F positions still reported under a candidate number at a quarter-end after its change
/// are at the price of the number that replaced it. It is evidence only: no holding follows from it. A
/// candidate's rows end before its first such quarter-end that the archives were not read for whole.
/// </summary>
[PrimaryKey(nameof(CandidateId), nameof(ReportDate))]
public class LateCusipQuarter
{
    /// <summary>The decimals the prices and the factor are stored with.</summary>
    public const int Decimals = 6;

    public Guid CandidateId { get; set; }

    public virtual CusipHandoverCandidate Candidate { get; set; }

    public DateOnly ReportDate { get; set; }

    /// <summary>The number of the chain in use at the quarter-end; null when none had started.</summary>
    [MaxLength(9)]
    public string LiveCusip { get; set; }

    /// <summary>The first quarter-end after the change, which needs three rows instead of two.</summary>
    public bool IsFirstQuarter { get; set; }

    public int LateFilers { get; set; }

    public int LiveFilers { get; set; }

    /// <summary>The filers of the live number that have a usable price there and no late row.</summary>
    public int LivePriceFilers { get; set; }

    public int FilersWithBoth { get; set; }

    /// <summary>Their median price in dollars; null when they are too few.</summary>
    [Precision(28, Decimals)]
    public decimal? LivePrice { get; set; }

    /// <summary>Null when the quarter-end is tested.</summary>
    public LateCusipUntestedReason? UntestedReason { get; set; }

    public int PricedRows { get; set; }

    /// <summary>Rows that repeat an earlier price, which are set aside.</summary>
    public int StaleRows { get; set; }

    /// <summary>Rows at the live price.</summary>
    public int FitRows { get; set; }

    /// <summary>The most of the other rows that agree with each other on a price.</summary>
    public int GroupSize { get; set; }

    [Precision(28, Decimals)]
    public decimal? GroupPrice { get; set; }

    public bool IsTested { get; set; }

    /// <summary>Enough rows share a price that is not the issuer's.</summary>
    public bool IsBreached { get; set; }

    /// <summary>Tested without a breach, with at least two rows at the live price.</summary>
    public bool IsClean { get; set; }

    /// <summary>A breach here or earlier stands: no two clean tests in a row have followed it.</summary>
    public bool IsHeld { get; set; }

    /// <summary>New shares for each old one over the splits since the change; null without one, or when a ratio is not known.</summary>
    [Precision(28, Decimals)]
    public decimal? SplitFactor { get; set; }

    /// <summary>Rows whose count was still from before the splits.</summary>
    public int UnitsConverted { get; set; }

    /// <summary>Rows whose price fits neither side of the splits; they are tested as filed.</summary>
    public int UnitsUnclear { get; set; }

    /// <summary>
    /// The columns that begin so repeat the test with the counts as filed and each value in the unit,
    /// dollars or thousands, that brings it nearer the live price.
    /// </summary>
    public int NearestPricedRows { get; set; }

    public int NearestStaleRows { get; set; }

    public int NearestFitRows { get; set; }

    public int NearestGroupSize { get; set; }

    [Precision(28, Decimals)]
    public decimal? NearestGroupPrice { get; set; }

    public bool NearestIsTested { get; set; }

    public bool NearestIsBreached { get; set; }

    public bool NearestIsClean { get; set; }

    public bool NearestIsHeld { get; set; }

    /// <summary>The two tests disagree on whether the quarter-end is tested, breached, clean or held.</summary>
    public bool ReadingsDiffer { get; set; }

    /// <summary>The last day of the newest archive that both numbers were read through.</summary>
    public DateOnly ArchivesReadThrough { get; set; }

    public int RuleVersion { get; set; }

    /// <summary>When the figures last changed, not when they were last computed.</summary>
    public DateTime ComputedAt { get; set; }
}
