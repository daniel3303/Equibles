using System.ComponentModel.DataAnnotations;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// Whether a number no record holds is an earlier number of its issuer's main share. Derived, for
/// comparison only: nothing converts on it, and it is kept apart from <see cref="CusipHandoverVerdict"/>,
/// which the conversion reads. The row of a candidate that is closed keeps its last verdict.
/// </summary>
public class CusipCandidateVerdict
{
    [Key]
    public Guid CandidateId { get; set; }

    public virtual CusipHandoverCandidate Candidate { get; set; }

    public CusipHandoverOutcome Verdict { get; set; }

    public CusipHandoverReason Reason { get; set; }

    /// <summary>What the documents say, whatever the holders do; null when they prove nothing.</summary>
    public CusipHandoverProof? ProofKind { get; set; }

    /// <summary>How the number leads to the main symbol; null when no handover was reached.</summary>
    [MaxLength(64)]
    public string HandoverPath { get; set; }

    [MaxLength(9)]
    public string NextCusip { get; set; }

    /// <summary>Set without <see cref="NextCusip"/> when only dates join the two symbols.</summary>
    public DateOnly? NextStartsOn { get; set; }

    [MaxLength(48)]
    public string MainClass { get; set; }

    /// <summary>The company the ownership filings name; null when they do not agree on one.</summary>
    [MaxLength(16)]
    public string SubjectCik { get; set; }

    /// <summary>Independent filers that name the issuer.</summary>
    public int OwnWitnesses { get; set; }

    /// <summary>Independent filers that name the other company most of them name.</summary>
    public int OtherWitnesses { get; set; }

    /// <summary>No filing that was read itself names the issuer, only hits of a text search.</summary>
    public bool RestsOnSearchOnly { get; set; }

    /// <summary>The registrant the issuer succeeded.</summary>
    [MaxLength(16)]
    public string PredecessorCik { get; set; }

    /// <summary>The proof is a succession and no filing names the registrant before it.</summary>
    public bool HasNoPredecessor { get; set; }

    public DateOnly? BankruptcyOn { get; set; }

    /// <summary>The number whose holders the verdict weighs (<see cref="CusipHolderContinuity"/>).</summary>
    [MaxLength(9)]
    public string ComparedCusip { get; set; }

    /// <summary>Why the holders must be shown to continue; kept once they are.</summary>
    public CusipHolderCondition WaitsFor { get; set; }

    public CusipHolderBar? Bar { get; set; }

    /// <summary>What the verdict becomes when the unread holders continue.</summary>
    public CusipHandoverReason? ReasonIfShown { get; set; }

    /// <summary>
    /// What it becomes when they are not shown to; null on a waiting verdict that only a
    /// contradiction would change.
    /// </summary>
    public CusipHandoverReason? ReasonIfNotShown { get; set; }

    /// <summary>What states the ratio of the holders' quantities; null when nothing does or none is needed.</summary>
    public CusipRatioExplanation? RatioExplainedBy { get; set; }

    public CusipUnreadEvidence Unread { get; set; }

    public int RuleVersion { get; set; }

    /// <summary>When the verdict last changed.</summary>
    public DateTime DecidedAt { get; set; }
}
