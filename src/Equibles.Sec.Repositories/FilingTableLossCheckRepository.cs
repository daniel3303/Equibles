using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories.Extensions;

namespace Equibles.Sec.Repositories;

public class FilingTableLossCheckRepository : BaseRepository<FilingTableLossCheck>
{
    public FilingTableLossCheckRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public IQueryable<FilingTableLossCheck> GetByDocumentId(Guid documentId) =>
        GetAll().Where(check => check.DocumentId == documentId);

    public IQueryable<FilingTableLossCheck> GetByDetectorVersion(int detectorVersion) =>
        GetAll().Where(check => check.DetectorVersion == detectorVersion);

    /// <summary>
    /// Earnings releases (8-K, Item 2.02) whose text no content builder has rebuilt since it was first stored,
    /// that keep their as-filed page and whose present text and page this detector version has not settled. A page
    /// refused for its size is pending again once the limit admits it.
    /// </summary>
    public IQueryable<Document> GetPendingEarningsReleases(
        DateOnly since,
        int detectorVersion,
        long maxOriginalBytes
    ) =>
        DbContext
            .Set<Document>()
            .Where(d =>
                d.DocumentType == DocumentType.EightK
                && d.NormalizedContentVersion < Document.FirstContentBuilderVersion
                && d.ReportingDate >= since
                && d.AsFiledHtmlContentId != null
            )
            .ReportingItem("2.02")
            .Where(d =>
                !DbContext
                    .Set<FilingTableLossCheck>()
                    .Any(check =>
                        check.DocumentId == d.Id
                        && check.DetectorVersion >= detectorVersion
                        && check.ContentId == d.ContentId
                        && check.OriginalContentId == d.AsFiledHtmlContentId
                        && (
                            check.Outcome != FilingTableLossOutcome.NotCompared
                            || (
                                check.Attempts >= FilingTableLossCheck.MaxAttempts
                                && (
                                    check.SizeLimit == null
                                    || d.AsFiledHtmlUncompressedSize > maxOriginalBytes
                                )
                            )
                        )
                    )
            );

    /// <summary>The pending work, never-tried filings first and the newest of them before the rest.</summary>
    public IQueryable<Document> GetOrderedPendingEarningsReleases(
        DateOnly since,
        int detectorVersion,
        long maxOriginalBytes
    ) =>
        GetPendingEarningsReleases(since, detectorVersion, maxOriginalBytes)
            // A filing that failed goes behind the others, or a few unreadable ones would hold every batch.
            .OrderBy(d =>
                DbContext
                    .Set<FilingTableLossCheck>()
                    .Any(check =>
                        check.DocumentId == d.Id && check.DetectorVersion >= detectorVersion
                    )
            )
            .ThenByDescending(d => d.ReportingDate)
            .ThenBy(d => d.Id);

    /// <summary>
    /// Damaged filings whose stored text and retained page are still the two compared, whose text no content builder
    /// has rebuilt, and which these rebuild rules have neither settled nor tried too often.
    /// </summary>
    public IQueryable<FilingTableLossCheck> GetPendingReplacements(
        int detectorVersion,
        int rebuildVersion
    ) =>
        GetByDetectorVersion(detectorVersion)
            .Where(check =>
                check.Outcome == FilingTableLossOutcome.Damaged
                && check.ContentId == check.Document.ContentId
                && check.OriginalContentId == check.Document.AsFiledHtmlContentId
                && check.Document.NormalizedContentVersion < Document.FirstContentBuilderVersion
                && (
                    check.RebuildVersion < rebuildVersion
                    || (
                        check.Deferral == FilingTextDeferral.NotFinished
                        && check.RebuildAttempts < FilingTableLossCheck.MaxAttempts
                    )
                )
            );

    /// <summary>The pending replacements, never-tried filings first and the newest of them before the rest.</summary>
    public IQueryable<FilingTableLossCheck> GetOrderedPendingReplacements(
        int detectorVersion,
        int rebuildVersion
    ) =>
        GetPendingReplacements(detectorVersion, rebuildVersion)
            .OrderBy(check => check.RebuildVersion >= rebuildVersion)
            .ThenByDescending(check => check.Document.ReportingDate)
            .ThenBy(check => check.Id);

    /// <summary>Replaced filings whose new text is not searchable yet, apart from those chunking gave up on.</summary>
    public IQueryable<FilingTableLossCheck> GetReplacedAwaitingChunks() =>
        GetAll()
            .Where(check =>
                check.ReplacedAt != null
                && check.Document.ChunkedAt == null
                && check.Document.ChunkAttempts < Document.MaxChunkAttempts
            );
}
