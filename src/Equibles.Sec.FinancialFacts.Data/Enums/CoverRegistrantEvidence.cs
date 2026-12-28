namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>What a filing's cover page alone proves about the registrant one of its statements belongs to.</summary>
public enum CoverRegistrantEvidence
{
    /// <summary>The cover names no registrant for it, so every registrant's copy of the filing keeps it.</summary>
    Unresolved = 0,

    /// <summary>The cover states the registrant's CIK.</summary>
    Stated = 1,

    /// <summary>It belongs to the cover's only co-registrant, whose CIK the cover does not state.</summary>
    SoleCoRegistrant = 2,
}
