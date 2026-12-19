namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

/// <summary>Why an evidence occurrence did not participate in a resolved scheme.</summary>
public enum RevenueResolutionReason
{
    /// <summary>Required metadata or dimensional context is missing or malformed.</summary>
    InvalidEvidence,

    /// <summary>The filing date or a usable filing identifier is missing.</summary>
    InvalidFilingIdentity,

    /// <summary>Linked evidence disagrees on the filing's date, accession or document ID.</summary>
    ConflictingFilingIdentity,

    /// <summary>The evidence measure differs from the one requested by the resolver.</summary>
    UnsupportedMeasure,

    /// <summary>The selected context is a cross-cut or includes an unsupported dimension.</summary>
    UnsupportedDirectContext,

    /// <summary>The selected dimension index is invalid or selects a qualifier.</summary>
    InvalidDimensionSelection,

    /// <summary>A revenue contribution is negative or a parent is nonpositive.</summary>
    NonPositiveRevenue,

    /// <summary>Reported XBRL decimals are unknown.</summary>
    MissingPrecision,

    /// <summary>The same raw member occurs more than once in the group.</summary>
    DuplicateMember,

    /// <summary>Another occurrence in the exact candidate group has unusable evidence.</summary>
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

    /// <summary>The raw context has no breakdown dimension on the requested axis.</summary>
    OutsideTargetAxis,

    /// <summary>The cross-cut context does not identify two distinct supported axis families.</summary>
    UnsupportedCrossCutContext,

    /// <summary>The same target member and partner member are reported more than once.</summary>
    DuplicateCrossCutLeg,

    /// <summary>Applicable direct evidence displaced this occurrence.</summary>
    SuppressedByDirect,

    /// <summary>More than one raw partner axis supports a complete cover.</summary>
    AmbiguousPartner,

    /// <summary>The partner group exceeds the source leg limit.</summary>
    SourceLegLimitExceeded,

    /// <summary>The exact member sum cannot be expressed as a decimal.</summary>
    UnrepresentableDerivedValue,

    /// <summary>No dimensionless consolidated comparison matches the resolved subtotal.</summary>
    MissingMatchingConsolidated,

    /// <summary>Matching consolidated evidence is invalid or disagrees on filing identity.</summary>
    InvalidMatchingConsolidated,

    /// <summary>The exact unallocated amount cannot be expressed as a decimal.</summary>
    UnrepresentableUnallocatedAmount,
}
