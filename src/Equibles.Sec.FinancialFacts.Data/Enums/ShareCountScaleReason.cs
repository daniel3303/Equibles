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

    /// <summary>
    /// Earnings with earnings per share, a cover page count or the programme's other counts support the count as filed. Two
    /// proofs against it then refuse it and never correct it: a filing can hold several figures at one wrong scale.
    /// </summary>
    FiledValueSupported = 7,
}
