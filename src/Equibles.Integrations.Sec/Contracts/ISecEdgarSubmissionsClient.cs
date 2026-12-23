using Equibles.Integrations.Sec.Models;

namespace Equibles.Integrations.Sec.Contracts;

/// <summary>
/// Opt-in submissions access on the scoped <see cref="ISecEdgarClient"/> implementation.
/// </summary>
public interface ISecEdgarSubmissionsClient
{
    /// <summary>
    /// Reads the recent rows and archive directory for a positive numeric CIK.
    /// Only the submissions index is requested. Rows and archive entries retain SEC order.
    /// </summary>
    Task<SecSubmissionsIndex> GetSubmissionsIndex(
        string cik,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads one historical page by its exact name in the CIK's submissions index.
    /// Rows retain SEC order and repeated accessions.
    /// </summary>
    Task<IReadOnlyList<SecSubmissionFiling>> GetSubmissionsArchivePage(
        string cik,
        string pageName,
        CancellationToken cancellationToken = default
    );
}
