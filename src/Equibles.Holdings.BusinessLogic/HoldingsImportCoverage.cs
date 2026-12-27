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

    private static readonly string[] PageWideMarkers =
    [
        ProcessedDataSet.RescanPendingFileName,
        ProcessedDataSet.CoverageAuditPendingFileName,
        .. ProcessedDataSet.RealtimeReplayMarkers,
    ];

    // What the answer for one issuer reads of the ledger, in one query.
    private static readonly string[] ScopedMarkers =
    [
        ProcessedDataSet.RescanPendingFileName,
        ProcessedDataSet.CoverageAuditPendingFileName,
        ProcessedDataSet.RealtimeReplayPendingFileName,
        ProcessedDataSet.RescanRealtimeReplayPendingFileName,
        ProcessedDataSet.RescanCatchUpFileName,
    ];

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
            await dataSets
                .GetAll()
                .AnyAsync(row => PageWideMarkers.Contains(row.FileName), cancellationToken)
            || await cusipRescans
                .GetAll()
                .AnyAsync(row => row.CompletedAt == null, cancellationToken)
        )
            return Reconciling;
        return await GetFilingsReason(
            reportDate,
            await LoadCursors(cancellationToken),
            failures
                .GetWithheld()
                .Where(row =>
                    row.Reason != HoldingsImportFailureReason.PendingRecovery
                    || !failures
                        .GetLateRecoveries()
                        .Any(link => link.AccessionNumber == row.AccessionNumber)
                ),
            cancellationToken
        );
    }

    /// <summary>
    /// Why this issuer's holdings of the quarter may be incomplete, or null. A CUSIP rescan counts
    /// only for the issuers it names, and until the filings it queued are imported and the
    /// realtime sweep has read again those newer than the last archive.
    /// </summary>
    public async Task<string> GetIncompleteReason(
        DateOnly reportDate,
        Guid equityIssuerId,
        CancellationToken cancellationToken = default
    )
    {
        if (
            await failures
                .GetLateRecoveries()
                .AnyAsync(row => row.EquityIssuerId == equityIssuerId, cancellationToken)
        )
            return Reconciling;
        // Requests, then markers, then the sweep: the work passes from one to the next in that
        // order, so a read in any other could fall between two steps and see none of them.
        if (
            await cusipRescans
                .GetAll()
                .AnyAsync(
                    row => row.CompletedAt == null && row.AffectedIssuerIds == null,
                    cancellationToken
                )
        )
            return Reconciling;
        var requests = await cusipRescans
            .GetNaming(equityIssuerId)
            .Select(row => new { row.Id, row.CompletedAt })
            .ToListAsync(cancellationToken);
        if (requests.Any(row => row.CompletedAt == null))
            return Reconciling;
        var markers = await dataSets
            .GetAll()
            .Where(row => ScopedMarkers.Contains(row.FileName))
            .ToDictionaryAsync(row => row.FileName, row => row.CreationTime, cancellationToken);
        if (
            markers.ContainsKey(ProcessedDataSet.RescanPendingFileName)
            || markers.ContainsKey(ProcessedDataSet.CoverageAuditPendingFileName)
            || markers.ContainsKey(ProcessedDataSet.RealtimeReplayPendingFileName)
        )
            return Reconciling;
        var cursors = await LoadCursors(cancellationToken);
        if (requests.Count != 0)
        {
            // A request older than the catch-up row had its newer filings read again already.
            var catchUpSince = markers.TryGetValue(
                ProcessedDataSet.RescanCatchUpFileName,
                out var since
            )
                ? since
                : DateTime.MinValue;
            var lastScan = requests.Max(row => row.CompletedAt.Value);
            // The sweep's own cursor: discovery runs ahead of it and imports nothing. A day equal
            // to the cursor is read, so the sweep is behind only before the day of the scan.
            if (
                lastScan >= catchUpSince
                && (
                    markers.ContainsKey(ProcessedDataSet.RescanRealtimeReplayPendingFileName)
                    || !cursors.TryGetValue(SweepWorkerName, out var swept)
                    || swept < DateOnly.FromDateTime(lastScan)
                )
            )
                return Reconciling;
            // By request, which keeps the rest of a large batch out of the query.
            var ids = requests.Select(row => row.Id).ToList();
            if (
                await cusipRescans
                    .GetOwedFilings()
                    .AnyAsync(filing => ids.Contains(filing.RescanId), cancellationToken)
            )
                return Reconciling;
        }
        return await GetFilingsReason(
            reportDate,
            cursors,
            failures.GetWithheldBeyondRescans(),
            cancellationToken
        );
    }

    private Task<Dictionary<string, DateOnly>> LoadCursors(CancellationToken cancellationToken) =>
        states
            .GetAll()
            .Where(row => RecentFilingWorkers.Contains(row.WorkerName))
            .ToDictionaryAsync(row => row.WorkerName, row => row.SweptThrough, cancellationToken);

    private async Task<string> GetFilingsReason(
        DateOnly reportDate,
        Dictionary<string, DateOnly> cursors,
        IQueryable<HoldingsImportFailure> withheld,
        CancellationToken cancellationToken
    )
    {
        // A replay rewinds the sweep while discovery keeps reading the newest days, so recent
        // filings are behind only when neither cursor is near today.
        if (
            cursors.Count == 0
            || cursors.Values.Max() < DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2)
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
