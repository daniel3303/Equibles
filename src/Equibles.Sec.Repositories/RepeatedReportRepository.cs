using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class RepeatedReportRepository : BaseRepository<RepeatedReport>
{
    public RepeatedReportRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public Task Lock(ReportKey report, CancellationToken cancellationToken) =>
        Lock([report], [], cancellationToken);

    // Every writer orders the whole set before taking the first lock. The issuer namespace is
    // independent of financial statements, whose lease may already be held on another connection.
    public async Task Lock(
        IEnumerable<ReportKey> identities,
        Guid[] documentIds,
        CancellationToken cancellationToken
    )
    {
        if (!DbContext.Database.IsNpgsql())
            return;
        if (!HasActiveTransaction())
            throw new InvalidOperationException("Report locks require a transaction.");

        var keys = identities.Where(key => key != null).Distinct().ToList();
        foreach (var issuer in keys.Select(key => key.EquityIssuerId).Distinct().Order())
            await LockKey($"european-report-issuer:{issuer:N}", cancellationToken);

        // Both European forms share the existing period lock.
        var periods = keys.Where(key => key.Eligible)
            .Select(key => (key.EquityIssuerId, key.ReportingForDate))
            .Distinct()
            .Order();
        foreach (var (issuer, period) in periods)
            await LockKey($"european-report:{issuer:N}:{period:O}", cancellationToken);

        await LockDocuments(documentIds, cancellationToken);
    }

    public async Task LockDocuments(Guid[] documentIds, CancellationToken cancellationToken)
    {
        if (DbContext.Database.IsNpgsql() && documentIds.Length > 0)
            await DbContext.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT "Id" FROM "Document" WHERE "Id" = ANY({documentIds}) ORDER BY "Id" FOR UPDATE""",
                cancellationToken
            );
    }

    private Task LockKey(string key, CancellationToken cancellationToken) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))",
            cancellationToken
        );

    // A navigation join would silently lose marks with a missing or filtered endpoint.
    public IQueryable<ReportLink> GetLinks(IQueryable<RepeatedReport> marks)
    {
        var documents = DbContext.Set<Document>().IgnoreQueryFilters([Document.FirstSeenFilter]);
        var all = GetAll();
        return from mark in marks
            join copy in documents on mark.DocumentId equals copy.Id into copies
            from copy in copies.DefaultIfEmpty()
            join standing in documents on mark.StandingDocumentId equals standing.Id into originals
            from standing in originals.DefaultIfEmpty()
            select new ReportLink(
                mark.DocumentId,
                mark.StandingDocumentId,
                mark.ContentVersion,
                copy == null
                    ? null
                    : new ReportKey(copy.EquityIssuerId, copy.DocumentType, copy.ReportingForDate),
                standing == null
                    ? null
                    : new ReportKey(
                        standing.EquityIssuerId,
                        standing.DocumentType,
                        standing.ReportingForDate
                    ),
                all.Any(other => other.DocumentId == mark.StandingDocumentId)
            );
    }

    public Task<int> Clear(ReportLink link, CancellationToken cancellationToken) =>
        GetAll()
            .Where(mark =>
                mark.DocumentId == link.DocumentId
                && mark.StandingDocumentId == link.StandingDocumentId
                && mark.ContentVersion == link.ContentVersion
            )
            .ExecuteDeleteAsync(cancellationToken);

    public IQueryable<RepeatedReport> GetByReport(ReportKey report)
    {
        var documents = Documents(report).Select(d => d.Id);
        return GetAll().Where(repeated => documents.Contains(repeated.DocumentId));
    }

    public IQueryable<ReportCopy> GetCopies(ReportKey report) => Copies(Documents(report));

    public IQueryable<ReportCopy> GetCopies(Guid[] ids) =>
        Copies(
            DbContext
                .Set<Document>()
                .IgnoreQueryFilters([Document.FirstSeenFilter])
                .Where(d => ids.Contains(d.Id))
        );

    private static IQueryable<ReportCopy> Copies(IQueryable<Document> documents) =>
        documents.Select(d => new ReportCopy
        {
            DocumentId = d.Id,
            Key = new ReportKey(d.EquityIssuerId, d.DocumentType, d.ReportingForDate),
            ContentId = d.ContentId,
            LineCount = d.LineCount,
            TextSize = d.Content.Size,
            ContentVersion = d.NormalizedContentVersion,
            ReportingDate = d.ReportingDate,
            HasOriginal =
                d.AsFiledHtmlContentId != null
                || (
                    d.XbrlStatus == XbrlCaptureStatus.Captured && d.XbrlType == XbrlType.InlineIxbrl
                ),
            CanBeRebuilt =
                d.XbrlStatus == XbrlCaptureStatus.Captured
                && d.XbrlContentId != null
                && (d.XbrlType == XbrlType.InlineIxbrl || d.XbrlType == XbrlType.JsonXbrl),
        });

    /// <summary>
    /// Every company, form and stated period with more than one stored European report, or with one that is
    /// still marked: when its standing copy changes period or form, nothing else would find that mark, and it
    /// would keep hiding the only copy left.
    /// </summary>
    public IQueryable<ReportKey> GetReportsWithCopies(ReportKey after = null)
    {
        var reports = DbContext
            .Set<Document>()
            .Where(d =>
                (
                    d.DocumentType == DocumentType.EsefAnnualReport
                    || d.DocumentType == DocumentType.EsefReport
                )
                && d.ReportingForDate != DateOnly.MinValue
            );
        if (after != null)
            reports = reports.Where(d =>
                d.EquityIssuerId.CompareTo(after.EquityIssuerId) > 0
                || (
                    d.EquityIssuerId == after.EquityIssuerId
                    && d.ReportingForDate > after.ReportingForDate
                )
            );
        var withCopies = reports
            .GroupBy(d => new
            {
                d.EquityIssuerId,
                d.DocumentType,
                d.ReportingForDate,
            })
            .Where(copies => copies.Count() > 1)
            .Select(copies => new
            {
                copies.Key.EquityIssuerId,
                copies.Key.DocumentType,
                copies.Key.ReportingForDate,
            });
        var marks = GetAll();
        var marked = reports
            .Where(d => marks.Any(repeated => repeated.DocumentId == d.Id))
            .Select(d => new
            {
                d.EquityIssuerId,
                d.DocumentType,
                d.ReportingForDate,
            });
        return withCopies
            .Union(marked)
            .OrderBy(report => report.EquityIssuerId)
            .ThenBy(report => report.ReportingForDate)
            .Select(report => new ReportKey(
                report.EquityIssuerId,
                report.DocumentType,
                report.ReportingForDate
            ));
    }

    /// <summary>Sends texts to the normalization backfill, which writes them again from their originals.</summary>
    public Task<int> RequestRebuild(
        IReadOnlyCollection<Guid> documentIds,
        CancellationToken cancellationToken
    ) =>
        DbContext
            .Set<Document>()
            .Where(d => documentIds.Contains(d.Id))
            .ExecuteUpdateAsync(
                set =>
                    set.SetProperty(d => d.NormalizedContentVersion, 0)
                        .SetProperty(d => d.NormalizedContentAttempts, 0),
                cancellationToken
            );

    private IQueryable<Document> Documents(ReportKey report) =>
        DbContext
            .Set<Document>()
            .Where(d =>
                d.EquityIssuerId == report.EquityIssuerId
                && d.DocumentType == report.DocumentType
                && d.ReportingForDate == report.ReportingForDate
            );
}
