using System.Security.Cryptography;
using System.Text;

namespace Equibles.Integrations.Sec.Models;

/// <summary>
/// A listing read part of the way, so a restart continues at the next page. It proves nothing
/// about the finished listing: <see cref="SecArchiveCheckpoint.HasFreshListing"/> is set only by
/// a completed verification.
/// </summary>
public sealed record SecArchivePartialListing
{
    /// <summary>Raise it when the shape or meaning changes: a listing saved under another version is read again.</summary>
    public const int CurrentVersion = 1;

    /// <summary>One archive page of the validated directory, in reading order.</summary>
    public sealed record Page(
        string Cik,
        string Name,
        DateOnly? LowerBound,
        IReadOnlyList<SecSubmissionsArchivePage> Bounds
    );

    /// <summary>
    /// The preferred row of an accession so far. A row the selection excludes keeps only the
    /// fields that decide its exclusion.
    /// </summary>
    public sealed record Candidate(SecArchiveListingEntry Entry, bool Recent, long? LargestSize);

    public int Version { get; init; } = CurrentVersion;

    /// <summary>True for the final fresh read that verifies the listing already accounted for.</summary>
    public bool Verifying { get; init; }
    public DateTime StartedAt { get; init; }

    /// <summary>SHA-256 of the CIKs and <see cref="Directory"/>; a mismatch discards the listing.</summary>
    public string DirectoryIdentity { get; init; }
    public IReadOnlyList<Page> Directory { get; init; } = [];
    public int PagesRead { get; init; }
    public IReadOnlyList<Candidate> Candidates { get; init; } = [];

    /// <summary>Accessions whose row has not been accounted for since it last changed.</summary>
    public IReadOnlyList<string> Pending { get; init; } = [];
    public IReadOnlyList<string> Issues { get; init; } = [];

    /// <summary>The document size limit the accounted rows were judged under.</summary>
    public int MaxDocumentBytes { get; init; }

    internal static string Identify(IEnumerable<string> ciks, IEnumerable<Page> directory)
    {
        var text = new StringBuilder();
        foreach (var cik in ciks)
            text.Append("cik ").Append(cik).Append('\n');
        foreach (var page in directory)
        {
            text.Append(FormattableString.Invariant($"page {page.Cik} {page.Name}"));
            text.Append(FormattableString.Invariant($" {page.LowerBound:yyyy-MM-dd}\n"));
            foreach (var bound in page.Bounds)
            {
                text.Append(
                    FormattableString.Invariant(
                        $"bound {bound.FilingFrom:yyyy-MM-dd} {bound.FilingTo:yyyy-MM-dd} {bound.FilingCount}\n"
                    )
                );
            }
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
