using System.Diagnostics;
using Equibles.Data;
using Equibles.ParadeDB.EntityFrameworkCore;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories.Extensions;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Equibles.Sec.Repositories;

public class ChunkRepository : BaseRepository<Chunk>
{
    // Hard ceiling for the BM25 query. SearchAggregator advertises a 5s
    // per-provider budget via cooperative cancellation, but pdb.parse and
    // pdb.score don't check the token mid-execution — without this Postgres
    // happily runs the chunk search for minutes after the aggregator has
    // already returned Empty, pinning the Npgsql connection (issue #1026).
    private const int HybridSearchCommandTimeoutSeconds = 5;
    private const int ScopedFallbackDeadlineSeconds = 3;
    private const int ScopedFallbackCommandTimeoutSeconds = 5;

    // Bounds the length of search text, far above any real search: ranked text is read as query
    // syntax, and words past the bound are ignored rather than refused.
    public const int MaxSearchTextLength = 500;

    private readonly int _maximumCandidateCount = ChunkRankedScope.MaximumCandidateCount;
    private readonly TimeSpan _scopedFallbackDeadline = TimeSpan.FromSeconds(
        ScopedFallbackDeadlineSeconds
    );

    // A search in one company leaves out repeated reports, so copies never use up its candidates.
    private readonly bool _eachReportOnce;

    public ChunkRepository(EquiblesFinancialDbContext dbContext)
        : base(dbContext) { }

    public ChunkRepository(
        EquiblesFinancialDbContext dbContext,
        IOptions<RepeatedReportOptions> repeatedReports
    )
        : base(dbContext)
    {
        _eachReportOnce = repeatedReports.Value.ListOnce;
    }

    // A lower ranked-prefix ceiling lets an integration test exhaust the candidate budget cheaply.
    internal ChunkRepository(EquiblesFinancialDbContext dbContext, int maximumCandidateCount)
        : base(dbContext)
    {
        _maximumCandidateCount = maximumCandidateCount;
    }

    // A shorter fallback deadline lets unit tests exercise the linked timeout without waiting seconds.
    internal ChunkRepository(EquiblesFinancialDbContext dbContext, TimeSpan scopedFallbackDeadline)
        : base(dbContext)
    {
        _scopedFallbackDeadline = scopedFallbackDeadline;
    }

    public IQueryable<Chunk> GetUnembeddedChunks(bool archive) =>
        GetAll()
            .Where(c =>
                !c.Embeddings.Any()
                && DbContext.Set<SecArchiveDocument>().Any(a => a.DocumentId == c.DocumentId)
                    == archive
            );

    /// <summary>
    /// Locks a document's chunks for the current transaction and names them. One that another writer
    /// holds, such as a removal that has not committed, is left out and never waited for.
    /// </summary>
    public Task<List<Guid>> LockByDocument(Guid documentId, CancellationToken cancellationToken) =>
        DbContext
            .Database.SqlQuery<Guid>(
                $"""
                SELECT c."Id" AS "Value"
                FROM "Chunk" AS c
                WHERE c."DocumentId" = {documentId}
                FOR UPDATE OF c SKIP LOCKED
                """
            )
            .ToListAsync(cancellationToken);

    // Keep document ownership out of both id reads so the chunk and embedding indexes suffice.
    // The caller rechecks ownership and missing embeddings when loading the selected rows.
    public IQueryable<Chunk> ChunksAfter(Guid? after) =>
        after is { } id
            ? GetAll().Where(c => c.Id.CompareTo(id) > 0)
            : GetAll().Where(c => c.Id.CompareTo(Guid.Empty) >= 0);

    public IQueryable<Guid> MissingEmbeddingIds(Guid? after, Guid? through)
    {
        var range = ChunksAfter(after);
        if (through is { } end)
            range = range.Where(c => c.Id.CompareTo(end) <= 0);

        return range.Where(c => !c.Embeddings.Any()).OrderBy(c => c.Id).Select(c => c.Id);
    }

    // virtual: unit tests stub the search seam by subclassing (no BM25 index in a unit run).
    // commandTimeoutSeconds overrides the default statement budget for this one call — the
    // searcher tightens it on a degrade pass that follows an already timed-out pass.
    // conjunctive: true ANDs every query token (the precise default); false ORs them — used as a
    // recall fallback when the conjunctive pass starves (natural-language queries where one
    // non-matching word excludes every on-point chunk).
    public virtual Task<List<Chunk>> HybridSearch(
        string searchText,
        int maxResults,
        string ticker = null,
        IReadOnlyCollection<string> excludeTickers = null,
        Guid? documentId = null,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        bool conjunctive = true,
        int? commandTimeoutSeconds = null,
        CancellationToken cancellationToken = default
    ) =>
        HybridSearch(
            fund: null,
            searchText,
            maxResults,
            ticker,
            excludeTickers,
            documentId,
            documentTypes,
            startDate,
            endDate,
            conjunctive,
            commandTimeoutSeconds,
            cancellationToken
        );

    // The same search among the passages one fund's search may return; a null fund leaves it open.
    public virtual Task<List<Chunk>> HybridSearch(
        FundPassageScope fund,
        string searchText,
        int maxResults,
        string ticker = null,
        IReadOnlyCollection<string> excludeTickers = null,
        Guid? documentId = null,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        bool conjunctive = true,
        int? commandTimeoutSeconds = null,
        CancellationToken cancellationToken = default
    ) =>
        SearchIndex(
            fund,
            ParadeDbJsonQuery.Parse(
                BoundSearchText(searchText),
                lenient: true,
                conjunctionMode: conjunctive
            ),
            maxResults,
            ticker,
            excludeTickers,
            documentId,
            documentTypes,
            startDate,
            endDate,
            commandTimeoutSeconds,
            cancellationToken
        );

    internal static string BoundSearchText(string searchText)
    {
        if (searchText == null || searchText.Length <= MaxSearchTextLength)
            return searchText;
        // Never cut a surrogate pair in half.
        var length = char.IsHighSurrogate(searchText[MaxSearchTextLength - 1])
            ? MaxSearchTextLength - 1
            : MaxSearchTextLength;
        return searchText[..length];
    }

    // Only chunks containing the phrase's words consecutively and in order. The phrase goes through
    // the query parser as one quoted Content phrase, so the field's own tokenizer splits it; quote
    // and escape characters in the caller's text are separators, never syntax.
    public virtual Task<List<Chunk>> PhraseSearch(
        string phrase,
        int maxResults,
        string ticker = null,
        IReadOnlyCollection<string> excludeTickers = null,
        Guid? documentId = null,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        int? commandTimeoutSeconds = null,
        CancellationToken cancellationToken = default
    ) =>
        PhraseSearch(
            fund: null,
            phrase,
            maxResults,
            ticker,
            excludeTickers,
            documentId,
            documentTypes,
            startDate,
            endDate,
            commandTimeoutSeconds,
            cancellationToken
        );

    public virtual Task<List<Chunk>> PhraseSearch(
        FundPassageScope fund,
        string phrase,
        int maxResults,
        string ticker = null,
        IReadOnlyCollection<string> excludeTickers = null,
        Guid? documentId = null,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        int? commandTimeoutSeconds = null,
        CancellationToken cancellationToken = default
    ) =>
        SearchIndex(
            fund,
            PhraseClause(phrase),
            maxResults,
            ticker,
            excludeTickers,
            documentId,
            documentTypes,
            startDate,
            endDate,
            commandTimeoutSeconds,
            cancellationToken
        );

    internal static ParadeDbJsonQuery PhraseClause(string phrase)
    {
        var words = string.Join(
            ' ',
            (phrase ?? "")
                .Split(['"', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .Select(part => part.Trim())
                .Where(part => part.Length > 0)
        );
        return ParadeDbJsonQuery.Parse(
            $"{nameof(Chunk.Content)}:\"{words}\"",
            lenient: true,
            conjunctionMode: true
        );
    }

    // The Ticker field is raw-tokenized and fast, and its index token is the lowercased symbol.
    // A term set on it is not dependable: from pg_search 0.27.1 a ranked (Top K) scan
    // compares the stored, case-preserved value while other scans compare the index token,
    // and which one runs changes with the plan and the segment (paradedb/paradedb#7736), so
    // no casing of the set matches everywhere. A term query reads the index token on every
    // scan. The constant score is the one a term set gave, so ranking and scores stay as
    // they were.
    internal static ParadeDbJsonQuery TickerClause(string ticker) =>
        ParadeDbJsonQuery.ConstScore(TickerTerm(ticker), 1.0f);

    private static ParadeDbJsonQuery TickerTerm(string ticker) =>
        ParadeDbJsonQuery.Term(nameof(Chunk.Ticker), ticker.ToLowerInvariant());

    private async Task<List<Chunk>> SearchIndex(
        FundPassageScope fund,
        ParadeDbJsonQuery textClause,
        int maxResults,
        string ticker,
        IReadOnlyCollection<string> excludeTickers,
        Guid? documentId,
        IReadOnlyCollection<DocumentType> documentTypes,
        DateOnly? startDate,
        DateOnly? endDate,
        int? commandTimeoutSeconds,
        CancellationToken cancellationToken
    )
    {
        // Compose the text match and the ticker/document/type filters into one BM25
        // boolean query so ParadeDB resolves the filters INSIDE the index (with_index).
        // Layering them as SQL .Where(...) predicates instead made Postgres score every
        // text match first and post-filter the result on the heap (heap_filter) — for a
        // high-coverage ticker that scored set is enormous and blew the 5s budget (#2157).
        var clauses = new List<ParadeDbJsonQuery> { textClause };

        // DocumentType (single-token enum values) is indexed lowercased; a term set is an
        // exact, untokenized match, so the filter value must be lowercased to line up with
        // the indexed token. Ticker takes TickerClause. DocumentId is a UUID and matches
        // as-is. A symbol of one exact listing filters by its issuer's documents instead, as many as a US
        // filer's when the issuer also presents a US line, because their chunks carry
        // whichever presentation ticker they were cut under.
        if (ticker != null && !DocumentTickerQueryExtensions.ScopesByDocument(ticker))
            clauses.Add(TickerClause(ticker));

        if (documentId.HasValue)
            clauses.Add(ParadeDbJsonQuery.TermSet(nameof(Chunk.DocumentId), documentId.Value));

        // A fund's own passages are few and known, so the index ranks those alone.
        if (fund?.OwnChunkIds is { } ownChunkIds)
        {
            if (ownChunkIds.Count == 0)
                return [];
            clauses.Add(
                ParadeDbJsonQuery.TermSet(
                    nameof(Chunk.Id),
                    ownChunkIds.Select(id => (object)id).ToArray()
                )
            );
        }

        // Term sets filter without adding metadata relevance scores to the text ranking.
        if (documentTypes is { Count: > 0 })
            clauses.Add(
                ParadeDbJsonQuery.TermSet(
                    nameof(Chunk.DocumentType),
                    documentTypes.Select(t => (object)t.Value.ToLowerInvariant()).ToArray()
                )
            );

        // Set a hard CommandTimeout for this call so Postgres aborts the
        // statement independently of pdb.parse / pdb.score honouring the
        // cancellation token, then restore the prior value so other queries
        // sharing this DbContext are not affected.
        var timeoutSeconds = commandTimeoutSeconds ?? HybridSearchCommandTimeoutSeconds;
        var originalTimeout = DbContext.Database.GetCommandTimeout();
        DbContext.Database.SetCommandTimeout(timeoutSeconds);
        var stopwatch = Stopwatch.StartNew();
        var progress = new ChunkRankedProgress();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            // A search named to one document answers from it, repeated or not.
            var eachReportOnce =
                _eachReportOnce && fund == null && ticker != null && !documentId.HasValue;
            object[] repeated = [];
            if (ticker != null && DocumentTickerQueryExtensions.ScopesByDocument(ticker))
            {
                var documents = DbContext.Set<Document>().ForListingSymbol(ticker, DbContext);
                var listingDocuments = await (
                    eachReportOnce ? documents.EachReportOnce(DbContext) : documents
                )
                    .Select(document => (object)document.Id)
                    .ToArrayAsync(deadline.Token);
                if (listingDocuments.Length == 0)
                    return [];
                clauses.Add(ParadeDbJsonQuery.TermSet(nameof(Chunk.DocumentId), listingDocuments));
            }
            else if (eachReportOnce)
                repeated = await RepeatedReports(ticker)
                    .Select(document => (object)document.Id)
                    .ToArrayAsync(deadline.Token);
            var dateFilter = ChunkDateScope.IndexFilter(startDate, endDate);
            if (dateFilter != null)
            {
                if (
                    !await ChunkDateScope.HasParents(
                        DbContext,
                        ticker,
                        documentId,
                        documentTypes,
                        startDate,
                        endDate,
                        deadline.Token
                    )
                )
                    return [];
                clauses.Add(dateFilter);
            }
            var searchQuery = ParadeDbJsonQuery
                .Boolean(b =>
                {
                    b.Must(clauses.ToArray());
                    // Keep exclusions inside the index so ranking refills after a dominant filer.
                    if (excludeTickers is { Count: > 0 })
                        b.MustNot(excludeTickers.Select(TickerTerm).ToArray());
                    if (repeated.Length > 0)
                        b.MustNot(ParadeDbJsonQuery.TermSet(nameof(Chunk.DocumentId), repeated));
                })
                .ToJson();
            var query = DbContext
                .Set<Chunk>()
                .Where(c => EF.Functions.JsonSearch(c.Id, searchQuery));
            // Parallel workers are allowed: pg_search 0.25.11 fixed the server crash when a
            // cancelled search's leader terminates its workers mid-scan.
            return await ChunkRankedScope.Read(
                DbContext,
                query,
                maxResults,
                fund,
                ticker,
                startDate,
                endDate,
                stopwatch,
                timeoutSeconds,
                progress,
                _maximumCandidateCount,
                deadline.Token
            );
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ChunkSearchTimeoutException(
                $"BM25 chunk search exceeded its {timeoutSeconds}s statement budget.",
                exception,
                progress.Validated
            );
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                && !cancellationToken.IsCancellationRequested
                && IsStatementTimeout(exception, stopwatch.Elapsed, timeoutSeconds)
            )
        {
            // The hard CommandTimeout above fired (a cold BM25 index after a Postgres
            // restart can push a long multi-term query past the budget). Surface it as a
            // typed timeout so callers can degrade — run another pass, let the vector arm
            // answer — instead of failing the whole search, and so an empty result is
            // never conflated with "no matches".
            throw new ChunkSearchTimeoutException(
                $"BM25 chunk search exceeded its {timeoutSeconds}s statement budget.",
                exception,
                progress.Validated
            );
        }
        finally
        {
            DbContext.Database.SetCommandTimeout(originalTimeout);
        }
    }

    private IQueryable<Document> RepeatedReports(string ticker) =>
        DbContext
            .Set<RepeatedReport>()
            .Select(repeated => repeated.Document)
            .ForListingSymbol(ticker, DbContext);

    /// <summary>
    /// Resolve only the European document IDs in the ranked pool. Return null while every copy is shown.
    /// </summary>
    // virtual: unit tests stub the search seam by subclassing.
    public virtual async Task<Dictionary<Guid, StandingReport>> GetStandingReports(
        IReadOnlyCollection<Guid> documentIds,
        CancellationToken cancellationToken
    ) =>
        !_eachReportOnce ? null
        : documentIds.Count == 0 ? []
        : await DbContext
            .Set<RepeatedReport>()
            .Where(repeated => documentIds.Contains(repeated.DocumentId))
            .Select(repeated => new
            {
                repeated.DocumentId,
                repeated.StandingDocumentId,
                repeated.StandingDocument.ReportingDate,
            })
            .ToDictionaryAsync(
                repeated => repeated.DocumentId,
                repeated => new StandingReport(
                    repeated.StandingDocumentId,
                    repeated.ReportingDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)
                ),
                cancellationToken
            );

    // Bounded degrade for a SCOPED search whose ParadeDB pass timed out. A ticker or a document id
    // narrows this PostgreSQL full-text scan to one bounded slice before Content is parsed - the
    // Chunk ticker btree, or the unique DocumentId+Index btree - so a cold or contended BM25 index
    // can still return proven matches instead of a 500. Document scope earns the same degrade as
    // ticker scope and is strictly cheaper: one filing's chunks are a far smaller slice than a
    // large filer's whole corpus. It is never used for an UNSCOPED search, because generating
    // tsvectors over the whole Chunk table would recreate the very unbounded work this degrade
    // exists to avoid - hence the refusal in BuildScopedFallbackQuery rather than a silent scan.
    public virtual Task<List<Chunk>> HybridSearchScopedFallback(
        string searchText,
        int maxResults,
        string ticker = null,
        Guid? documentId = null,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        CancellationToken cancellationToken = default
    ) =>
        HybridSearchScopedFallback(
            fund: null,
            searchText,
            maxResults,
            ticker,
            documentId,
            documentTypes,
            startDate,
            endDate,
            cancellationToken
        );

    public virtual async Task<List<Chunk>> HybridSearchScopedFallback(
        FundPassageScope fund,
        string searchText,
        int maxResults,
        string ticker = null,
        Guid? documentId = null,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        CancellationToken cancellationToken = default
    )
    {
        var originalTimeout = DbContext.Database.GetCommandTimeout();
        DbContext.Database.SetCommandTimeout(ScopedFallbackCommandTimeoutSeconds);
        var stopwatch = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_scopedFallbackDeadline);
        try
        {
            var query = BuildScopedFallbackQuery(
                searchText,
                maxResults,
                ticker,
                documentId,
                documentTypes,
                startDate,
                endDate,
                fund
            );
            return await ExecuteScopedFallbackQuery(query, deadline.Token);
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new ChunkSearchTimeoutException(
                "Scoped full-text fallback search timed out.",
                exception
            );
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                && !cancellationToken.IsCancellationRequested
                && IsStatementTimeout(
                    exception,
                    stopwatch.Elapsed,
                    ScopedFallbackCommandTimeoutSeconds
                )
            )
        {
            throw new ChunkSearchTimeoutException(
                "Scoped full-text fallback search timed out.",
                exception
            );
        }
        finally
        {
            DbContext.Database.SetCommandTimeout(originalTimeout);
        }
    }

    // virtual: unit tests stub query execution without a database to pin deadline/timeout translation.
    protected virtual Task<List<Chunk>> ExecuteScopedFallbackQuery(
        IQueryable<Chunk> query,
        CancellationToken cancellationToken
    ) => query.ToListAsync(cancellationToken);

    internal IQueryable<Chunk> BuildScopedFallbackQuery(
        string searchText,
        int maxResults,
        string ticker = null,
        Guid? documentId = null,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        FundPassageScope fund = null
    )
    {
        // The scope is the whole safety argument for this query, so an unscoped call is refused
        // rather than served: without a ticker or a document id PostgreSQL would build tsvectors
        // over every chunk in the corpus, which is the unbounded work the BM25 budget already
        // failed on. Pinned by a unit test - a comment cannot enforce it.
        if (string.IsNullOrWhiteSpace(ticker) && !documentId.HasValue)
            throw new ArgumentException(
                "The full-text fallback requires a ticker or a document id; an unscoped scan would "
                    + "build tsvectors over the whole Chunk table.",
                nameof(ticker)
            );

        IQueryable<Chunk> query = DbContext.Set<Chunk>();

        // Narrow to the scope FIRST so the btree cuts the row set before Content is parsed. Both
        // filters apply when both are supplied; either alone is enough to bound the scan.
        if (!string.IsNullOrWhiteSpace(ticker))
        {
            var normalizedTicker = ticker.ToUpperInvariant();
            var scopedDocuments = DbContext.Set<Document>().ForListingSymbol(ticker, DbContext);
            if (_eachReportOnce && fund == null && !documentId.HasValue)
                scopedDocuments = scopedDocuments.EachReportOnce(DbContext);
            // Push the filing-date window into the document subquery so PostgreSQL narrows the
            // DocumentId set before evaluating to_tsvector over chunks.
            if (startDate is { } windowStart)
                scopedDocuments = scopedDocuments.Where(d => d.ReportingDate >= windowStart);
            if (endDate is { } windowEnd)
                scopedDocuments = scopedDocuments.Where(d => d.ReportingDate <= windowEnd);
            var documents = scopedDocuments.Select(document => document.Id);
            query = DocumentTickerQueryExtensions.ScopesByDocument(ticker)
                ? query.Where(c => documents.Contains(c.DocumentId))
                : query.Where(c =>
                    c.Ticker == normalizedTicker && documents.Contains(c.DocumentId)
                );
        }

        if (documentId.HasValue)
            query = query.Where(c => c.DocumentId == documentId.Value);

        if (fund != null)
            query = fund.Apply(query, DbContext);

        query = query.Where(c =>
            EF.Functions.ToTsVector("english", c.Content)
                .Matches(EF.Functions.WebSearchToTsQuery("english", searchText))
        );

        if (documentTypes is { Count: > 0 })
        {
            var types = documentTypes.ToList();
            query = query.Where(c => types.Contains(c.DocumentType));
        }

        // Match the primary search path's filing-date source of truth; the denormalized chunk
        // date can trail a corrected parent document date. Ticker-scoped queries already push
        // these bounds into the document subquery above.
        if (string.IsNullOrWhiteSpace(ticker))
        {
            if (startDate is { } windowStart)
                query = query.Where(c => c.Document.ReportingDate >= windowStart);
            if (endDate is { } windowEnd)
                query = query.Where(c => c.Document.ReportingDate <= windowEnd);
        }

        return query
            .OrderByDescending(c => c.Document.ReportingDate)
            .ThenBy(c => c.StartPosition)
            .Take(maxResults);
    }

    // How far past the statement budget an elapsed run may land and still be attributed to
    // it (the cancel round-trip adds a moment). Anything slower is some other wait.
    private const int StatementTimeoutSlackSeconds = 2;

    // Npgsql surfaces its CommandTimeout-triggered cancellation either as the raw backend
    // error (PostgresException 57014 "canceling statement due to user request") or wrapped
    // in an NpgsqlException with a TimeoutException inside, depending on where in the read
    // loop the cancel lands — walk the chain and match both shapes. EF's retry strategy can
    // wrap a read timeout after more than one statement budget has elapsed, so a provider read
    // timeout is still classified then. Other TimeoutException shapes are trusted only near the
    // statement budget: pool exhaustion and connect timeouts use the connection-string timeout.
    // A caller-requested cancellation surfaces as OperationCanceledException (or trips the
    // token) and is excluded at the catch site.
    // internal: the classification rules are pinned by unit tests.
    internal static bool IsStatementTimeout(
        Exception exception,
        TimeSpan elapsed,
        int budgetSeconds
    )
    {
        var withinBudgetWindow =
            elapsed <= TimeSpan.FromSeconds(budgetSeconds + StatementTimeoutSlackSeconds);
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.QueryCanceled })
                return true;
            if (
                current is NpgsqlException { InnerException: TimeoutException } readTimeout
                && readTimeout.Message.StartsWith(
                    "Exception while reading from stream",
                    StringComparison.Ordinal
                )
                && elapsed >= TimeSpan.FromSeconds(budgetSeconds)
            )
                return true;
            if (current is TimeoutException && withinBudgetWindow)
                return true;
        }

        return false;
    }
}
