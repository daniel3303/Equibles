namespace Equibles.Integrations.Sec.Models;

/// <summary>
/// Recent filings and the directory of historical submission pages for one SEC registrant.
/// </summary>
/// <param name="Cik">The ten-digit CIK of the index and its listed archive pages.</param>
/// <param name="RecentFilings">Recent submissions in SEC order, including repeated accessions.</param>
/// <param name="ArchivePages">The archive directory published by SEC.</param>
public sealed record SecSubmissionsIndex(
    string Cik,
    IReadOnlyList<SecSubmissionFiling> RecentFilings,
    IReadOnlyList<SecSubmissionsArchivePage> ArchivePages
);
