namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>Absence of a finding leaves the filing-date rule in place.</summary>
public enum SplitBasisOutcome
{
    /// <summary>Disclose the filed value and exclude it from arithmetic.</summary>
    Unresolved,

    /// <summary>The comparison supports applying the upcoming event in full.</summary>
    Ordinary,

    /// <summary>The exact observation already includes the event, once.</summary>
    Reflected,
}
