using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories.Extensions;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace Equibles.Sec.Repositories;

public class EmbeddingRepository : BaseRepository<Embedding>
{
    // Hard ceiling for the corpus vector search, mirroring ChunkRepository.HybridSearch: until an
    // ANN (HNSW) index exists on the vector column this is a full-corpus distance scan, and pgvector
    // doesn't check the cancellation token mid-execution — without this a slow scan pins the Npgsql
    // connection past the caller's budget (issue #1026).
    private const int CorpusSearchCommandTimeoutSeconds = 5;

    private readonly IDocumentReadVisibility _visibility;

    public EmbeddingRepository(EquiblesFinancialDbContext dbContext)
        : this(dbContext, visibility: null) { }

    public EmbeddingRepository(
        EquiblesFinancialDbContext dbContext,
        IDocumentReadVisibility visibility
    ) : base(dbContext)
    {
        _visibility = visibility;
    }

    private IQueryable<Embedding> VisibleEmbeddings()
    {
        var query = GetAll();
        if (_visibility == null)
            return query;

        var parents = DocumentReadVisibility.ChunkParentIds(DbContext, _visibility);
        return query.Where(embedding => parents.Contains(embedding.Chunk.DocumentId));
    }

    public async Task<Embedding> GetByChunk(Chunk chunk)
    {
        return await GetAll().FirstOrDefaultAsync(e => e.ChunkId == chunk.Id);
    }

    // virtual: unit tests stub the pool re-rank's stored-vector seam by subclassing.
    public virtual IQueryable<Embedding> GetByChunks(IEnumerable<Chunk> chunks)
    {
        var chunkIds = chunks.Select(c => c.Id).ToList();
        return GetAll().Where(e => chunkIds.Contains(e.ChunkId));
    }

    public IQueryable<Embedding> GetByModel(string model)
    {
        return GetAll().Where(e => e.Model == model);
    }

    public async Task<List<Embedding>> SearchSimilar(
        float[] queryEmbedding,
        string model,
        int maxResults = 5
    )
    {
        var queryVector = new Vector(queryEmbedding);

        return await VisibleEmbeddings()
            .Where(e => e.Model == model)
            .OrderBy(e => e.Vector.CosineDistance(queryVector))
            .Take(maxResults)
            .ToListAsync();
    }

    /// <summary>
    /// Corpus-wide nearest neighbours for the hybrid searcher's <see cref="VectorSource.Table"/>
    /// arm, scoped through the Chunk navigation to the same ticker/document/type/date filters BM25
    /// applies so the two arms rank over the same universe. Returns chunk ids in similarity order.
    /// </summary>
    // virtual: unit tests stub the vector seam by subclassing (no pgvector in a unit run).
    public virtual Task<List<Guid>> SearchSimilarChunks(
        float[] queryEmbedding,
        string model,
        int maxResults,
        string ticker = null,
        Guid? documentId = null,
        DocumentType documentType = null,
        DateTime? startUtc = null,
        DateTime? endUtc = null,
        CancellationToken cancellationToken = default
    ) =>
        SearchSimilarChunks(
            fund: null,
            queryEmbedding,
            model,
            maxResults,
            ticker,
            documentId,
            documentType,
            startUtc,
            endUtc,
            cancellationToken
        );

    // The same search among the passages one fund's search may return; a null fund leaves it open.
    public virtual async Task<List<Guid>> SearchSimilarChunks(
        FundPassageScope fund,
        float[] queryEmbedding,
        string model,
        int maxResults,
        string ticker = null,
        Guid? documentId = null,
        DocumentType documentType = null,
        DateTime? startUtc = null,
        DateTime? endUtc = null,
        CancellationToken cancellationToken = default
    )
    {
        var queryVector = new Vector(queryEmbedding);
        var embeddings = ticker == null ? VisibleEmbeddings() : GetAll();
        var query = embeddings.Where(e => e.Model == model);

        if (ticker != null)
        {
            // Equality on the stored (uppercase) form, NOT lower() on the column: the wrapped
            // comparison defeated the Chunk ticker btree index, and the planner then answered a
            // ticker-scoped query by distance-sorting the ENTIRE Embedding table before the join
            // filtered it (85s on the production corpus vs ~250ms through the index). Tickers are
            // stored uppercase by the chunker; normalizing the parameter is a mechanical case
            // conversion, not classification.
            var normalizedTicker = ticker.ToUpperInvariant();
            var documents = DbContext
                .Set<Document>()
                .ForListingSymbol(ticker, DbContext);
            if (_visibility != null)
                documents = _visibility.Apply(documents);
            var documentIds = documents.Select(document => document.Id);
            query = query.Where(e => documentIds.Contains(e.Chunk.DocumentId));
            if (!DocumentTickerQueryExtensions.ScopesByDocument(ticker))
                query = query.Where(e => e.Chunk.Ticker == normalizedTicker);
        }

        if (documentId.HasValue)
            query = query.Where(e => e.Chunk.DocumentId == documentId.Value);

        if (fund != null)
            query = fund.Apply(query, DbContext);

        if (documentType != null)
            query = query.Where(e => e.Chunk.DocumentType == documentType);

        // Match the BM25 arm's source-of-truth date. Chunk.ReportingDate is a denormalized cache;
        // legacy transcript chunks can carry an obsolete calendar-quarter date (#7049).
        if (startUtc.HasValue)
        {
            var startDate = DateOnly.FromDateTime(startUtc.Value);
            query = query.Where(e => e.Chunk.Document.ReportingDate >= startDate);
        }

        if (endUtc.HasValue)
        {
            var endDate = DateOnly.FromDateTime(endUtc.Value);
            query = query.Where(e => e.Chunk.Document.ReportingDate <= endDate);
        }

        var originalTimeout = DbContext.Database.GetCommandTimeout();
        DbContext.Database.SetCommandTimeout(CorpusSearchCommandTimeoutSeconds);
        try
        {
            return await query
                .OrderBy(e => e.Vector.CosineDistance(queryVector))
                .Take(maxResults)
                .Select(e => e.ChunkId)
                .ToListAsync(cancellationToken);
        }
        finally
        {
            DbContext.Database.SetCommandTimeout(originalTimeout);
        }
    }

    public async Task<List<Embedding>> SearchSimilarWithThreshold(
        float[] queryEmbedding,
        string model,
        double threshold,
        int maxResults = 5
    )
    {
        var queryVector = new Vector(queryEmbedding);

        return await VisibleEmbeddings()
            .Where(e => e.Model == model && e.Vector.CosineDistance(queryVector) <= threshold)
            .OrderBy(e => e.Vector.CosineDistance(queryVector))
            .Take(maxResults)
            .ToListAsync();
    }
}
