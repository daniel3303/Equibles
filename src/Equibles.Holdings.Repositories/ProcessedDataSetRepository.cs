using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Holdings.Repositories;

public class ProcessedDataSetRepository : BaseRepository<ProcessedDataSet>
{
    public ProcessedDataSetRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public virtual Task QueueRealtimeReplay(CancellationToken cancellationToken) =>
        QueueMarker(ProcessedDataSet.RealtimeReplayPendingFileName, cancellationToken);

    /// <summary>Asks the worker to import every archive again under the present CUSIPs.</summary>
    public Task QueueFullReplay(CancellationToken cancellationToken) =>
        QueueMarker(ProcessedDataSet.RescanPendingFileName, cancellationToken);

    // Returns 0 when an earlier rescan's replay was still waiting.
    public Task<int> QueueRescanRealtimeReplay(CancellationToken cancellationToken) =>
        QueueMarker(ProcessedDataSet.RescanRealtimeReplayPendingFileName, cancellationToken);

    /// <summary>When the oldest rescan the realtime sweep still owes completed; null when unknown.</summary>
    public Task<DateTime?> GetRescanCatchUpSince(CancellationToken cancellationToken) =>
        GetByFileName(ProcessedDataSet.RescanCatchUpFileName)
            .Select(row => (DateTime?)row.CreationTime)
            .FirstOrDefaultAsync(cancellationToken);

    public Task StartRescanCatchUp(DateTime completedAt, CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "ProcessedDataSet" ("Id", "FileName", "SubmissionCount", "ParserVersion", "CreationTime")
            VALUES ({Guid.NewGuid()}, {ProcessedDataSet.RescanCatchUpFileName}, 0, 0, {completedAt})
            ON CONFLICT ("FileName") DO UPDATE SET "CreationTime" = EXCLUDED."CreationTime"
            """,
            cancellationToken
        );

    // When the pending replay was first queued, by a bulk import or a rescan; null while none is.
    public Task<DateTime?> GetRealtimeReplayQueuedAt(CancellationToken cancellationToken) =>
        GetAll()
            .Where(row => ProcessedDataSet.RealtimeReplayMarkers.Contains(row.FileName))
            .MinAsync(row => (DateTime?)row.CreationTime, cancellationToken);

    // Returns 0 when an interrupted audit had left its marker.
    public Task<int> QueueCoverageAudit(CancellationToken cancellationToken) =>
        QueueMarker(ProcessedDataSet.CoverageAuditPendingFileName, cancellationToken);

    /// <summary>Takes back the marker of an audit that stopped before it judged anything.</summary>
    public Task WithdrawCoverageAudit(CancellationToken cancellationToken) =>
        GetByFileName(ProcessedDataSet.CoverageAuditPendingFileName)
            .ExecuteDeleteAsync(cancellationToken);

    public async Task CompleteCoverageAudit(CancellationToken cancellationToken)
    {
        await GetByFileName(ProcessedDataSet.CoverageAuditPendingFileName)
            .ExecuteDeleteAsync(cancellationToken);
        await DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "ProcessedDataSet" ("Id", "FileName", "SubmissionCount", "ParserVersion", "CreationTime")
            VALUES ({Guid.NewGuid()}, {ProcessedDataSet.CoverageAuditedFileName}, 0, 0, clock_timestamp())
            ON CONFLICT ("FileName") DO UPDATE SET "CreationTime" = EXCLUDED."CreationTime"
            """,
            cancellationToken
        );
    }

    public virtual Task ExpireCoverageAudit(CancellationToken cancellationToken) =>
        GetByFileName(ProcessedDataSet.CoverageAuditedFileName)
            .ExecuteDeleteAsync(cancellationToken);

    private Task<int> QueueMarker(string fileName, CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO "ProcessedDataSet" ("Id", "FileName", "SubmissionCount", "ParserVersion", "CreationTime")
            VALUES ({Guid.NewGuid()}, {fileName}, 0, 0, clock_timestamp())
            ON CONFLICT ("FileName") DO NOTHING
            """,
            cancellationToken
        );

    /// <summary>
    /// The accessions an interrupted import of this archive committed. Rows written under another
    /// archive or parser version are deleted, since they no longer describe what is stored.
    /// </summary>
    public async Task<HashSet<string>> GetCommittedAccessions(
        string fileName,
        int parserVersion,
        string archiveFingerprint,
        CancellationToken cancellationToken
    )
    {
        var rows = DbContext
            .Set<ProcessedDataSetAccession>()
            .Where(row => row.FileName == fileName);
        await rows.Where(row =>
                row.ParserVersion != parserVersion || row.ArchiveFingerprint != archiveFingerprint
            )
            .ExecuteDeleteAsync(cancellationToken);
        return (
            await rows.Select(row => row.AccessionNumber).ToListAsync(cancellationToken)
        ).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public Task ClearCommittedAccessions(string fileName, CancellationToken cancellationToken) =>
        DbContext
            .Set<ProcessedDataSetAccession>()
            .Where(row => row.FileName == fileName)
            .ExecuteDeleteAsync(cancellationToken);

    public Task ClearAllCommittedAccessions(CancellationToken cancellationToken) =>
        DbContext.Set<ProcessedDataSetAccession>().ExecuteDeleteAsync(cancellationToken);

    public IQueryable<ProcessedDataSet> GetByFileName(string fileName)
    {
        return GetAll().Where(p => p.FileName == fileName);
    }
}
