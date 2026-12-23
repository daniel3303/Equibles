namespace Equibles.Sec.HostedService.Models;

/// <summary>
/// Committed content checked against the listing. <see cref="StoredAccessions"/> is the only list
/// that asserts content; a filing known by association alone stays among the missing ones too.
/// </summary>
public sealed record SecArchiveStorageVerification(
    IReadOnlyList<string> StoredAccessions,
    IReadOnlyList<string> MissingAccessions
)
{
    /// <summary>Every accession below: the selected ones and those whose selection is undecided.</summary>
    public IReadOnlyList<string> SelectedAccessions { get; init; } = [];

    /// <summary>Not held; recorded header evidence names the selected CIK, never as a filer.</summary>
    public IReadOnlyList<string> AssociationOnlyAccessions { get; init; } = [];

    /// <summary>
    /// Content is held, but its stored item codes do not meet the selection's restriction, so a
    /// reader filtering on them would never see it. Missing and unresolved until they agree.
    /// </summary>
    public IReadOnlyList<string> ItemsDisagreeAccessions { get; init; } = [];

    /// <summary>Neither held nor explained by an association, undecided rows included.</summary>
    public IReadOnlyList<string> UnresolvedAccessions { get; init; } = [];

    /// <summary>The held filings whose text is not chunked yet.</summary>
    public IReadOnlyList<string> AwaitingChunksAccessions { get; init; } = [];
}
