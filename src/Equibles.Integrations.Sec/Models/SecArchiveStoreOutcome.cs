namespace Equibles.Integrations.Sec.Models;

/// <summary>
/// What storage did with one downloaded submission. Only <see cref="Stored"/> and
/// <see cref="AlreadyHeld"/> assert that its content is held.
/// </summary>
public enum SecArchiveStoreOutcome
{
    Stored,
    AlreadyHeld,

    /// <summary>The submission names the selected CIK, but never as a filer. Its roles were recorded.</summary>
    AssociationOnly,

    /// <summary>The accession is already stored under another issuer, form or date, which keeps it.</summary>
    OwnershipConflict,

    /// <summary>The selected CIK files the submission, and no single stored issuer carries that CIK.</summary>
    UnresolvedIssuer,

    /// <summary>The issuer's stored row for the accession lost its content, and is not rewritten.</summary>
    HeldWithoutContent,

    /// <summary>The header is malformed or disagrees with the listing, or the submission yields no text.</summary>
    InvalidContent,
    RetryableFailure,

    /// <summary>
    /// The content is held, but the stored item codes do not meet the selection's restriction, so a
    /// reader that filters on them would never see it. Owner, content and codes are left as they are.
    /// </summary>
    ItemsDisagree,
}
