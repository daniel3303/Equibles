using System.Linq.Expressions;
using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore.Query;

namespace Equibles.UnitTests.Sec;

// Shared stubs for the HybridChunkSearcher unit tests: canned BM25 results, a spy on the
// corpus vector arm, and the minimal async-queryable plumbing the fused-id materialization
// needs. Shared by the document-scoped and Auto-vector-source test classes.
internal sealed class StubChunkRepository : ChunkRepository
{
    private readonly List<Chunk> _bm25Results;
    private readonly List<Chunk> _allChunks;

    public StubChunkRepository(List<Chunk> bm25Results, List<Chunk> allChunks)
        : base(null)
    {
        _bm25Results = bm25Results;
        _allChunks = allChunks;
    }

    public override Task<List<Chunk>> HybridSearch(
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
    )
    {
        return Task.FromResult(_bm25Results.Take(maxResults).ToList());
    }

    public override IQueryable<Chunk> GetAll() => new TestAsyncEnumerable<Chunk>(_allChunks);
}

// BM25 stub whose passes can individually time out (or fault with an arbitrary exception) —
// models the cold-index case where the per-statement budget fires. A pass that doesn't fail
// serves its canned results, and every pass records the statement budget it was handed so
// tests can pin the tightened degrade budget.
internal sealed class TimeoutChunkRepository : ChunkRepository
{
    private readonly bool _conjunctiveTimesOut;
    private readonly bool _disjunctiveTimesOut;
    private readonly Exception _conjunctiveError;
    private readonly List<Chunk> _conjunctiveResults;
    private readonly List<Chunk> _disjunctiveResults;
    private readonly List<Chunk> _allChunks;
    private readonly List<Chunk> _scopedFallbackResults;
    private readonly Exception _scopedFallbackError;
    private readonly List<Chunk> _reducedResults;
    private readonly bool _reducedTimesOut;
    private readonly List<Chunk> _conjunctivePartial;
    private readonly List<Chunk> _disjunctivePartial;
    private readonly int _coldPasses;
    private int _fullPasses;
    private string _originalText;

    public List<int?> ConjunctiveBudgets { get; } = [];

    // A disjunctive pass whose text differs from the caller's query is the shortened-query pass.
    public List<string> ReducedTexts { get; } = [];

    public List<int?> ReducedBudgets { get; } = [];

    public List<int?> DisjunctiveBudgets { get; } = [];

    public int ScopedFallbackCalls { get; private set; }

    // The scope the searcher handed the fallback, so a test can prove a document-scoped search
    // degrades on its own document rather than silently widening to the whole corpus.
    public string ScopedFallbackTicker { get; private set; }

    public Guid? ScopedFallbackDocumentId { get; private set; }

    public TimeoutChunkRepository(
        bool conjunctiveTimesOut = false,
        bool disjunctiveTimesOut = false,
        Exception conjunctiveError = null,
        List<Chunk> conjunctiveResults = null,
        List<Chunk> disjunctiveResults = null,
        List<Chunk> scopedFallbackResults = null,
        Exception scopedFallbackError = null,
        List<Chunk> allChunks = null,
        List<Chunk> reducedResults = null,
        bool reducedTimesOut = false,
        List<Chunk> conjunctivePartial = null,
        List<Chunk> disjunctivePartial = null,
        int coldPasses = 0
    )
        : base(null)
    {
        _coldPasses = coldPasses;
        _conjunctivePartial = conjunctivePartial ?? [];
        _disjunctivePartial = disjunctivePartial ?? [];
        _reducedResults = reducedResults ?? [];
        _reducedTimesOut = reducedTimesOut;
        _conjunctiveTimesOut = conjunctiveTimesOut;
        _disjunctiveTimesOut = disjunctiveTimesOut;
        _conjunctiveError = conjunctiveError;
        _conjunctiveResults = conjunctiveResults ?? [];
        _disjunctiveResults = disjunctiveResults ?? [];
        _scopedFallbackResults = scopedFallbackResults ?? [];
        _scopedFallbackError = scopedFallbackError;
        _allChunks = allChunks ?? [];
    }

    public override Task<List<Chunk>> HybridSearch(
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
    )
    {
        _originalText ??= searchText;
        if (!conjunctive && searchText != _originalText)
        {
            ReducedTexts.Add(searchText);
            ReducedBudgets.Add(commandTimeoutSeconds);
            if (_reducedTimesOut)
                throw new ChunkSearchTimeoutException(
                    "statement budget elapsed",
                    new TimeoutException()
                );
            return Task.FromResult(_reducedResults);
        }
        (conjunctive ? ConjunctiveBudgets : DisjunctiveBudgets).Add(commandTimeoutSeconds);
        if (conjunctive && _conjunctiveError != null)
            throw _conjunctiveError;
        // A cold index under load: the first full-query passes run out of budget, later ones
        // land on the pages those passes warmed.
        if (++_fullPasses <= _coldPasses)
            throw new ChunkSearchTimeoutException(
                "statement budget elapsed",
                new TimeoutException()
            );
        // A timed-out pass carries whatever its completed ranked-prefix rounds validated.
        if (conjunctive ? _conjunctiveTimesOut : _disjunctiveTimesOut)
            throw new ChunkSearchTimeoutException(
                "statement budget elapsed",
                new TimeoutException(),
                conjunctive ? _conjunctivePartial : _disjunctivePartial
            );
        return Task.FromResult(conjunctive ? _conjunctiveResults : _disjunctiveResults);
    }

    public override Task<List<Chunk>> HybridSearchScopedFallback(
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
        ScopedFallbackCalls++;
        ScopedFallbackTicker = ticker;
        ScopedFallbackDocumentId = documentId;
        if (_scopedFallbackError != null)
            throw _scopedFallbackError;
        return Task.FromResult(_scopedFallbackResults);
    }

    public override IQueryable<Chunk> GetAll() => new TestAsyncEnumerable<Chunk>(_allChunks);
}

internal sealed class StubEmbeddingRepository : EmbeddingRepository
{
    private readonly List<Guid> _similarChunkIds;
    private readonly bool _throwOnCorpusSearch;
    private readonly List<Embedding> _storedEmbeddings;
    private readonly List<List<Guid>> _earlierRankings;

    public bool SearchSimilarChunksCalled { get; private set; }

    public int Rankings { get; private set; }

    public string SearchSimilarChunksTicker { get; private set; }

    public StubEmbeddingRepository(
        List<Guid> similarChunkIds,
        bool throwOnCorpusSearch = false,
        List<Embedding> storedEmbeddings = null,
        List<List<Guid>> earlierRankings = null
    )
        : base(null)
    {
        _earlierRankings = earlierRankings ?? [];
        _similarChunkIds = similarChunkIds;
        _throwOnCorpusSearch = throwOnCorpusSearch;
        _storedEmbeddings = storedEmbeddings ?? [];
    }

    public override Task<List<Guid>> SearchSimilarChunks(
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
        SearchSimilarChunksCalled = true;
        SearchSimilarChunksTicker = ticker;
        if (_throwOnCorpusSearch)
            throw new InvalidOperationException("corpus vector arm unavailable");
        return Task.FromResult(
            Rankings++ < _earlierRankings.Count ? _earlierRankings[Rankings - 1] : _similarChunkIds
        );
    }

    // The pool re-rank's stored-vector lookup, served from the in-memory list so the
    // corpus-arm fallback path is exercisable without a database.
    public override IQueryable<Embedding> GetByChunks(IEnumerable<Chunk> chunks)
    {
        var ids = chunks.Select(chunk => chunk.Id).ToHashSet();
        return new TestAsyncEnumerable<Embedding>(
            _storedEmbeddings.Where(embedding => ids.Contains(embedding.ChunkId))
        );
    }
}

// Minimal in-memory IQueryable implementing EF Core's async query surface, so the
// fused-id materialization runs over a plain list.
internal sealed class TestAsyncEnumerable<T>
    : EnumerableQuery<T>,
        IAsyncEnumerable<T>,
        IQueryable<T>
{
    public TestAsyncEnumerable(IEnumerable<T> enumerable)
        : base(enumerable) { }

    public TestAsyncEnumerable(Expression expression)
        : base(expression) { }

    public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        new TestAsyncEnumerator<T>(this.AsEnumerable().GetEnumerator(), cancellationToken);

    IQueryProvider IQueryable.Provider => new TestAsyncQueryProvider<T>(this);
}

internal sealed class TestAsyncQueryProvider<TEntity> : IAsyncQueryProvider
{
    private readonly IQueryProvider _inner;

    internal TestAsyncQueryProvider(IQueryProvider inner) => _inner = inner;

    public IQueryable CreateQuery(Expression expression) =>
        new TestAsyncEnumerable<TEntity>(expression);

    public IQueryable<TElement> CreateQuery<TElement>(Expression expression) =>
        new TestAsyncEnumerable<TElement>(expression);

    public object Execute(Expression expression) => _inner.Execute(expression);

    public TResult Execute<TResult>(Expression expression) => _inner.Execute<TResult>(expression);

    public TResult ExecuteAsync<TResult>(
        Expression expression,
        CancellationToken cancellationToken = default
    )
    {
        var expectedResultType = typeof(TResult).GetGenericArguments()[0];
        var executionResult = _inner.Execute(expression);
        return (TResult)
            typeof(Task)
                .GetMethod(nameof(Task.FromResult))!
                .MakeGenericMethod(expectedResultType)
                .Invoke(null, [executionResult])!;
    }
}

internal sealed class TestAsyncEnumerator<T> : IAsyncEnumerator<T>
{
    private readonly IEnumerator<T> _inner;
    private readonly CancellationToken _cancellationToken;

    public TestAsyncEnumerator(IEnumerator<T> inner, CancellationToken cancellationToken)
    {
        _inner = inner;
        _cancellationToken = cancellationToken;
    }

    public T Current => _inner.Current;

    public ValueTask<bool> MoveNextAsync()
    {
        _cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_inner.MoveNext());
    }

    public ValueTask DisposeAsync()
    {
        _inner.Dispose();
        return ValueTask.CompletedTask;
    }
}
