namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>Why a direct or parent occurrence did not participate in a resolved scheme.</summary>
public enum RevenueResolutionReason
{
    /// <summary>Required metadata or dimensional context is missing or malformed.</summary>
    InvalidEvidence,

    /// <summary>The filing date or a usable filing identifier is missing.</summary>
    InvalidFilingIdentity,

    /// <summary>Linked evidence disagrees on the filing's date, accession or document ID.</summary>
    ConflictingFilingIdentity,

    /// <summary>The direct resolver accepts reported revenue only.</summary>
    UnsupportedMeasure,

    /// <summary>The selected context is a cross-cut or includes an unsupported dimension.</summary>
    UnsupportedDirectContext,

    /// <summary>The selected dimension index is invalid or selects a qualifier.</summary>
    InvalidDimensionSelection,

    /// <summary>A direct revenue member is negative or a parent is nonpositive.</summary>
    NonPositiveRevenue,

    /// <summary>Reported XBRL decimals are unknown.</summary>
    MissingPrecision,

    /// <summary>The same raw member occurs more than once in the group.</summary>
    DuplicateMember,

    /// <summary>Another occurrence in the exact direct group has unusable evidence.</summary>
    InvalidSibling,

    /// <summary>No reported parent matches the exact group and its residual context.</summary>
    MissingMatchingParent,

    /// <summary>A matching parent occurrence has unusable evidence.</summary>
    InvalidMatchingParent,

    /// <summary>Matching parent occurrences disagree on value or reported precision.</summary>
    ConflictingParents,

    /// <summary>No complete disjoint cover meets both reconciliation tests.</summary>
    NoCompleteCover,

    /// <summary>More than one complete disjoint cover meets both reconciliation tests.</summary>
    AmbiguousCover,

    /// <summary>The group contains more members than the subset search can represent.</summary>
    MemberLimitExceeded,

    /// <summary>The subset visit or candidate limit prevented complete enumeration.</summary>
    SubsetSearchExhausted,

    /// <summary>The cover candidate-visit limit prevented a uniqueness proof.</summary>
    CoverSearchExhausted,

    /// <summary>Valid parent evidence was used by no resolved scheme.</summary>
    UnusedParent,
}
