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
    /// The requests a scan may read now: read earlier, a held one would queue its filings one by one
    /// just before the replay brings them in. Requests and batch are read in one statement, so a
    /// batch that opens during it cannot have a request slip through.
    /// </summary>
    public IQueryable<HoldingsCusipRescan> GetReleased(DateTime now)
    {
        var holding = HoldingsReplayBatchRepository.Holding(DbContext, now);
        return GetAll().Where(row => !holding.Any(batch => batch.StartedAt <= row.RequestedAt));
    }

    /// <summary>The requests a replay batch holds now: every one that <see cref="GetReleased"/> leaves out.</summary>
    public IQueryable<HoldingsCusipRescan> GetHeld(DateTime now)
    {
        var holding = HoldingsReplayBatchRepository.Holding(DbContext, now);
        return GetAll().Where(row => holding.Any(batch => batch.StartedAt <= row.RequestedAt));
    }

    /// <summary>
    /// Whether stored positions may lack what a replay batch converted, with no scan yet to say so.
    /// The batch itself is asked for, since a conversion precedes its request. An overdue one counts
    /// until a new round of the worker records the expiry, and an expired one until every request
    /// made since it began is scanned: one scan may leave some of them for the next.
    /// </summary>
    public Task<bool> IsReplayBatchUnread(DateTime now, CancellationToken cancellationToken)
    {
        var holding = HoldingsReplayBatchRepository.Holding(DbContext, now);
        var unscanned = GetAll().Where(row => row.CompletedAt == null);
        return DbContext
            .Set<HoldingsReplayBatch>()
            .AnyAsync(
                batch =>
                    batch.Phase == HoldingsReplayBatchPhase.Open
                    || holding.Any(row => row.Id == batch.Id)
                    || (
                        batch.Phase == HoldingsReplayBatchPhase.Expired
                        && unscanned.Any(row => row.RequestedAt >= batch.StartedAt)
                    ),
                cancellationToken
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
