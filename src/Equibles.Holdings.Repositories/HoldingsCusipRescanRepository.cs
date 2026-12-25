using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class HoldingsCusipRescanRepository(EquiblesFinancialDbContext dbContext)
    : BaseRepository<HoldingsCusipRescan>(dbContext)
{
    public Task<int> Enqueue(HoldingsCusipRescan request, CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "HoldingsCusipRescan"
                ("Id", "EquityIssuerId", "Ticker", "PreviousCusip", "Cusip", "ChangedCusips",
                    "AffectedIssuerIds", "RequestedAt")
            VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6}, {7})
            ON CONFLICT ("Id") DO NOTHING
            """,
            [
                request.Id,
                request.EquityIssuerId,
                request.Ticker,
                request.PreviousCusip,
                request.Cusip,
                request.ChangedCusips?.ToArray(),
                request.AffectedIssuerIds?.ToArray(),
                request.RequestedAt,
            ],
            cancellationToken
        );

    /// <summary>
    /// The requests a scan may read now. Those made since an open replay batch began are left out,
    /// and so are the ones it closed over until the worker takes the marker: read earlier, each would
    /// queue its filings one by one just before the replay brings them in. Requests and batch are
    /// read in one statement, so a batch that opens during it cannot have a request slip through.
    /// </summary>
    public IQueryable<HoldingsCusipRescan> GetReleased(DateTime now)
    {
        var batches = DbContext.Set<HoldingsReplayBatch>();
        var markers = DbContext
            .Set<ProcessedDataSet>()
            .Where(row => row.FileName == ProcessedDataSet.RescanPendingFileName);
        return GetAll()
            .Where(row =>
                !batches.Any(batch =>
                    batch.StartedAt <= row.RequestedAt
                    && (
                        (batch.Phase == HoldingsReplayBatchPhase.Open && batch.ExpiresAt > now)
                        || (
                            batch.Phase == HoldingsReplayBatchPhase.Closed
                            && row.RequestedAt < batch.ClosedAt
                            && markers.Any()
                        )
                    )
                )
            );
    }

    /// <summary>The requests other than those the named batch holds; every request once it is not open.</summary>
    public IQueryable<HoldingsCusipRescan> GetNotHeldBy(Guid batchId, DateTime now)
    {
        var batches = DbContext.Set<HoldingsReplayBatch>();
        return GetAll()
            .Where(row =>
                !batches.Any(batch =>
                    batch.Id == batchId
                    && batch.Phase == HoldingsReplayBatchPhase.Open
                    && batch.ExpiresAt > now
                    && batch.StartedAt <= row.RequestedAt
                )
            );
    }

    /// <summary>
    /// The requests naming an issuer. The request's own issuer is read beside the stored list,
    /// which a request made by an older release lacks.
    /// </summary>
    public IQueryable<HoldingsCusipRescan> GetNaming(Guid equityIssuerId) =>
        GetAll()
            .Where(row =>
                row.EquityIssuerId == equityIssuerId
                || row.AffectedIssuerIds.Contains(equityIssuerId)
            );

    /// <summary>
    /// The queued filings of a request that are not imported yet. Read against the unresolved
    /// failure rows, so a filing resolved by any writer stops counting even if its row stayed.
    /// </summary>
    public IQueryable<HoldingsRescanFiling> GetOwedFilings() =>
        DbContext
            .Set<HoldingsRescanFiling>()
            .Where(link =>
                DbContext
                    .Set<HoldingsImportFailure>()
                    .Any(row =>
                        row.AccessionNumber == link.AccessionNumber && row.ResolvedAt == null
                    )
            );

    // Call after the filings are queued, in the same transaction: a recovery resolving one of them
    // holds its failure row, so the insert waits for that delete instead of being lost to it.
    public Task<int> RecordFilings(
        IReadOnlyCollection<HoldingsRescanFiling> filings,
        CancellationToken cancellationToken
    ) =>
        DbContext.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO "HoldingsRescanFiling" ("RescanId", "AccessionNumber")
            SELECT * FROM unnest({0}, {1})
            ON CONFLICT DO NOTHING
            """,
            [
                filings.Select(row => row.RescanId).ToArray(),
                filings.Select(row => row.AccessionNumber).ToArray(),
            ],
            cancellationToken
        );
}
