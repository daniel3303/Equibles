namespace Equibles.Integrations.Sec.Models;

/// <summary>The allowed registrant and canonical accession row used to locate a filing.</summary>
public sealed record SecArchiveListingEntry(string Cik, SecSubmissionFiling Filing)
{
    public IReadOnlyList<string> AlternateCiks { get; init; } = [];
}
