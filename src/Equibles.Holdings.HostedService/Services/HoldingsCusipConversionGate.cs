using Equibles.CommonStocks.BusinessLogic.CusipHandover;
using Equibles.Holdings.Data.Models;
using Equibles.Holdings.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.HostedService.Services;

/// <summary>
/// Holds a batch of CUSIP conversions back until the holdings of the one before are read again. Every
/// batch costs one scan of all archives and one rewind of the realtime sweep, whatever its size.
/// </summary>
public class HoldingsCusipConversionGate(
    HoldingsCusipRescanRepository requests,
    ProcessedDataSetRepository processed,
    RealtimeSweepStateRepository sweepStates,
    HoldingsImportFailureRepository failures
) : ICusipConversionGate
{
    /// <summary>
    /// Filings the recovery may still have to read now. Rows waiting for a later attempt do not count:
    /// a few hundred unreadable or incomplete filings always wait.
    /// </summary>
    public const int MaximumDueFilings = 200;

    public Task<string> WaitingFor(CancellationToken cancellationToken) =>
        WaitingFor(requests.GetAll(), cancellationToken);

    /// <summary>
    /// The requests an open batch holds are scanned only after it closes, so its own next pass would
    /// wait for them for ever. A batch that is no longer open holds none and waits like any other.
    /// </summary>
    public Task<string> WaitingFor(Guid ownBatchId, CancellationToken cancellationToken) =>
        WaitingFor(requests.GetNotHeldBy(ownBatchId, DateTime.UtcNow), cancellationToken);

    private async Task<string> WaitingFor(
        IQueryable<HoldingsCusipRescan> awaited,
        CancellationToken cancellationToken
    )
    {
        if (await awaited.AnyAsync(row => row.CompletedAt == null, cancellationToken))
            return "a rescan of the archives";
        if (
            await processed
                .GetByFileName(ProcessedDataSet.RescanRealtimeReplayPendingFileName)
                .AnyAsync(cancellationToken)
            || await HoldingsCusipRescanService.IsCatchingUp(
                requests,
                processed,
                sweepStates,
                cancellationToken
            )
        )
            return "the realtime sweep to catch up after a rescan";
        var now = DateTime.UtcNow;
        var due = await failures
            .GetAll()
            .CountAsync(
                row => row.ResolvedAt == null && row.NextAttemptAt <= now,
                cancellationToken
            );
        return due > MaximumDueFilings ? $"{due} filings due for recovery" : null;
    }
}
