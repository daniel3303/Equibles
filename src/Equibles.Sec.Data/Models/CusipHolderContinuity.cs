using System.ComponentModel.DataAnnotations;
using Equibles.CommonStocks.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// Whether the institutions that reported a candidate number went on to report the number it is
/// compared with, from the original 13F filings of the quarterly archives. No row means that the
/// archives were not read whole for both numbers yet, or end before the reports of the last
/// quarter-end compared were due, never that the holders left.
/// </summary>
[PrimaryKey(nameof(CandidateId), nameof(ComparedCusip))]
public class CusipHolderContinuity
{
    public Guid CandidateId { get; set; }

    public virtual CusipHandoverCandidate Candidate { get; set; }

    [MaxLength(9)]
    public string ComparedCusip { get; set; }

    /// <summary>The quarter-end the old number is read at.</summary>
    public DateOnly QuarterBefore { get; set; }

    /// <summary>The quarter-end the other number is read at.</summary>
    public DateOnly QuarterAfter { get; set; }

    /// <summary>The first quarter-end compared; the window follows from it and the two above.</summary>
    public DateOnly ComparedFrom { get; set; }

    public int Before { get; set; }

    public int After { get; set; }

    public int Common { get; set; }

    public int SameCount { get; set; }

    public int AtRatio { get; set; }

    /// <summary>New shares for each old one, "1/10" for one in ten; null when no filer is at one.</summary>
    [MaxLength(32)]
    public string Ratio { get; set; }

    public bool Contradicted { get; set; }

    public bool Shown { get; set; }

    public bool ShownForSuccession { get; set; }

    public CancelledShareBar CancelledShare { get; set; }

    /// <summary>
    /// The first quarter-end of the window at which the other number has more filers. The figures
    /// below compare it with the one before; they are null when there is none, or no earlier one.
    /// </summary>
    public DateOnly? MovedOn { get; set; }

    public int? MovedBefore { get; set; }

    public int? MovedAfter { get; set; }

    public int? MovedCommon { get; set; }

    public int? MovedSameCount { get; set; }

    public int? MovedAtRatio { get; set; }

    [MaxLength(32)]
    public string MovedRatio { get; set; }

    public bool? MovedContradicted { get; set; }

    public bool? MovedShown { get; set; }

    public bool? MovedShownForSuccession { get; set; }

    public CancelledShareBar? MovedCancelledShare { get; set; }

    /// <summary>
    /// The change is judged on the figures at <see cref="MovedOn"/>, not on those at
    /// <see cref="QuarterBefore"/> and <see cref="QuarterAfter"/>.
    /// </summary>
    public bool ReadsMoved { get; set; }

    /// <summary>The most filers of the old number at a quarter-end of the window up to <see cref="QuarterBefore"/>.</summary>
    public int MostFilersBefore { get; set; }

    /// <summary>
    /// At how many quarter-ends of the window, before the old side of the pair judged, the other number
    /// was already in use.
    /// </summary>
    public int QuartersInUseBefore { get; set; }

    public bool AreHeldTogether { get; set; }

    /// <summary>The most filers of the old number at the last two quarter-ends of the window.</summary>
    public int MostFilersAtEnd { get; set; }

    public bool IsUsedLate { get; set; }

    /// <summary>The most filers of the old number at any one quarter-end from the third after the change on.</summary>
    public int LateFilers { get; set; }

    public int LateQuarters { get; set; }

    /// <summary>The quarter-ends at which anyone reports the old number.</summary>
    public int OldQuarters { get; set; }

    public int RuleVersion { get; set; }

    public DateTime ComputedAt { get; set; }

    /// <summary>The last day of the newest archive that both numbers were read through.</summary>
    public DateOnly ArchivesReadThrough { get; set; }
}
