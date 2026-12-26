namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>
/// A fact value on its presentation basis. <see cref="Unresolved"/> keeps the filed value because the
/// splits after the fact's basis date cannot be attributed to the listing; callers disclose it.
/// </summary>
public readonly record struct FactSplitRestatement(
    decimal Value,
    FactSplitKind Kind,
    bool Adjusted,
    bool Unresolved
)
{
    /// <summary>Whether the value is on the report's own basis, even if a later split is known.</summary>
    public bool AsFiled => Unresolved || Kind == FactSplitKind.IssuedShareCount;

    /// <summary>Whether the date of the share basis matters to comparisons.</summary>
    public bool IsSplitSensitive => Kind != FactSplitKind.None;
}
