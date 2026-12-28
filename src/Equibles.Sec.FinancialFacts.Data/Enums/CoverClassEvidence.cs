namespace Equibles.Sec.FinancialFacts.Data.Enums;

/// <summary>
/// What a filing's cover page proves about the share class of one of its tagged statements. Only the class member of
/// the statement's own XBRL context is proof: a title, symbol or amount that looks like a class never is.
/// </summary>
public enum CoverClassEvidence
{
    /// <summary>The context is missing, defined more than once, or qualified in a way that was not read.</summary>
    Unresolved = 0,

    /// <summary>The context was read and names no share class.</summary>
    NotStated = 1,

    /// <summary>The context names exactly one share class.</summary>
    Stated = 2,

    /// <summary>The context names several share classes.</summary>
    Ambiguous = 3,

    /// <summary>The row is plain text on the cover and has no context of its own.</summary>
    UntaggedRow = 4,
}
