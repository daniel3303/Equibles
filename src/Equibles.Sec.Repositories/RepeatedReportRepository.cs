using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class RepeatedReportRepository : BaseRepository<RepeatedReport>
{
    public RepeatedReportRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    /// <summary>
    /// Holds a company's reports of one period until the current transaction ends, so two copies stored at
    /// once cannot both miss each other.
    /// </summary>
    public Task Lock(ReportKey report, CancellationToken cancellationToken)
    {
        if (!DbContext.Database.IsNpgsql())
            return Task.CompletedTask;
        var key = $"european-report:{report.EquityIssuerId:N}:{report.ReportingForDate:O}";
        return DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))",
            cancellationToken
        );
    }

    public IQueryable<RepeatedReport> GetByReport(ReportKey report)
    {
        var documents = Documents(report).Select(d => d.Id);
        return GetAll().Where(repeated => documents.Contains(repeated.DocumentId));
    }

    public IQueryable<ReportCopy> GetCopies(ReportKey report) =>
        Documents(report)
            .Select(d => new ReportCopy
            {
                DocumentId = d.Id,
                ContentId = d.ContentId,
                LineCount = d.LineCount,
                TextSize = d.Content.Size,
                ContentVersion = d.NormalizedContentVersion,
                ReportingDate = d.ReportingDate,
                HasOriginal =
                    d.AsFiledHtmlContentId != null
                    || (
                        d.XbrlStatus == XbrlCaptureStatus.Captured
                        && d.XbrlType == XbrlType.InlineIxbrl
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
    public IQueryable<ReportKey> GetReportsWithCopies()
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
