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
    );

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
}
