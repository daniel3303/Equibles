namespace Equibles.Integrations.Sec.Models;

/// <summary>
/// A checkpoint for the same CIKs, forms and date window. Preserve the entire checkpoint
/// when resuming. The cursor advances through accounted rows. The ledger also covers
/// accessions discovered or corrected behind the cursor and gaps in listing verification.
/// </summary>
public sealed record SecArchiveCheckpoint
{
    public sealed record Position(DateOnly Filed, string Accession);

    public sealed record Resolution(
        string Accession,
        ResolutionReason Reason,
        SecArchiveListingEntry Entry = null,
        long? SizeEvidenceBytes = null
    )
    {
        /// <summary>Failed attempts so far, for <see cref="ResolutionReason.RetryableFailure"/>.</summary>
        public int Attempts { get; init; }

        /// <summary>When a failure may be tried again; null when no automatic retry is left.</summary>
        public DateTime? RetryAt { get; init; }
    }

    public enum ResolutionReason
    {
        Stored,
        AlreadyHeld,
        Tombstone,
        DocumentMissing,
        AdvertisedOversize,
        IdentityLengthOversize,
        DecodedOversize,
        InvalidAccession,
        ExcludedForm,
        UnknownDateOrForm,
        ExcludedItem,
        UnknownItems,
        AssociationOnly,
        OwnershipConflict,
        UnresolvedIssuer,
        HeldWithoutContent,
        InvalidContent,
        RetryableFailure,
        ItemsDisagree,
    }

    public sealed record ReadBound(string Accession, long ObservedBytes, long RequiredBudget);

    public sealed record MissingLocator(string Accession, string Cik);

    public Position Cursor { get; init; }
    public SecArchiveSelection Selection { get; init; }
    public IReadOnlyList<Resolution> Resolutions { get; init; } = [];
    public IReadOnlyList<ReadBound> ReadBounds { get; init; } = [];
    public IReadOnlyList<MissingLocator> MissingLocators { get; init; } = [];
    public IReadOnlyList<string> MissingAccessions { get; init; } = [];
    public IReadOnlyList<SecArchiveListingEntry> Listing { get; init; }
    public IReadOnlyList<string> ListingIssues { get; init; } = [];
    public bool HasFreshListing { get; init; }

    /// <summary>The listing being read by a slice; null between listings and for whole runs.</summary>
    public SecArchivePartialListing PartialListing { get; init; }

    /// <summary>
    /// Selected filings that are not held, and rows whose selection could not be decided. A
    /// filing known only by association is not among them.
    /// </summary>
    public IEnumerable<Resolution> Gaps() => Resolutions.Where(row => IsGap(row.Reason));

    public static bool IsGap(ResolutionReason reason) =>
        reason
            is not (
                ResolutionReason.Stored
                or ResolutionReason.AlreadyHeld
                or ResolutionReason.Tombstone
                or ResolutionReason.ExcludedForm
                or ResolutionReason.ExcludedItem
                or ResolutionReason.AssociationOnly
            );
}
