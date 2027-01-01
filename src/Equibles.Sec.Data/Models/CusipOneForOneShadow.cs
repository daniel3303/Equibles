using System.ComponentModel.DataAnnotations;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.Data.Models;

/// <summary>
/// What a rule that admits an earlier registrant's number on a share-for-share exchange would say of a
/// number refused as that registrant's: each test on its own, with the figures behind it. It is a
/// record for comparison. No verdict, conversion or import reads it, and a number that is no longer
/// refused so has no row.
/// </summary>
public class CusipOneForOneShadow
{
    /// <summary>One for each issuer and number.</summary>
    [Key]
    public Guid CandidateId { get; set; }

    public virtual CusipHandoverCandidate Candidate { get; set; }

    public CusipHandoverOutcome BaselineVerdict { get; set; }

    public CusipHandoverReason BaselineReason { get; set; }

    public int BaselineRuleVersion { get; set; }

    /// <summary>The last day of the number, from which every window below is counted.</summary>
    public DateOnly LastSettledOn { get; set; }

    /// <summary>
    /// The class of the number, in the form a reading of a filing has to repeat; null when it is not
    /// known in full, so that no reading can count.
    /// </summary>
    [MaxLength(CusipReorgExchangeEvidence.ClassKeyLength)]
    public string OldClassKey { get; set; }

    /// <summary>One registrant before the issuer, which enough independent filers name.</summary>
    public OneForOneTestResult Predecessor { get; set; }

    /// <summary>The company named, also when too few filers name it.</summary>
    [MaxLength(16)]
    public string PredecessorCik { get; set; }

    public int PredecessorWitnesses { get; set; }

    /// <summary>The filers that name neither it nor the issuer.</summary>
    public int OtherWitnesses { get; set; }

    /// <summary>A company that does not file as the predecessor stated the symbol as well.</summary>
    public bool IsStatedByAnother { get; set; }

    /// <summary>The predecessor left the market with the number.</summary>
    public OneForOneTestResult MarketExit { get; set; }

    /// <summary>Its Form 25 or 15 nearest to the last day, inside the window or not.</summary>
    public DateOnly? ExitOn { get; set; }

    /// <summary>The last day the fails archive has the number under any symbol.</summary>
    public DateOnly LastSeenOn { get; set; }

    /// <summary>No number of the issuer's own ended at the same time.</summary>
    public OneForOneTestResult OwnNumbers { get; set; }

    [MaxLength(9)]
    public string OwnCusipEnded { get; set; }

    public DateOnly? OwnCusipEndedOn { get; set; }

    /// <summary>Neither registrant reports a bankruptcy near the last day.</summary>
    public OneForOneTestResult Solvency { get; set; }

    public DateOnly? BankruptcyOn { get; set; }

    /// <summary>The holders continue at the same count.</summary>
    public OneForOneTestResult Holders { get; set; }

    [MaxLength(9)]
    public string ComparedCusip { get; set; }

    public int? CommonFilers { get; set; }

    public int? SameCount { get; set; }

    public bool AreHeldTogether { get; set; }

    public bool IsUsedLate { get; set; }

    /// <summary>The positions reported after the last day are at the issuer's price.</summary>
    public OneForOneTestResult LatePositions { get; set; }

    public LateCusipSequenceState LateSequence { get; set; }

    public int LateQuarters { get; set; }

    public int HeldQuarters { get; set; }

    /// <summary>The first quarter-end that is not decided.</summary>
    public DateOnly? LateStopsBefore { get; set; }

    /// <summary>A filing states the exchange (<see cref="CusipReorgExchangeEvidence"/>).</summary>
    public OneForOneTestResult Exchange { get; set; }

    public int VerifiedFilings { get; set; }

    /// <summary>The filings that state something else, or that two readings disagree on.</summary>
    public int ContraryFilings { get; set; }

    /// <summary>The filings nobody could read, which can hide a contrary one.</summary>
    public int UnreadableFilings { get; set; }

    public OneForOneOutcome Outcome { get; set; }

    public int RuleVersion { get; set; }

    /// <summary>When the record last changed, not when it was last judged.</summary>
    public DateTime JudgedAt { get; set; }
}
