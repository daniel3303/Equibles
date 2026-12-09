using Equibles.Integrations.Sec.Models;

namespace Equibles.Sec.HostedService.Services;

/// <summary>
/// One dataset the market-wide daily-index reader fills: which EDGAR forms it reads, how far back
/// its history goes, and how one notice is read, saved and linked to a held issuer.
/// </summary>
public interface IOfferingNoticeLane
{
    /// <summary>Names the lane's persisted cursors; never rename a shipped lane.</summary>
    string Name { get; }

    /// <summary>The exact EDGAR form strings the lane reads.</summary>
    IReadOnlySet<string> EdgarForms { get; }

    /// <summary>The first filing day with a notice EDGAR serves as XML; the backfill stops there.</summary>
    DateOnly EarliestDay { get; }

    /// <summary>The EDGAR requests one notice costs.</summary>
    int RequestsPerNotice { get; }

    /// <summary>The accessions already stored in full; the rest are read.</summary>
    Task<HashSet<string>> FilterSettled(
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Up to <paramref name="max"/> notices another writer stored before the lane read them in full,
    /// newest first, listed as their index rows; <see cref="Stage"/> reads each again and completes
    /// it in place. Until then such a notice stands alone as its own latest notice.
    /// </summary>
    Task<IReadOnlyList<EdgarDailyIndexEntry>> UnreadStored(
        int max,
        CancellationToken cancellationToken
    );

    /// <summary>Reads one notice and stages it; nothing is saved until <see cref="Commit"/>.</summary>
    Task<OfferingNoticeOutcome> Stage(
        EdgarDailyIndexEntry entry,
        HeldIssuerCiks heldIssuers,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Saves what is staged, then recomputes the latest-notice flag of every chain the stored
    /// notices among <paramref name="accessionNumbers"/> belong to. False when another writer stored
    /// one of the accessions first; the staged rows are dropped and the day is read again.
    /// </summary>
    Task<bool> Commit(
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken
    );

    /// <summary>Links stored notices of filers the platform has since come to hold.</summary>
    Task<int> LinkHeldIssuers(HeldIssuerCiks heldIssuers, CancellationToken cancellationToken);
}
