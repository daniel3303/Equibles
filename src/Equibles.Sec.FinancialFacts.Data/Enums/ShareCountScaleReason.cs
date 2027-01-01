namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>Why a contradicted share count got its <see cref="ShareCountScaleOutcome"/>.</summary>
public enum ShareCountScaleReason
{
    TwoProofs = 1,
    OneProof = 2,

    /// <summary>A recorded split, or several in a row, is about as large as the scale.</summary>
    RecordedSplit = 3,

    /// <summary>The cover page count or the price paid speaks for the count as filed.</summary>
    GuardSpeaksForFiled = 4,

    /// <summary>One proof, which could as well be the wrong side, and no guard to tell.</summary>
    Undecided = 5,

    /// <summary>The proofs give different scales.</summary>
    SeveralScales = 6,
}
