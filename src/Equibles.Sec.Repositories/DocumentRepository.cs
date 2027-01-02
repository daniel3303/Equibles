using Equibles.Data;
using Equibles.Sec.Data.Extensions;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Repositories.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class DocumentRepository : BaseRepository<Document>
{
    private readonly IDocumentReadVisibility _visibility;

    public DocumentRepository(EquiblesFinancialDbContext dbContext)
        : this(dbContext, visibility: null) { }

    public DocumentRepository(
        EquiblesFinancialDbContext dbContext,
        IDocumentReadVisibility visibility
    )
        : base(dbContext)
    {
        _visibility = visibility;
    }

    /// <summary>Applies the host's read policy to a document query.</summary>
    public IQueryable<Document> FilterVisible(IQueryable<Document> documents) =>
        _visibility == null ? documents : _visibility.Apply(documents);

    public IQueryable<Document> GetVisibleDocuments(bool includeFirstSeen = false) =>
        FilterVisible(includeFirstSeen ? GetAllIncludingFirstSeen() : GetAll());

    public Task<bool> Exists(
        Guid issuerId,
        DocumentType documentType,
        DateOnly reportingDate,
        DateOnly reportingForDate,
        string accessionNumber = null
    ) => Exists(GetAll(), issuerId, documentType, reportingDate, reportingForDate, accessionNumber);

    public Task<bool> ExistsLive(
        Guid issuerId,
        DocumentType documentType,
        DateOnly reportingDate,
        DateOnly reportingForDate,
        string accessionNumber
    ) =>
        Exists(
            GetLiveDocuments(),
            issuerId,
            documentType,
            reportingDate,
            reportingForDate,
            accessionNumber
        );

    private static Task<bool> Exists(
        IQueryable<Document> documents,
        Guid issuerId,
        DocumentType documentType,
        DateOnly reportingDate,
        DateOnly reportingForDate,
        string accessionNumber
    )
    {
        var issuerDocuments = documents.Where(d => d.EquityIssuerId == issuerId);
        if (string.IsNullOrEmpty(accessionNumber))
        {
            return issuerDocuments.AnyAsync(d =>
                d.DocumentType == documentType
                && d.ReportingDate == reportingDate
                && d.ReportingForDate == reportingForDate
            );
        }

        // Distinct filings may share both dates. Only legacy rows fall back to the full key.
        return issuerDocuments.AnyAsync(d =>
            d.AccessionNumber == accessionNumber
            || (
                string.IsNullOrEmpty(d.AccessionNumber)
                && d.DocumentType == documentType
                && d.ReportingDate == reportingDate
                && d.ReportingForDate == reportingForDate
            )
        );
    }

    /// <summary>
    /// Has the document's facts read from a new capture with a full budget. Both fields are written even where the loaded
    /// document already has those values: a reader may have counted an attempt at the old capture, or finished it, since.
    /// </summary>
    public void RestartFactExtraction(Document document)
    {
        var entry = DbContext.Entry(document);
        document.XbrlFactsVersion = 0;
        document.XbrlFactsAttempts = 0;
        entry.Property(d => d.XbrlFactsVersion).IsModified = true;
        entry.Property(d => d.XbrlFactsAttempts).IsModified = true;
    }

    public IQueryable<Document> GetLiveDocuments() =>
        GetAll().ExcludeArchived(DbContext.Set<SecArchiveDocument>());

    /// <summary>The documents <see cref="GetLiveDocuments"/> leaves out.</summary>
    public IQueryable<Document> GetArchivedDocuments() =>
        GetAll().Where(d => DbContext.Set<SecArchiveDocument>().Any(a => a.DocumentId == d.Id));

    public Task<bool> HasArchiveDocuments(CancellationToken token) =>
        DbContext.Set<SecArchiveDocument>().AnyAsync(token);

    public bool SupportsSecAccessionLock => DbContext.Database.IsNpgsql();

    public Task LockSecAccession(string accession, CancellationToken token)
    {
        var key = $"sec-archive:{accession}";
        return DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))",
            token
        );
    }

    public Task<bool> HasAccessionUnderAnyIssuer(string accession, CancellationToken token)
    {
        var compact = accession.Replace("-", "");
        return GetAll()
            .AnyAsync(d => d.AccessionNumber == accession || d.AccessionNumber == compact, token);
    }

    public Task<bool> HasArchiveAccession(
        Guid issuerId,
        string accession,
        CancellationToken token
    ) =>
        DbContext
            .Set<SecArchiveDocument>()
            .AnyAsync(
                a => a.AccessionNumber == accession && a.Document.EquityIssuerId == issuerId,
                token
            );

    public IQueryable<Guid> GetPendingChunkDocumentIds(bool archive) =>
        GetAll()
            .Where(d =>
                DbContext.Set<SecArchiveDocument>().Any(a => a.DocumentId == d.Id) == archive
            )
            .Where(d =>
                d.ChunkedAt == null
                && d.Content != null
                && d.ChunkAttempts < Document.MaxChunkAttempts
            )
            .OrderBy(d => d.CreationTime)
            .ThenBy(d => d.Id)
            .Select(d => d.Id);

    /// <summary>
    /// Every document, those dated by the day they were first stored included
    /// (<see cref="DocumentType.DatedByFirstSeen"/>). A caller must word their date as first seen.
    /// </summary>
    public IQueryable<Document> GetAllIncludingFirstSeen() =>
        GetAll().IgnoreQueryFilters([Document.FirstSeenFilter]);

    public IQueryable<Document> GetByIssuerId(Guid issuerId)
    {
        return GetAll().Where(d => d.EquityIssuerId == issuerId);
    }

    // An earnings release is a current report under Item 2.02, Results of Operations and
    // Financial Condition; the item is the filer's own classification of the 8-K.
    public IQueryable<Document> GetEarningsReleasesByIssuerId(Guid issuerId) =>
        GetByIssuerId(issuerId)
            .Where(d =>
                d.DocumentType == DocumentType.EightK || d.DocumentType == DocumentType.EightKa
            )
            .ReportingItem("2.02");

    public IQueryable<Document> GetEarningsReleasesSince(DateOnly since) =>
        GetAll()
            .Where(d =>
                d.ReportingDate >= since
                && (d.DocumentType == DocumentType.EightK || d.DocumentType == DocumentType.EightKa)
            )
            .ReportingItem("2.02");

    public IQueryable<Document> GetByTicker(string ticker) =>
        GetAll().ForListingSymbol(ticker, DbContext);

    /// <summary>One filer's documents, or every filer's when no ticker is given.</summary>
    public IQueryable<Document> GetByOptionalTicker(string ticker, bool includeFirstSeen)
    {
        var documents = includeFirstSeen ? GetAllIncludingFirstSeen() : GetAll();
        return string.IsNullOrWhiteSpace(ticker)
            ? documents
            : documents.ForListingSymbol(ticker, DbContext);
    }

    public IQueryable<Document> GetByDocumentType(DocumentType documentType)
    {
        return GetAll().Where(d => d.DocumentType == documentType);
    }

    /// <summary>
    /// Documents stored since a time that still wait to be made searchable, apart from those chunking gave up on.
    /// Background passes over older text give way to them.
    /// </summary>
    public IQueryable<Document> GetAwaitingChunksStoredSince(DateTime since) =>
        GetLiveDocuments()
            .Where(d =>
                d.ChunkedAt == null
                && d.CreationTime >= since
                && d.ChunkAttempts < Document.MaxChunkAttempts
            );

    /// <summary>
    /// Marks those of the given pending documents that already have chunks but predate the
    /// completion marker, and returns their ids. The chunk probe runs once per given document on
    /// every call, so callers pass one batch and never the whole queue. A document another
    /// transaction holds is skipped and stays pending.
    /// </summary>
    public Task<List<Guid>> BackfillLegacyChunked(
        List<Guid> documentIds,
        DateTime chunkedAt,
        CancellationToken cancellationToken = default
    ) =>
        DbContext
            .Database.SqlQuery<Guid>(
                $"""
                WITH candidates AS MATERIALIZED (
                    SELECT d."Id"
                    FROM "Document" AS d
                    WHERE d."Id" = ANY({documentIds})
                      AND d."ChunkedAt" IS NULL
                      AND NOT EXISTS (
                          SELECT 1
                          FROM "SecArchiveDocument" AS a
                          WHERE a."DocumentId" = d."Id"
                      )
                      AND EXISTS (
                          SELECT 1
                          FROM "Chunk" AS c
                          WHERE c."DocumentId" = d."Id"
                      )
                    FOR UPDATE OF d SKIP LOCKED
                )
                UPDATE "Document" AS d
                SET "ChunkedAt" = {chunkedAt}
                FROM candidates AS c
                WHERE d."Id" = c."Id"
                RETURNING d."Id" AS "Value"
                """
            )
            .ToListAsync(cancellationToken);

    /// <summary>
    /// Claims one pending document for the current transaction. SKIP LOCKED keeps a concurrent
    /// content replacement or chunk reset authoritative: the worker skips that document until the
    /// reset commits instead of waiting and then writing a stale completion marker over it.
    /// </summary>
    public async Task<Document> GetPendingForUpdate(
        Guid documentId,
        CancellationToken cancellationToken = default
    )
    {
        // One round trip takes the lock and everything chunking reads: the issuer's listed ticker, the content file
        // and any chunks. Loaded one by one, as before, they cost five more round trips a document.
        var documents = await GetDbSet()
            .FromSqlInterpolated(
                $"""
                SELECT d.*
                FROM "Document" AS d
                WHERE d."Id" = {documentId}
                  AND d."ChunkedAt" IS NULL
                  AND d."ContentId" IS NOT NULL
                FOR UPDATE OF d SKIP LOCKED
                """
            )
            .Include(d => d.Issuer)
                .ThenInclude(i => i.Presentation)
                    .ThenInclude(p => p.Listing)
            .Include(d => d.Content)
            .Include(d => d.Chunks)
            .AsSingleQuery()
            .ToListAsync(cancellationToken);

        return documents.SingleOrDefault();
    }

    /// <summary>
    /// One form's chunked documents of one chunker version, newest filing first, apart from those
    /// whose replay failed since <paramref name="retryFailedBefore"/>. Both keys are equalities, so
    /// IX_Document_ChunkReplay gives the rows in this order without a sort.
    /// </summary>
    public IQueryable<Document> GetPendingChunkReplay(
        DocumentType documentType,
        int chunkerVersion,
        DateTime retryFailedBefore
    ) =>
        GetAll()
            .Where(d =>
                d.ChunkedAt != null
                && d.DocumentType == documentType
                && d.ChunkerVersion == chunkerVersion
                && (d.ChunkReplayFailedAt == null || d.ChunkReplayFailedAt < retryFailedBefore)
            )
            .OrderByDescending(d => d.ReportingDate)
            .ThenBy(d => d.Id);

    /// <summary>
    /// Claims one chunked document for the current transaction while its text is still
    /// <paramref name="contentId"/> and its chunks are an earlier chunker's; null otherwise, and
    /// null while another writer holds it.
    /// </summary>
    public async Task<Document> GetForChunkReplay(
        Guid documentId,
        Guid contentId,
        CancellationToken cancellationToken = default
    )
    {
        var documents = await GetDbSet()
            .FromSqlInterpolated(
                $"""
                SELECT d.*
                FROM "Document" AS d
                WHERE d."Id" = {documentId}
                  AND d."ContentId" = {contentId}
                  AND d."ChunkedAt" IS NOT NULL
                  AND d."ChunkerVersion" < {Document.CurrentChunkerVersion}
                FOR UPDATE OF d SKIP LOCKED
                """
            )
            .Include(d => d.Issuer)
                .ThenInclude(i => i.Presentation)
                    .ThenInclude(p => p.Listing)
            .AsSingleQuery()
            .ToListAsync(cancellationToken);

        return documents.SingleOrDefault();
    }

    /// <summary>
    /// The replaced documents marked as awaiting embeddings, archive documents included.
    /// </summary>
    public IQueryable<Document> GetAwaitingChunkReplayEmbedding() =>
        GetAll().Where(d => d.ChunkReplayAwaitingEmbeddingAt != null);

    /// <summary>
    /// Takes the mark off those of the given documents that wait for nothing any more: every chunk
    /// has an embedding, no chunk is left, or the text waits to be chunked again. A document another
    /// writer holds keeps its mark until the next call, so this never waits for, nor deadlocks with,
    /// a writer that locks several documents.
    /// </summary>
    public Task<int> ClearSettledChunkReplayEmbedding(
        List<Guid> documentIds,
        CancellationToken cancellationToken = default
    ) =>
        DbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""
            WITH settled AS MATERIALIZED (
                SELECT d."Id"
                FROM "Document" AS d
                WHERE d."Id" = ANY({documentIds})
                  AND d."ChunkReplayAwaitingEmbeddingAt" IS NOT NULL
                  AND (
                      d."ChunkedAt" IS NULL
                      OR NOT EXISTS (
                          SELECT 1
                          FROM "Chunk" AS c
                          WHERE c."DocumentId" = d."Id"
                            AND NOT EXISTS (
                                SELECT 1 FROM "Embedding" AS e WHERE e."ChunkId" = c."Id"
                            )
                      )
                  )
                FOR UPDATE OF d SKIP LOCKED
            )
            UPDATE "Document" AS d
            SET "ChunkReplayAwaitingEmbeddingAt" = NULL
            FROM settled AS s
            WHERE d."Id" = s."Id"
            """,
            cancellationToken
        );

    /// <summary>
    /// Records that replaying a document's chunks failed, and answers whether it had failed before.
    /// </summary>
    public async Task<bool> PersistChunkReplayFailure(
        Guid documentId,
        DateTime failedAt,
        CancellationToken cancellationToken = default
    )
    {
        var failedBefore = await GetAll()
            .AnyAsync(d => d.Id == documentId && d.ChunkReplayFailedAt != null, cancellationToken);
        await GetAll()
            .Where(d => d.Id == documentId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(x => x.ChunkReplayFailedAt, failedAt),
                cancellationToken
            );
        return failedBefore;
    }

    public IQueryable<Document> GetByXbrlStatus(XbrlCaptureStatus status)
    {
        return GetAll().Where(d => d.XbrlStatus == status);
    }

    public IQueryable<Document> GetByReportedStatementsStatus(XbrlCaptureStatus status)
    {
        return GetAll().Where(d => d.ReportedStatementsStatus == status);
    }

    /// <summary>
    /// Supported SEC filings whose retained originals are below the current builder version
    /// and under the retry ceiling. Shared by the worker and the backoffice pending metric.
    /// A known CIK and a stored or recoverable accession are required for recapture.
    /// </summary>
    public IQueryable<Document> GetPendingAsFiledHtml()
    {
        return GetLiveDocuments()
            .Where(d =>
                AsFiledHtmlDocumentTypes.Supported.Contains(d.DocumentType)
                && d.AsFiledHtmlVersion < Document.AsFiledHtmlBuilderVersion
                && d.AsFiledHtmlAttempts < Document.MaxAsFiledHtmlAttempts
                && (
                    d.AccessionNumber != null
                    || (d.SourceUrl != null && d.SourceUrl.Contains("/Archives/edgar/data/"))
                )
                && d.Issuer.Cik != null
                && d.Issuer.Cik != ""
            );
    }

    /// <summary>
    /// Documents whose stored Markdown predates the current normalization pipeline. EDGAR
    /// sources can be re-fetched; ESEF sources replay their retained envelope. This is the single definition of the normalized-content
    /// backfill work-set.
    /// </summary>
    public IQueryable<Document> GetPendingNormalizedContent()
    {
        return GetLiveDocuments()
            .Where(d =>
                (
                    d.NormalizedContentVersion < Document.FirstContentBuilderVersion
                    || (
                        d.NormalizedContentVersion < Document.NormalizedContentBuilderVersion
                        && d.DocumentType != DocumentType.EsefAnnualReport
                        && d.DocumentType != DocumentType.EsefReport
                    )
                    || (
                        (
                            d.DocumentType == DocumentType.EsefAnnualReport
                            || d.DocumentType == DocumentType.EsefReport
                        )
                        && (
                            (
                                d.XbrlType == XbrlType.InlineIxbrl
                                && d.NormalizedContentVersion < Document.EsefContentBuilderVersion
                            )
                            || (
                                d.NormalizedContentVersion
                                    < Document.EsefEmptyContentRecoveryVersion
                                && d.Content.Size == 0
                            )
                        )
                    )
                )
                && d.NormalizedContentAttempts < Document.MaxNormalizedContentAttempts
                && (
                    (
                        (
                            d.DocumentType == DocumentType.EsefAnnualReport
                            || d.DocumentType == DocumentType.EsefReport
                        )
                        && d.XbrlStatus == XbrlCaptureStatus.Captured
                        && (d.XbrlType == XbrlType.InlineIxbrl || d.XbrlType == XbrlType.JsonXbrl)
                        && d.XbrlContentId != null
                    )
                    || (
                        d.Issuer.Cik != null
                        && (
                            (d.AccessionNumber != null && d.AccessionNumber != "")
                            || (
                                d.SourceUrl != null && d.SourceUrl.Contains("/Archives/edgar/data/")
                            )
                        )
                        && d.DocumentType != DocumentType.EsefAnnualReport
                        && d.DocumentType != DocumentType.EsefReport
                    )
                )
            );
    }

    /// <summary>
    /// Ordered normalized-content work set aligned with IX_Document_NormalizationBackfill.
    /// The periodic stage drains 10-K/10-Q/ESEF first; the all-types stage reuses the same order.
    /// </summary>
    public IQueryable<Document> GetOrderedPendingNormalizedContent(bool includeAllDocumentTypes)
    {
        var pending = GetPendingNormalizedContent();
        if (!includeAllDocumentTypes)
        {
            pending = pending.Where(d =>
                d.DocumentType == DocumentType.TenK
                || d.DocumentType == DocumentType.TenQ
                || d.DocumentType == DocumentType.EsefAnnualReport
                || d.DocumentType == DocumentType.EsefReport
            );
        }

        return pending
            .OrderBy(d => d.DocumentType)
            .ThenBy(d => d.NormalizedContentVersion)
            .ThenBy(d => d.NormalizedContentAttempts)
            .ThenByDescending(d => d.ReportingDate)
            .ThenBy(d => d.Id);
    }

    /// <summary>
    /// One-batch dedup lookup for a (issuerId, type) scrape pass: the subset of
    /// <paramref name="accessionNumbers"/> already stored, plus the (filing date,
    /// report date) keys of legacy rows stored before accession stamping. Together
    /// they answer <see cref="Exists"/> for a whole filing list in two queries
    /// instead of one round-trip per filing.
    /// </summary>
    public async Task<(
        HashSet<string> KnownAccessions,
        HashSet<(DateOnly FilingDate, DateOnly ReportDate)> LegacyKeys
    )> GetKnownFilingKeys(
        Guid issuerId,
        DocumentType documentType,
        IReadOnlyCollection<string> accessionNumbers,
        CancellationToken cancellationToken = default
    )
    {
        var candidates = accessionNumbers.ToList();
        var knownAccessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (candidates.Count > 0)
        {
            var stored = await GetAll()
                .Where(d => d.EquityIssuerId == issuerId && candidates.Contains(d.AccessionNumber))
                .Select(d => d.AccessionNumber)
                .ToListAsync(cancellationToken);
            foreach (var accession in stored)
            {
                knownAccessions.Add(accession);
            }
        }

        var legacyPairs = await GetAll()
            .Where(d =>
                d.EquityIssuerId == issuerId
                && d.DocumentType == documentType
                && (d.AccessionNumber == null || d.AccessionNumber == "")
            )
            .Select(d => new { d.ReportingDate, d.ReportingForDate })
            .ToListAsync(cancellationToken);

        var legacyKeys = new HashSet<(DateOnly, DateOnly)>();
        foreach (var pair in legacyPairs)
        {
            legacyKeys.Add((pair.ReportingDate, pair.ReportingForDate));
        }

        return (knownAccessions, legacyKeys);
    }

    /// <summary>
    /// Persists ONLY the as-filed backfill attempt bookkeeping (attempt count and any
    /// accession derived from the source URL) for one document. Set-based so it can
    /// never flush unrelated tracked changes from the caller's context — the backfill
    /// calls this after a failed capture whose half-applied mutations must be discarded.
    /// </summary>
    public Task PersistAsFiledHtmlAttempt(
        Document document,
        CancellationToken cancellationToken = default
    )
    {
        return GetAll()
            .Where(d => d.Id == document.Id)
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(x => x.AsFiledHtmlAttempts, document.AsFiledHtmlAttempts)
                        .SetProperty(x => x.AccessionNumber, document.AccessionNumber),
                cancellationToken
            );
    }

    /// <summary>
    /// Persists only normalized-content retry bookkeeping after a failed attempt whose tracked
    /// normalization and file mutations have been discarded.
    /// </summary>
    public Task PersistNormalizedContentAttempt(
        Document document,
        CancellationToken cancellationToken = default
    )
    {
        return GetAll()
            .Where(d => d.Id == document.Id)
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(
                            x => x.NormalizedContentAttempts,
                            document.NormalizedContentAttempts
                        )
                        .SetProperty(x => x.AccessionNumber, document.AccessionNumber),
                cancellationToken
            );
    }

    /// <summary>
    /// Persists chunk-retry bookkeeping after a failed attempt whose transaction rolled back,
    /// and returns the new attempt count. The increment runs store-side so concurrent workers
    /// cannot lose an attempt to a stale in-memory value.
    /// </summary>
    public async Task<int> PersistChunkAttempt(
        Guid documentId,
        CancellationToken cancellationToken = default
    )
    {
        await GetAll()
            .Where(d => d.Id == documentId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(x => x.ChunkAttempts, x => x.ChunkAttempts + 1),
                cancellationToken
            );
        return await GetAll()
            .Where(d => d.Id == documentId)
            .Select(d => d.ChunkAttempts)
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Locks the document row and checks that its text file is still <paramref name="expectedContentId"/> before
    /// applying changes computed for that text. Throws <see cref="DbUpdateConcurrencyException"/> with nothing saved
    /// when another writer has replaced the text meanwhile.
    /// </summary>
    public async Task SaveUnchangedContent(
        Document document,
        Guid expectedContentId,
        Action beforeSave,
        CancellationToken cancellationToken = default
    )
    {
        if (!DbContext.Database.IsRelational())
        {
            var storedContentId = await GetAll()
                .AsNoTracking()
                .Where(d => d.Id == document.Id)
                .Select(d => (Guid?)d.ContentId)
                .SingleOrDefaultAsync(cancellationToken);
            if (storedContentId != expectedContentId)
                throw new DbUpdateConcurrencyException(
                    $"The text of document {document.Id} was replaced since it was loaded."
                );
            beforeSave?.Invoke();
            await SaveChanges();
            return;
        }

        await using var transaction = await CreateTransaction(
            System.Data.IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var currentContentId = await DbContext
            .Database.SqlQuery<Guid>(
                $"""
                SELECT d."ContentId" AS "Value"
                FROM "Document" AS d
                WHERE d."Id" = {document.Id}
                FOR UPDATE
                """
            )
            .SingleOrDefaultAsync(cancellationToken);
        if (currentContentId != expectedContentId)
            throw new DbUpdateConcurrencyException(
                $"The text of document {document.Id} was replaced since it was loaded."
            );

        beforeSave?.Invoke();
        await SaveChanges();
        await transaction.CommitAsync(cancellationToken);
    }

    public virtual Task<Document> GetWithContent(
        Guid id,
        CancellationToken cancellationToken = default
    ) => WithContent(GetAll(), id, cancellationToken);

    /// <summary>
    /// <see cref="GetWithContent"/> over <see cref="GetAllIncludingFirstSeen"/>, under the same duty to
    /// word the date as first seen.
    /// </summary>
    public virtual Task<Document> GetWithContentIncludingFirstSeen(
        Guid id,
        CancellationToken cancellationToken = default
    ) => WithContent(GetAllIncludingFirstSeen(), id, cancellationToken);

    /// <summary>Loads a readable document and its content, or returns null.</summary>
    public Task<Document> GetVisibleWithContent(
        Guid id,
        CancellationToken cancellationToken = default,
        bool includeFirstSeen = false
    ) =>
        _visibility != null
            ? WithContent(GetVisibleDocuments(includeFirstSeen), id, cancellationToken)
            : includeFirstSeen
                ? GetWithContentIncludingFirstSeen(id, cancellationToken)
                : GetWithContent(id, cancellationToken);

    private static async Task<Document> WithContent(
        IQueryable<Document> documents,
        Guid id,
        CancellationToken cancellationToken
    )
    {
        // The content bytes ride along eagerly: leaving File.FileContent to a lazy load
        // lets an aborted or transient load mid-request corrupt the navigation's loaded
        // state (the reference is non-null by construction) and crash the page instead
        // of rendering the document.
        return await documents
            .Include(d => d.Content)
                .ThenInclude(f => f.FileContent)
            .Include(d => d.Issuer)
            .FirstOrDefaultAsync(d => d.Id == id, cancellationToken);
    }

    public IQueryable<Document> GetByDateRange(DateOnly? fromDate = null, DateOnly? toDate = null)
    {
        var query = GetAll();

        if (fromDate.HasValue)
            query = query.Where(d => d.ReportingDate >= fromDate.Value);

        if (toDate.HasValue)
            query = query.Where(d => d.ReportingDate <= toDate.Value);

        return query;
    }
}
