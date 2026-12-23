using Equibles.Core.AutoWiring;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.BusinessLogic;

/// <summary>Operational completeness is separate from the configured history boundary.</summary>
[Service]
public class HoldingsImportCoverage(
    HoldingsImportFailureRepository failures,
    ProcessedDataSetRepository dataSets,
    RealtimeSweepStateRepository states,
    HoldingsCusipRescanRepository cusipRescans
)
{
    /// <summary>The cursor of the realtime 13F sweep.</summary>
    public const string SweepWorkerName = "Holdings13FRealtime";

    /// <summary>The cursor of the discovery pass that reads the newest days ahead of a rewound sweep.</summary>
    public const string DiscoveryWorkerName = "Holdings13FDiscovery";

    private static readonly string[] RecentFilingWorkers = [SweepWorkerName, DiscoveryWorkerName];

    private const string Reconciling =
        "Institutional holdings are being reconciled with SEC filings. Holder totals and changes may be incomplete until reconciliation finishes.";

    /// <summary>
    /// Why holdings of the quarter may be incomplete for some issuer, or null. It cannot say which
    /// issuer a CUSIP rescan touches; a page about one issuer passes it.
    /// </summary>
    public async Task<string> GetIncompleteReason(
        DateOnly reportDate,
        CancellationToken cancellationToken = default
    )
    {
        if (
            await IsMarked(
                [
                    ProcessedDataSet.RescanPendingFileName,
                    ProcessedDataSet.CoverageAuditPendingFileName,
                    .. ProcessedDataSet.RealtimeReplayMarkers,
                ],
                cancellationToken
            )
            || await cusipRescans
                .GetAll()
                .AnyAsync(row => row.CompletedAt == null, cancellationToken)
        )
            return Reconciling;
        return await GetFilingsReason(reportDate, failures.GetWithheld(), cancellationToken);
    }

    /// <summary>
    /// Why this issuer's holdings of the quarter may be incomplete, or null. A CUSIP rescan counts
    /// only for the issuers it names, and until the filings it queued are imported.
    /// </summary>
    public async Task<string> GetIncompleteReason(
        DateOnly reportDate,
        Guid equityIssuerId,
        CancellationToken cancellationToken = default
    )
    {
        if (
            await IsMarked(
                [
                    ProcessedDataSet.RescanPendingFileName,
                    ProcessedDataSet.CoverageAuditPendingFileName,
                    ProcessedDataSet.RealtimeReplayPendingFileName,
                ],
                cancellationToken
            ) || await IsRescanned(equityIssuerId, cancellationToken)
        )
            return Reconciling;
        return await GetFilingsReason(
            reportDate,
            failures.GetWithheldBeyondRescans(),
            cancellationToken
        );
    }

    private Task<bool> IsMarked(string[] fileNames, CancellationToken cancellationToken) =>
        dataSets.GetAll().AnyAsync(row => fileNames.Contains(row.FileName), cancellationToken);

    private async Task<bool> IsRescanned(Guid equityIssuerId, CancellationToken cancellationToken)
    {
        if (
            await cusipRescans
                .GetAll()
                .AnyAsync(
                    row => row.CompletedAt == null && row.AffectedIssuerIds == null,
                    cancellationToken
                )
        )
            return true;
        var naming = await cusipRescans
            .GetNaming(equityIssuerId)
            .Select(row => new { row.Id, Scanned = row.CompletedAt != null })
            .ToListAsync(cancellationToken);
        if (naming.Any(row => !row.Scanned))
            return true;
        // Most issuers have no request. Reading the filings by request keeps the rest of a large
        // batch out of the query.
        var ids = naming.Select(row => row.Id).ToList();
        return ids.Count != 0
            && await cusipRescans
                .GetOwedFilings()
                .AnyAsync(filing => ids.Contains(filing.RescanId), cancellationToken);
    }

    private async Task<string> GetFilingsReason(
        DateOnly reportDate,
        IQueryable<HoldingsImportFailure> withheld,
        CancellationToken cancellationToken
    )
    {
        // A replay rewinds the sweep while discovery keeps reading the newest days, so recent
        // filings are behind only when neither cursor is near today.
        var sweptThrough = await states
            .GetAll()
            .Where(row => RecentFilingWorkers.Contains(row.WorkerName))
            .MaxAsync(row => (DateOnly?)row.SweptThrough, cancellationToken);
        if (
            sweptThrough == null
            || sweptThrough < DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2)
        )
            return "Recent SEC filings are still being reconciled. Holder totals and changes may be incomplete until processing catches up.";
        // A filing whose period never parsed can only report a quarter that ended before it was
        // filed, so it leaves later quarters complete; one with no parsed filing date counts for all.
        var unresolved = await withheld.AnyAsync(
            row =>
                (
                    reportDate == default
                    || (
                        row.ReportDate == null
                        && (row.FilingDate >= reportDate || row.FilingDate == default)
                    )
                    || row.ReportDate == reportDate
                ),
            cancellationToken
        );
        return !unresolved
            ? null
            : "Some SEC filings for this period have not finished importing. Holder totals and changes may be incomplete; these filings remain queued for recovery.";
    }
}
