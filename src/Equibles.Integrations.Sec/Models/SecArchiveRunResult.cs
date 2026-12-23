namespace Equibles.Integrations.Sec.Models;

public sealed record SecArchiveRunResult(SecArchiveRunResult.Outcome Status)
{
    public enum Outcome
    {
        Complete,
        BudgetExhausted,
        DocumentDeferred,
        StorageUnacknowledged,
        ListingChanged,
        ListingIncomplete,

        /// <summary>A slice spent its listing requests; the next one continues at the next page.</summary>
        ListingDeferred,

        /// <summary>A slice stopped for live work.</summary>
        Yielded,
    }

    public sealed record Change(
        string Accession,
        SecArchiveListingEntry Before,
        SecArchiveListingEntry After
    );

    public string Accession { get; init; }
    public long? RequiredBytes { get; init; }
    public IReadOnlyList<Change> Changes { get; init; } = [];
    public IReadOnlyList<string> ListingIssues { get; init; } = [];
}
