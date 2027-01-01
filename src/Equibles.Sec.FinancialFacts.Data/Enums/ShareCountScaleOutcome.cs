namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>How a filed share count is read.</summary>
public enum ShareCountScaleOutcome
{
    /// <summary>Something contradicts the count, not enough to touch it.</summary>
    AsFiled = 0,

    /// <summary>Two independent proofs give the same other scale.</summary>
    ReadAtProvenScale = 1,

    /// <summary>One proof shows the count to be at the wrong scale; a second has to come before it is read at another.</summary>
    Refused = 2,
}
