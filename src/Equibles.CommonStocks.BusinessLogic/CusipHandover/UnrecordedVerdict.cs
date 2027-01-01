using Equibles.CommonStocks.Data.Models;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>
/// The verdict on a number no record holds. It names the evidence it rests on and moves nothing.
/// </summary>
public sealed record UnrecordedVerdict
{
    public required Guid IssuerId { get; init; }

    public required string Cusip { get; init; }

    public CusipHandoverOutcome Outcome { get; init; }

    public CusipHandoverReason Reason { get; init; }

    /// <summary>What the documents say, whatever the holders do.</summary>
    public CusipHandoverProof? Proof { get; init; }

    public string Path { get; init; }

    public DateOnly FirstSettledOn { get; init; }

    public DateOnly LastSettledOn { get; init; }

    public string NextCusip { get; init; }

    public DateOnly? NextStartsOn { get; init; }

    public CusipClassReading MainClass { get; init; }

    public string SubjectCik { get; init; }

    public int OwnWitnesses { get; init; }

    /// <summary>The witnesses for the other company that most of them name.</summary>
    public int OtherWitnesses { get; init; }

    public bool RestsOnSearchOnly { get; init; }

    public string PredecessorCik { get; init; }

    /// <summary>A succession proof stands although nobody names the registrant before the issuer.</summary>
    public bool HasNoPredecessor { get; init; }

    public DateOnly? BankruptcyOn { get; init; }

    /// <summary>Why the holders must be shown to continue; none when they must only not contradict it.</summary>
    public CusipHolderCondition WaitsFor { get; init; }

    public CusipHolderBar? Bar { get; init; }

    /// <summary>The outcome when the holders continue; null unless the verdict waits for them.</summary>
    public CusipHandoverReason? ReasonIfShown { get; init; }

    /// <summary>
    /// The outcome when they are not shown to; null unless the verdict waits for them, and when only a
    /// contradiction would change it.
    /// </summary>
    public CusipHandoverReason? ReasonIfNotShown { get; init; }

    public CusipUnreadEvidence Unread { get; init; }

    /// <summary>The CIKs whose filing list could change the verdict and is not read far enough.</summary>
    public IReadOnlySet<string> FilingListsNeeded { get; init; } = new HashSet<string>();
}
