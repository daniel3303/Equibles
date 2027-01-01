using System.Runtime.ExceptionServices;
using Equibles.Core.AutoWiring;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Equibles.Sec.Repositories.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// Single entry point for chunk retrieval. Runs the ParadeDB BM25 ranking and, when the embedding
/// server is available and a vector source is configured, a semantic ranking, then fuses the two
/// with Reciprocal Rank Fusion. The semantic arm is strictly additive: if embeddings are disabled,
/// the query can't be embedded, or the vector lookup fails, the result is the plain BM25 ranking —
/// the searcher falls back to the keyword hits. A fused ranking can choose a different source
/// for a repeated report, with a different number of matching passages.
/// A BM25 pass that blows its statement budget (<see cref="ChunkSearchTimeoutException"/>) degrades
/// the same way — the other pass and the vector arm still run; the timeout only resurfaces when the
/// search would otherwise return a false "no matches". A non-empty degraded result may therefore be
/// semantic-only (the keyword passes timed out while the vector arm answered) — that trade is
/// accepted deliberately: a somewhat weaker ranking beats an error, and the warning log is the
/// trace. The pass after a timed-out pass runs on a tighter statement budget, so one search can
/// never hold a connection for much more than a single full budget plus that reduced one. When
/// every full-length pass timed out, an opted-in search tries one last short-budget pass on the
/// query's few most specific terms (<see cref="Bm25QueryReducer"/>). A search still empty after a
/// timeout reruns its widest keyword pass once on the degraded budget, over pages the earlier
/// passes warmed, before the timeout reaches the caller.
/// A search scoped to one ticker OR one document has a third leg the corpus-wide search cannot
/// have: a bounded PostgreSQL full-text scan over that slice. When it answers, its proven matches
/// are returned as they are — the arms that just failed under the same load are not re-tried.
/// Where the host registered a <see cref="PassageWordCounts"/>, a search whose only filter is one
/// document does not need the index at all: its passages are read and ranked here, unless the query
/// holds syntax, the document is very long or the read fails.
/// </summary>
[Service(ServiceLifetime.Scoped)]
public partial class HybridChunkSearcher
{
    private readonly ChunkRepository _chunkRepository;
    private readonly EmbeddingRepository _embeddingRepository;
    private readonly IEmbeddingClient _embeddingClient;
    private readonly HybridSearchOptions _options;
    private readonly string _model;
    private readonly ILogger<HybridChunkSearcher> _logger;
    private readonly Lazy<PassageWordCounts> _wordCounts;
    private readonly FundPassages _fundPassages;

    // Without the fund passages, a search about one fund is a search of its issuer.
    public HybridChunkSearcher(
        ChunkRepository chunkRepository,
        EmbeddingRepository embeddingRepository,
        IEmbeddingClient embeddingClient,
        IOptions<HybridSearchOptions> options,
        IOptions<EmbeddingConfig> embeddingConfig,
        ILogger<HybridChunkSearcher> logger,
        Lazy<PassageWordCounts> wordCounts = null,
        FundPassages fundPassages = null
    )
    {
        _chunkRepository = chunkRepository;
        _embeddingRepository = embeddingRepository;
        _embeddingClient = embeddingClient;
        _options = options.Value;
        _model = embeddingConfig.Value.ModelName;
        _logger = logger;
        _wordCounts = wordCounts;
        _fundPassages = fundPassages;
    }

    // How much deeper the BM25 pool goes when a per-company cap is active: the cap
    // discards a dominant filer's surplus hits, so the pool must hold enough distinct
    // companies to refill the requested result count.
    private const int PerCompanyOverFetchFactor = 5;

    // Statement budget for a BM25 pass that runs AFTER another pass already timed out.
    // The timed-out pass warmed the index pages it died on (measured on the production
    // corpus: 6.2s cold vs 1.25s for the warm disjunctive pass), so a tighter budget
    // still lets the degrade succeed while bounding what one search can pin a database
    // connection for — the pair can never burn more than one full budget plus this (and the
    // shortened-query pass below, if it runs).
    private const int DegradedPassTimeoutSeconds = 3;

    // Statement budget for a SCOPED first pass (ticker or document). A scoped search has the
    // bounded full-text fallback below it, so it can afford to give up sooner than a corpus-wide
    // one, which has only the vector arm and the shortened-query pass behind it.
    private const int ScopedPassTimeoutSeconds = 3;

    // Statement budget for the shortened-query pass that runs only after every full-length
    // pass has timed out: the keyword passes stay bounded at 10s unscoped and 11s scoped.
    private const int ReducedPassTimeoutSeconds = 2;

    // How often a search looks for a fund's own passages past those that match in a sibling's part alone.
    private const int MaxOwnPassageLooks = 5;

    public async Task<List<Chunk>> Search(
        string query,
        int maxResults,
        string ticker = null,
        IReadOnlyCollection<string> excludeTickers = null,
        Guid? documentId = null,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        int maxResultsPerCompany = 0,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        bool disjunctiveFallback = false,
        SearchMatch match = SearchMatch.Ranked,
        string fundSeriesId = null,
        CancellationToken cancellationToken = default
    ) =>
        (
            await SearchDetailed(
                query,
                maxResults,
                ticker,
                excludeTickers,
                documentId,
                documentTypes,
                maxResultsPerCompany,
                startDate,
                endDate,
                disjunctiveFallback,
                match,
                fundSeriesId,
                cancellationToken
            )
        ).Chunks;

    // Search, plus whether a keyword pass ran out of budget: a timed-out pass keeps the matches
    // its completed rounds validated, so a non-empty answer can still be incomplete.
    // fundSeriesId names the one fund the search is about: its own parts of the filings come first,
    // then what is left without its siblings' parts.
    public Task<ChunkSearchOutcome> SearchDetailed(
        string query,
        int maxResults,
        string ticker = null,
        IReadOnlyCollection<string> excludeTickers = null,
        Guid? documentId = null,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        int maxResultsPerCompany = 0,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        bool disjunctiveFallback = false,
        SearchMatch match = SearchMatch.Ranked,
        string fundSeriesId = null,
        CancellationToken cancellationToken = default
    ) =>
        SearchDetailedWithVector(
            query,
            new QueryVector(_embeddingClient, query),
            maxResults,
            ticker,
            excludeTickers,
            documentId,
            documentTypes,
            maxResultsPerCompany,
            startDate,
            endDate,
            disjunctiveFallback,
            match,
            fundSeriesId,
            cancellationToken
        );

    // Searches up to several companies sequentially in caller-requested order, reusing one query
    // embedding and one shared wall-clock budget. Running the proven single-company path per target
    // avoids crowding a dominant filer into a shared candidate pool and preserves exact venue, fund,
    // vector, and scoped-fallback behavior without introducing multi-ticker query plans.
    public virtual async Task<List<CompanySearchResult>> SearchByCompaniesDetailed(
        string query,
        IReadOnlyList<CompanySearchTarget> targets,
        int maxResultsPerCompany,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        bool disjunctiveFallback = false,
        SearchMatch match = SearchMatch.Ranked,
        CancellationToken cancellationToken = default
    )
    {
        if (targets == null || targets.Count == 0)
            return [];

        var queryVector = new QueryVector(_embeddingClient, query);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_options.MultiCompanySearchTimeoutSeconds > 0)
            budget.CancelAfter(TimeSpan.FromSeconds(_options.MultiCompanySearchTimeoutSeconds));

        var results = new List<CompanySearchResult>(targets.Count);
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.IsCancellationRequested)
            {
                results.Add(
                    new CompanySearchResult(
                        target.Ticker,
                        [],
                        Incomplete: true,
                        TimedOut: true,
                        Unread: false
                    )
                );
                continue;
            }

            try
            {
                var outcome = await SearchDetailedWithVector(
                    query,
                    queryVector,
                    maxResultsPerCompany,
                    target.Ticker,
                    excludeTickers: null,
                    documentId: null,
                    documentTypes,
                    maxResultsPerCompany: 0,
                    startDate,
                    endDate,
                    disjunctiveFallback,
                    match,
                    target.FundSeriesId,
                    budget.Token
                );
                results.Add(
                    new CompanySearchResult(
                        target.Ticker,
                        outcome.Chunks,
                        outcome.Incomplete,
                        TimedOut: false,
                        outcome.Unread
                    )
                );
            }
            catch (ChunkSearchTimeoutException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Multi-company search timed out on {Ticker}",
                    target.Ticker
                );
                var partial = exception.PartialResults is { Count: > 0 }
                    ? exception
                        .PartialResults.DistinctBy(chunk => chunk.Id)
                        .Take(maxResultsPerCompany)
                        .ToList()
                    : [];
                results.Add(
                    new CompanySearchResult(
                        target.Ticker,
                        partial,
                        Incomplete: true,
                        TimedOut: true,
                        Unread: false
                    )
                );
            }
            catch (FundPassagesUnreadException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Multi-company search could not read fund passages for {Ticker}",
                    target.Ticker
                );
                results.Add(
                    new CompanySearchResult(
                        target.Ticker,
                        [],
                        Incomplete: true,
                        TimedOut: false,
                        Unread: true
                    )
                );
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                results.Add(
                    new CompanySearchResult(
                        target.Ticker,
                        [],
                        Incomplete: true,
                        TimedOut: true,
                        Unread: false
                    )
                );
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return results;
    }

    private async Task<ChunkSearchOutcome> SearchDetailedWithVector(
        string query,
        QueryVector queryVector,
        int maxResults,
        string ticker,
        IReadOnlyCollection<string> excludeTickers,
        Guid? documentId,
        IReadOnlyCollection<DocumentType> documentTypes,
        int maxResultsPerCompany,
        DateOnly? startDate,
        DateOnly? endDate,
        bool disjunctiveFallback,
        SearchMatch match,
        string fundSeriesId,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(fundSeriesId) || _fundPassages == null)
            return await SearchIn(fund: null, cancellationToken);

        // Both looks and the reads between them share one budget, so a fund costs no more time than a company.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(_options.FundSearchTimeoutSeconds));

        var chunks = new List<Chunk>();
        var incomplete = false;
        var unread = false;
        ChunkSearchTimeoutException timeout = null;
        try
        {
            await SearchOwnPassages();
        }
        catch (ChunkSearchTimeoutException exception)
        {
            _logger.LogWarning(
                exception,
                "Search of one fund's passages timed out; going on with the filings"
            );
            timeout = exception;
        }
        catch (OperationCanceledException exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                exception,
                "Search of one fund's passages used up its time; going on with the filings"
            );
            timeout = OutOfTime(exception);
        }

        if (chunks.Count < maxResults)
        {
            try
            {
                var rest = await SearchIn(
                    FundPassageScope.WithoutSiblings(fundSeriesId),
                    budget.Token
                );
                incomplete |= rest.Incomplete;
                chunks = chunks
                    .Concat(rest.Chunks)
                    .DistinctBy(chunk => chunk.Id)
                    .Take(maxResults)
                    .ToList();
            }
            catch (ChunkSearchTimeoutException exception)
            {
                _logger.LogWarning(exception, "Search beside one fund's passages timed out");
                timeout ??= exception;
            }
            catch (OperationCanceledException exception)
                when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(exception, "Search beside one fund's passages ran out of time");
                timeout ??= OutOfTime(exception);
            }
        }
        // The semantic arm swallows a cancellation, so the caller's own is looked for here.
        cancellationToken.ThrowIfCancellationRequested();
        if (chunks.Count == 0 && timeout != null)
            ExceptionDispatchInfo.Capture(timeout).Throw();
        if (chunks.Count == 0 && unread)
            throw new FundPassagesUnreadException();
        if (chunks.Count == 0 && incomplete)
            throw new ChunkSearchTimeoutException(
                "No verified matches remained after a partial search.",
                null
            );
        return new ChunkSearchOutcome(chunks, incomplete || unread || timeout != null, unread);

        // A passage that matched in a sibling's part alone took the place of a lower one of the fund's own, so the
        // search runs again without it while such passages fill the answer.
        async Task SearchOwnPassages()
        {
            using var ownBudget = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            ownBudget.CancelAfter(TimeSpan.FromSeconds(_options.FundSearchTimeoutSeconds / 2.0));
            var texts = new Dictionary<Guid, string>();
            for (var reread = 0; ; reread++)
            {
                var own = await _fundPassages.OwnScope(
                    fundSeriesId,
                    documentId,
                    documentTypes,
                    startDate,
                    endDate,
                    ownBudget.Token
                );
                await LookThrough(own, texts, ownBudget.Token);
                // The scope names its passages by id, so the looks could not find the ones that took
                // the place of a passage replaced since.
                if (
                    own == null
                    || reread == ChunkRankedScope.MaximumRereads
                    || !await ChunkRankedScope.AnyRemoved(
                        _chunkRepository.GetAll(),
                        own.OwnChunkIds,
                        ownBudget.Token
                    )
                )
                    return;
            }
        }

        async Task LookThrough(
            FundPassageScope own,
            Dictionary<Guid, string> texts,
            CancellationToken token
        )
        {
            var anyOnly = new HashSet<Guid>();
            List<Chunk> kept = [];
            for (var look = 1; own is { OwnChunkIds.Count: > 0 }; look++)
            {
                var evidence = new FundSearchEvidence(query, match, anyOnly);
                ChunkSearchOutcome found;
                try
                {
                    found = await SearchIn(own, token, evidence);
                }
                catch (ChunkSearchTimeoutException exception)
                    when (match == SearchMatch.Phrase && exception.PartialResults.Count > 0)
                {
                    var pool = await PreparePool(
                        exception.PartialResults.DistinctBy(chunk => chunk.Id),
                        marketWide: false,
                        excludeTickers,
                        documentTypes,
                        null,
                        token
                    );
                    var partial = ApplyPoolControls(pool.Chunks, maxResultsPerCompany)
                        .Take(maxResults)
                        .ToList();
                    found = new ChunkSearchOutcome(partial, Incomplete: true);
                }
                var cut = await _fundPassages.CutToFund(
                    fundSeriesId,
                    found.Chunks,
                    query,
                    evidence,
                    texts,
                    token,
                    cancellationToken
                );
                kept = kept.Concat(cut.Kept)
                    .DistinctBy(chunk => chunk.Id)
                    .Take(maxResults)
                    .ToList();
                chunks = kept;
                incomplete |= found.Incomplete;
                unread |= cut.Unread;
                if (
                    kept.Count == maxResults
                    || cut.Dropped.Count == 0
                    || found.Chunks.Count < maxResults
                )
                    return;
                if (look == MaxOwnPassageLooks)
                    throw new ChunkSearchTimeoutException(
                        "Passages of other funds filled every look at one fund's passages.",
                        null
                    );
                // A conjunction split across funds can still qualify on a real any-word pass.
                // Keep it in that scope without letting it fill the next conjunction again.
                var dropped = cut.Dropped;
                if (disjunctiveFallback && evidence.RetryAsAny.Count > 0)
                {
                    anyOnly.UnionWith(dropped.Where(evidence.RetryAsAny.Contains));
                    dropped = dropped.Except(evidence.RetryAsAny).ToList();
                }
                own = own.Except(dropped);
            }
        }

        static ChunkSearchTimeoutException OutOfTime(OperationCanceledException exception) =>
            new("The search of one fund's filings exceeded its time budget.", exception);

        Task<ChunkSearchOutcome> SearchIn(
            FundPassageScope fund,
            CancellationToken token,
            FundSearchEvidence evidence = null
        ) =>
            SearchScope(
                fund,
                evidence,
                query,
                queryVector,
                maxResults,
                ticker,
                excludeTickers,
                documentId,
                documentTypes,
                maxResultsPerCompany,
                startDate,
                endDate,
                disjunctiveFallback,
                match,
                token
            );
    }

    private async Task<ChunkSearchOutcome> SearchScope(
        FundPassageScope fund,
        FundSearchEvidence evidence,
        string query,
        QueryVector queryVector,
        int maxResults,
        string ticker,
        IReadOnlyCollection<string> excludeTickers,
        Guid? documentId,
        IReadOnlyCollection<DocumentType> documentTypes,
        int maxResultsPerCompany,
        DateOnly? startDate,
        DateOnly? endDate,
        bool disjunctiveFallback,
        SearchMatch match,
        CancellationToken cancellationToken,
        int rereads = 0
    )
    {
        if (match == SearchMatch.Phrase)
            return new ChunkSearchOutcome(
                await SearchPhrase(
                    fund,
                    query,
                    maxResults,
                    ticker,
                    excludeTickers,
                    documentId,
                    documentTypes,
                    maxResultsPerCompany,
                    startDate,
                    endDate,
                    cancellationToken
                ),
                Incomplete: false
            );

        // When the semantic arm is live, BM25 returns a deeper pool so RRF has more to reorder;
        // otherwise it returns exactly what the caller asked for. A per-company cap also deepens
        // the pool: capping discards surplus hits, and the pool must still fill maxResults. So does
        // a market-wide search, whose repeated passages of a combined filing are discarded.
        var semanticActive =
            _options.Enabled
            && _options.VectorSource != VectorSource.Off
            && _embeddingClient.IsEnabled;

        // The in-memory ranking reads the whole filing, including passages of sibling funds.
        if (
            fund == null
            && _wordCounts != null
            && documentId.HasValue
            && ticker == null
            && excludeTickers is not { Count: > 0 }
            && documentTypes is not { Count: > 0 }
            && maxResultsPerCompany <= 0
            && !startDate.HasValue
            && !endDate.HasValue
            && await SearchOneDocument(
                query,
                queryVector,
                documentId.Value,
                maxResults,
                disjunctiveFallback,
                semanticActive,
                cancellationToken
            )
                is { } answered
        )
            return answered;

        // The corpus vector arm ranks stored vectors directly, so it can surface chunks BM25
        // never retrieved — but corpus-WIDE it needs an ANN index to stay inside the query
        // budget, so it only runs when configured (VectorSource.Table). A DOCUMENT-scoped
        // search is the exception: one document's chunks are a bounded set served by the
        // existing btree indexes, so the exhaustive in-document ranking is always safe — and
        // it is what makes a purely semantic question (zero token overlap with the filing's
        // wording) findable at all. Under Auto (the default) a TICKER-scoped search takes the
        // same exhaustive path: a company's chunks are a bounded set reached through the Chunk
        // ticker btree index (measured ~250ms for a large filer vs 85s corpus-wide), and the
        // SemanticTimeoutSeconds budget still bounds an outlier company.
        var corpusArmSafe =
            semanticActive
            && (
                _options.VectorSource == VectorSource.Table
                || documentId.HasValue
                || (
                    _options.VectorSource == VectorSource.Auto && !string.IsNullOrWhiteSpace(ticker)
                )
            );
        // The slot looks for the newest filings below the returned results, so it needs the pool.
        var newestFilingSlot =
            !string.IsNullOrWhiteSpace(ticker)
            && !documentId.HasValue
            && documentTypes is { Count: > 0 }
            && !startDate.HasValue
            && !endDate.HasValue
            && maxResults > 1;
        var bm25Limit = maxResults;
        if (semanticActive || newestFilingSlot)
            bm25Limit = Math.Max(bm25Limit, _options.CandidatePoolSize);
        if (maxResultsPerCompany > 0)
            bm25Limit = Math.Max(bm25Limit, maxResults * PerCompanyOverFetchFactor);
        if (IsMarketWide(ticker, documentId))
            bm25Limit = Math.Max(bm25Limit, MarketWidePool(maxResults));

        // A ticker or a document id bounds the PostgreSQL full-text degrade below, so both scopes
        // get the shorter first-pass budget and both get the fallback. A document-scoped search
        // used to have NEITHER: its BM25 pass ran on the full corpus budget and, when the vector
        // arm was also down, the timeout surfaced as a failed tool call over a filing whose chunks
        // are a handful of rows (production, 2026-09-02).
        var scopedFallbackAvailable = ticker != null || documentId.HasValue;

        // A sparse check can also be the final pool. Reuse its selection unless another
        // pass appended candidates or fusion changed the ranking.
        var marketWide = fund == null && IsMarketWide(ticker, documentId);
        List<Chunk> countedInput = null;
        SearchPool counted = null;
        async Task<int> CountPassages(List<Chunk> ranked)
        {
            if (!marketWide)
                return ranked.Select(chunk => PassageOf(chunk)).Distinct().Count();

            countedInput = ranked;
            counted = await PreparePool(
                ranked,
                marketWide,
                excludeTickers,
                documentTypes,
                null,
                cancellationToken
            );
            return counted
                .Chunks.Select(chunk => PassageOf(chunk, counted.Standing))
                .Distinct()
                .Count();
        }

        async Task<List<Chunk>> Select(
            List<Chunk> ranked,
            IReadOnlyDictionary<Guid, double> scores = null
        )
        {
            var selected = ReferenceEquals(countedInput, ranked)
                ? counted
                : await PreparePool(
                    ranked,
                    marketWide,
                    excludeTickers,
                    documentTypes,
                    scores,
                    cancellationToken
                );
            var pool = ApplyPoolControls(selected.Chunks, maxResultsPerCompany, selected.Standing);
            return newestFilingSlot
                ? NewestFilingSlot.Fill(pool.ToList(), query, documentTypes, maxResults)
                : pool.Take(maxResults).ToList();
        }

        // One keyword pass over this search's scope.
        async Task<List<Chunk>> SearchKeywords(
            string text,
            bool conjunctive,
            int? commandTimeoutSeconds
        )
        {
            if (fund == null)
                return await _chunkRepository.HybridSearch(
                    text,
                    bm25Limit,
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

            var scope = conjunctive && evidence != null ? evidence.ConjunctionScope(fund) : fund;
            if (scope.OwnChunkIds is { Count: 0 })
                return [];
            try
            {
                var hits = await _chunkRepository.HybridSearch(
                    scope,
                    text,
                    bm25Limit,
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
                evidence?.Found(hits, text, conjunctive);
                return hits;
            }
            catch (ChunkSearchTimeoutException exception)
            {
                evidence?.Found(exception.PartialResults, text, conjunctive);
                throw;
            }
        }

        List<Chunk> bm25;
        ChunkSearchTimeoutException bm25Timeout = null;
        var scopedFallbackAnswered = false;
        try
        {
            bm25 = await SearchKeywords(
                query,
                conjunctive: true,
                commandTimeoutSeconds: scopedFallbackAvailable ? ScopedPassTimeoutSeconds : null
            );
        }
        catch (ChunkSearchTimeoutException exception)
        {
            // A cold BM25 index (first touch after a Postgres restart) can push a long
            // conjunctive query past its statement budget. Degrade to the matches the pass
            // validated before it ran out instead of failing the whole search: the disjunctive
            // fallback and the corpus vector arm below can still answer — and the timed-out
            // statement itself warmed the index pages, so they usually do. The timeout is kept
            // so an empty final result surfaces it rather than reading as "no matches".
            _logger.LogWarning(exception, "Conjunctive BM25 pass timed out; degrading");
            bm25 = exception.PartialResults.ToList();
            bm25Timeout = exception;

            if (scopedFallbackAvailable)
            {
                try
                {
                    var fallback =
                        fund == null
                            ? await _chunkRepository.HybridSearchScopedFallback(
                                query,
                                bm25Limit,
                                ticker,
                                documentId,
                                documentTypes,
                                startDate,
                                endDate,
                                cancellationToken
                            )
                            : await _chunkRepository.HybridSearchScopedFallback(
                                fund,
                                query,
                                bm25Limit,
                                ticker,
                                documentId,
                                documentTypes,
                                startDate,
                                endDate,
                                cancellationToken
                            );
                    if (fallback.Count > 0)
                    {
                        bm25 = fallback;
                        scopedFallbackAnswered = true;
                        bm25Timeout = null;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception fallbackException)
                    when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        fallbackException,
                        "Scoped full-text fallback failed; continuing search degradation"
                    );
                }
            }
        }

        // ParadeDB can occasionally materialize the same indexed row more than once. Rankings
        // must contain unique ids: duplicates would make the pool look full, be counted twice by
        // RRF, and make the final id-to-chunk lookup throw. Keep the first occurrence because it
        // has the best BM25 rank.
        bm25 = bm25.DistinctBy(chunk => chunk.Id).ToList();

        // Opt-in recall fallback: BM25 ANDs every query token, so a wordy natural-language
        // query where a single token has no match ("drivers" vs the filing's "driven")
        // excludes every on-point chunk. When the conjunctive pass can't fill the request,
        // top up from a disjunctive (any-token) pass — conjunctive hits keep their rank and
        // the broader hits only append after them, so precise matches never lose position.
        if (
            !scopedFallbackAnswered
            && disjunctiveFallback
            && await CountPassages(bm25) < maxResults
        )
        {
            try
            {
                var disjunctive = await SearchKeywords(
                    query,
                    conjunctive: false,
                    // After a timed-out conjunctive pass the fallback runs on the pages
                    // that pass just warmed — tighten its budget so the pair stays
                    // bounded (see DegradedPassTimeoutSeconds).
                    commandTimeoutSeconds: bm25Timeout != null ? DegradedPassTimeoutSeconds : null
                );
                bm25 = bm25.Concat(disjunctive).DistinctBy(chunk => chunk.Id).ToList();
                // The disjunctive pass matches a superset of the conjunctive pass, so its
                // completed result also answers for a timed-out conjunctive pass — an
                // empty pool now genuinely means "no matches", not "ran out of budget".
                bm25Timeout = null;
            }
            catch (ChunkSearchTimeoutException exception)
            {
                _logger.LogWarning(
                    exception,
                    "Disjunctive BM25 fallback timed out; keeping the conjunctive results"
                );
                bm25 = bm25.Concat(exception.PartialResults).DistinctBy(chunk => chunk.Id).ToList();
                bm25Timeout ??= exception;
            }
        }

        // Every full-length pass timed out and nothing answered: retry once with the query cut
        // to its few most specific terms, which reads far fewer posting lists. It is an any-term
        // pass, so it runs only for callers that opted into the disjunctive fallback. Its hits
        // cover part of the query, so an empty result still proves nothing and the timeout
        // stays armed.
        if (
            disjunctiveFallback
            && !scopedFallbackAnswered
            && bm25.Count == 0
            && bm25Timeout != null
            && Bm25QueryReducer.Reduce(query) is { } reducedQuery
        )
        {
            try
            {
                bm25 = (
                    await SearchKeywords(
                        reducedQuery,
                        conjunctive: false,
                        commandTimeoutSeconds: ReducedPassTimeoutSeconds
                    )
                )
                    .DistinctBy(chunk => chunk.Id)
                    .ToList();
                if (bm25.Count > 0)
                    _logger.LogWarning(
                        "BM25 passes timed out; answered from the shortened query {ReducedQuery}",
                        reducedQuery
                    );
            }
            catch (ChunkSearchTimeoutException exception)
            {
                if (evidence != null)
                    bm25 = exception.PartialResults.DistinctBy(chunk => chunk.Id).ToList();
                _logger.LogWarning(exception, "Shortened-query BM25 pass timed out");
            }
        }

        // An empty result after a timed-out BM25 pass is NOT a proven "no matches" —
        // returning it would read as "the filings say nothing about this". Before surfacing
        // the timeout, run the widest keyword pass the caller opted into once more on the
        // degraded budget: every pass above warmed this query's index pages, and the misses
        // left are bursts of parallel searches on a loaded host, where the caller's own retry
        // moments later answers. A completed pass proves its answer, empty included; a second
        // timeout surfaces the first. Declared below the fallback block on purpose: it reads
        // bm25Timeout at call time, and every other mutation of it happens above this line.
        async Task<ChunkSearchOutcome> ThrowIfEmptyAfterTimeout(List<Chunk> results)
        {
            if (results.Count == 0 && bm25Timeout != null)
            {
                try
                {
                    var warm = await SearchKeywords(
                        query,
                        conjunctive: !disjunctiveFallback,
                        commandTimeoutSeconds: DegradedPassTimeoutSeconds
                    );
                    results = await Select(warm.DistinctBy(chunk => chunk.Id).ToList());
                    bm25Timeout = null;
                    _logger.LogWarning("BM25 passes timed out; answered from a warm retry");
                }
                catch (ChunkSearchTimeoutException exception)
                {
                    if (evidence != null)
                        results = await Select(
                            exception.PartialResults.DistinctBy(chunk => chunk.Id).ToList()
                        );
                    _logger.LogWarning(exception, "Warm BM25 retry timed out");
                }
            }
            if (results.Count == 0 && bm25Timeout != null)
                ExceptionDispatchInfo.Capture(bm25Timeout).Throw();
            return new ChunkSearchOutcome(results, Incomplete: bm25Timeout != null);
        }

        // The scoped fallback already returned proven full-text matches from a bounded ticker or
        // document slice. Return them immediately instead of spending another statement budget on
        // the index or semantic arms that just failed under the same load.
        if (scopedFallbackAnswered)
        {
            if (evidence != null)
                evidence.FullText = true;
            return new ChunkSearchOutcome(await Select(bm25), Incomplete: false);
        }

        // With only the pool re-rank available, an empty BM25 pool leaves the semantic arm
        // nothing to work on; with the corpus arm safe (Table mode, any document scope, or
        // Auto + ticker scope) the vector ranking can carry the result alone.
        if (!semanticActive || (bm25.Count == 0 && !corpusArmSafe))
            return await ThrowIfEmptyAfterTimeout(await Select(bm25));

        // The corpus-wide vector arm scopes by a single document type; with several
        // requested it runs unscoped and the type filter is enforced post-fusion below.
        var vectorIds = await RankSemantically(
            fund,
            queryVector,
            bm25,
            corpusArmSafe,
            ticker,
            documentId,
            documentTypes is { Count: 1 } ? documentTypes.First() : null,
            startDate,
            endDate,
            cancellationToken,
            evidence
        );
        if (vectorIds.Count == 0)
            return await ThrowIfEmptyAfterTimeout(await Select(bm25));

        var bm25Ids = bm25.Select(chunk => chunk.Id).ToList();
        // Fuse the full pool (not just maxResults): the pool controls below discard
        // hits, so the fused list must stay deep enough to refill the result count.
        var fusedIds = RrfFusion.Fuse([bm25Ids, vectorIds], _options.RrfK, out var scores);

        var fused = await MaterializeInOrder(fusedIds, bm25, cancellationToken);
        // The vectors named a passage that was replaced before it was read, and the keyword passes ran
        // before its document had the new ones. After a timeout nothing is searched again: the answer
        // already says that it is incomplete, and the search keeps its bound under load.
        if (
            fused.Count < fusedIds.Count
            && bm25Timeout == null
            && rereads < ChunkRankedScope.MaximumRereads
        )
            return await SearchScope(
                fund,
                evidence,
                query,
                queryVector,
                maxResults,
                ticker,
                excludeTickers,
                documentId,
                documentTypes,
                maxResultsPerCompany,
                startDate,
                endDate,
                disjunctiveFallback,
                match,
                cancellationToken,
                rereads + 1
            );
        return await ThrowIfEmptyAfterTimeout(await Select(fused, scores));
    }

    // A phrase search is a filter: one BM25 pass over the exact phrase, ranked by relevance. The
    // recall aids of a ranked search (any-word top-up, shortened query, vector fusion, full-text
    // fallback) would admit excerpts without the phrase, so none run; a timeout reaches the caller.
    private async Task<List<Chunk>> SearchPhrase(
        FundPassageScope fund,
        string phrase,
        int maxResults,
        string ticker,
        IReadOnlyCollection<string> excludeTickers,
        Guid? documentId,
        IReadOnlyCollection<DocumentType> documentTypes,
        int maxResultsPerCompany,
        DateOnly? startDate,
        DateOnly? endDate,
        CancellationToken cancellationToken
    )
    {
        var limit =
            maxResultsPerCompany > 0
                ? Math.Max(maxResults, maxResults * PerCompanyOverFetchFactor)
                : maxResults;
        if (IsMarketWide(ticker, documentId))
            limit = Math.Max(limit, MarketWidePool(maxResults));
        var chunks =
            fund == null
                ? await _chunkRepository.PhraseSearch(
                    phrase,
                    limit,
                    ticker,
                    excludeTickers,
                    documentId,
                    documentTypes,
                    startDate,
                    endDate,
                    cancellationToken: cancellationToken
                )
                : await _chunkRepository.PhraseSearch(
                    fund,
                    phrase,
                    limit,
                    ticker,
                    excludeTickers,
                    documentId,
                    documentTypes,
                    startDate,
                    endDate,
                    cancellationToken: cancellationToken
                );
        var pool = await PreparePool(
            chunks.DistinctBy(chunk => chunk.Id),
            fund == null && IsMarketWide(ticker, documentId),
            excludeTickers,
            documentTypes,
            null,
            cancellationToken
        );
        return ApplyPoolControls(pool.Chunks, maxResultsPerCompany, pool.Standing)
            .Take(maxResults)
            .ToList();
    }

    private sealed record SearchPool(
        List<Chunk> Chunks,
        IReadOnlyDictionary<Guid, StandingReport> Standing
    );

    // The vector arm can add excluded tickers and unrequested forms. Only eligible hits
    // may decide which document supplies the passages of a European report.
    private async Task<SearchPool> PreparePool(
        IEnumerable<Chunk> chunks,
        bool marketWide,
        IReadOnlyCollection<string> excludeTickers,
        IReadOnlyCollection<DocumentType> documentTypes,
        IReadOnlyDictionary<Guid, double> scores,
        CancellationToken cancellationToken
    )
    {
        if (excludeTickers is { Count: > 0 })
        {
            var excluded = new HashSet<string>(excludeTickers, StringComparer.OrdinalIgnoreCase);
            chunks = chunks.Where(chunk =>
                chunk.Ticker == null || !excluded.Contains(chunk.Ticker)
            );
        }

        if (documentTypes is { Count: > 1 })
            chunks = chunks.Where(chunk => documentTypes.Contains(chunk.DocumentType));

        var ranked = chunks as List<Chunk> ?? chunks.ToList();
        if (!marketWide)
            return new SearchPool(ranked, null);
        var ids = ranked
            .Where(chunk => chunk.DocumentType?.IsEsef() == true)
            .Select(chunk => chunk.DocumentId)
            .Distinct()
            .ToList();
        if (ids.Count == 0)
            return new SearchPool(ranked, null);

        var standing = await _chunkRepository.GetStandingReports(ids, cancellationToken);
        if (standing is not { Count: > 0 })
            return new SearchPool(ranked, null);

        Guid Group(Chunk hit) =>
            standing.TryGetValue(hit.DocumentId, out var report)
                ? report.DocumentId
                : hit.DocumentId;

        // The first eligible hit wins for the whole report. Prefer the main document
        // only for that very passage or a score tie, never for a weaker different hit.
        var winners = new Dictionary<Guid, Chunk>();
        foreach (var hit in ranked.Where(hit => hit.DocumentType?.IsEsef() == true))
        {
            var group = Group(hit);
            if (winners.TryAdd(group, hit) || hit.DocumentId != group)
                continue;
            var best = winners[group];
            var samePassage =
                !string.IsNullOrEmpty(best.Content)
                && best.StartLineNumber == hit.StartLineNumber
                && best.Content == hit.Content;
            if (samePassage || (scores != null && RrfFusion.Ties(scores[best.Id], scores[hit.Id])))
                winners[group] = hit;
        }

        // Filtering in place in the ranking keeps each source's own IDs, date and
        // lines. A selected passage never inherits a discarded copy's position.
        return new SearchPool(
            ranked
                .Where(hit =>
                    hit.DocumentType?.IsEsef() != true
                    || winners[Group(hit)].DocumentId == hit.DocumentId
                )
                .ToList(),
            standing
        );
    }

    // Consume once: the passage filter and company cap both keep state.
    private static IEnumerable<Chunk> ApplyPoolControls(
        IEnumerable<Chunk> chunks,
        int maxResultsPerCompany,
        IReadOnlyDictionary<Guid, StandingReport> standing = null
    )
    {
        // A combined filing is stored once per co-registrant, so a market-wide search met the
        // same passage once per company and one filing filled the result set; the best-ranked
        // copy stands for the rest. A copy the cap turns away leaves the passage unseen, so
        // another registrant's copy can still stand for it.
        var passages = new HashSet<Passage>();
        var perTicker = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        return chunks.Where(chunk =>
        {
            var passage = PassageOf(chunk, standing);
            if (passages.Contains(passage))
                return false;
            if (maxResultsPerCompany > 0 && chunk.Ticker != null)
            {
                var count = perTicker.GetValueOrDefault(chunk.Ticker);
                if (count >= maxResultsPerCompany)
                    return false;
                perTicker[chunk.Ticker] = count + 1;
            }
            passages.Add(passage);
            return true;
        });
    }

    // What makes two chunks the same passage of one filing: its date, form, start line and text. A
    // European report has several copies under different dates, so the date of the copy that stands
    // for them takes their place. A chunk without text is only ever itself.
    private readonly record struct Passage(
        Guid ChunkId,
        DateTime ReportingDate,
        DocumentType DocumentType,
        int StartLineNumber,
        string Content
    );

    private static Passage PassageOf(
        Chunk chunk,
        IReadOnlyDictionary<Guid, StandingReport> standing = null
    ) =>
        string.IsNullOrEmpty(chunk.Content)
            ? new Passage(chunk.Id, default, null, 0, null)
            : new Passage(
                Guid.Empty,
                standing != null && standing.TryGetValue(chunk.DocumentId, out var main)
                    ? main.FilingDay
                    : chunk.ReportingDate,
                chunk.DocumentType,
                chunk.StartLineNumber,
                chunk.Content
            );

    // Neither a company nor a document bounds the search, so co-registrant copies can meet in it.
    private static bool IsMarketWide(string ticker, Guid? documentId) =>
        string.IsNullOrWhiteSpace(ticker) && !documentId.HasValue;

    // Each passage of a combined filing takes one row per co-registrant, so a market-wide pool
    // is as deep as the semantic arm's: a pool sized to the request would hold little but copies.
    private int MarketWidePool(int maxResults) =>
        Math.Max(maxResults * PerCompanyOverFetchFactor, _options.CandidatePoolSize);

    // Produces a semantic ranking of chunk ids, swallowing any embedding-server failure into an
    // empty list so retrieval degrades to BM25 rather than erroring. The corpus arm wins over
    // the pool re-rank whenever it is safe (Table mode, a document scope, or Auto + ticker
    // scope) — it can surface chunks BM25 never retrieved, which the pool re-rank by
    // construction cannot. A FAILED or empty corpus arm falls back to the pool re-rank over
    // whatever BM25 found before giving up: the pool path is a by-id lookup that still works in
    // exactly the cases that kill the corpus arm (a slow distance sort, a missing index), so an
    // outlier scope must never end up WORSE ranked than it was under plain Pool mode.
    private async Task<List<Guid>> RankSemantically(
        FundPassageScope fund,
        QueryVector queryVector,
        IReadOnlyList<Chunk> bm25Pool,
        bool corpusArmSafe,
        string ticker,
        Guid? documentId,
        DocumentType documentType,
        DateOnly? startDate,
        DateOnly? endDate,
        CancellationToken cancellationToken,
        FundSearchEvidence evidence = null
    )
    {
        // Bound the whole semantic arm: the global search aggregator abandons a slow provider but
        // doesn't cancel it, and the embedding server is shared with the backfill — so cap the
        // wall-clock here, linked to the caller's token, and degrade to BM25 if it elapses.
        using var semanticCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        semanticCts.CancelAfter(TimeSpan.FromSeconds(_options.SemanticTimeoutSeconds));

        if (corpusArmSafe)
        {
            try
            {
                var corpus = await RankCorpus(
                    fund,
                    queryVector,
                    ticker,
                    documentId,
                    documentType,
                    startDate,
                    endDate,
                    semanticCts.Token
                );
                if (corpus.Count > 0)
                {
                    evidence?.Corpus.UnionWith(corpus);
                    return corpus;
                }
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    exception,
                    "Corpus vector arm failed or timed out; falling back to the pool re-rank"
                );
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (semanticCts.IsCancellationRequested)
            return [];

        try
        {
            return await RankPool(queryVector, bm25Pool, semanticCts.Token);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Covers an embedding-server failure AND the SemanticTimeoutSeconds budget elapsing
            // (OperationCanceledException) — both degrade to the BM25 ranking we already have.
            _logger.LogWarning(
                exception,
                "Semantic ranking failed or timed out; falling back to BM25-only results"
            );
            return [];
        }
    }

    // Re-ranks the BM25 pool by cosine similarity to the query using the chunks' STORED vectors —
    // the ones the backfill writes — so the only live embedding call is the query itself. (An
    // earlier version re-embedded every candidate on the fly; that needed ~N requests per query
    // and was unusable against a single-slot embedding server.) Candidates without a stored vector
    // yet simply don't get a semantic score and keep their BM25 rank through the fusion, so this
    // scales gracefully with backfill coverage and needs no ANN index — vectors are fetched by
    // chunk id through the unique (ChunkId, Model) index.
    private async Task<List<Guid>> RankPool(
        QueryVector queryVector,
        IReadOnlyList<Chunk> candidates,
        CancellationToken cancellationToken
    )
    {
        var pool =
            candidates.Count > _options.CandidatePoolSize
                ? candidates.Take(_options.CandidatePoolSize).ToList()
                : candidates;
        if (pool.Count == 0)
            return [];

        var vector = await queryVector.Get(cancellationToken);
        if (vector == null)
            return [];

        var storedVectors = await _embeddingRepository
            .GetByChunks(pool)
            .Where(embedding => embedding.Model == _model)
            .Select(embedding => new { embedding.ChunkId, embedding.Vector })
            .ToListAsync(cancellationToken);

        var scored = new List<(Guid Id, double Similarity)>();
        foreach (var stored in storedVectors)
            scored.Add((stored.ChunkId, CosineSimilarity(vector, stored.Vector.ToArray())));

        return scored
            .OrderByDescending(entry => entry.Similarity)
            .Select(entry => entry.Id)
            .ToList();
    }

    // Corpus-wide nearest neighbours from the populated pgvector table, scoped to the same filters
    // BM25 applies. Surfaces relevant chunks BM25 never retrieved.
    private async Task<List<Guid>> RankCorpus(
        FundPassageScope fund,
        QueryVector queryVector,
        string ticker,
        Guid? documentId,
        DocumentType documentType,
        DateOnly? startDate,
        DateOnly? endDate,
        CancellationToken cancellationToken
    )
    {
        var vector = await queryVector.Get(cancellationToken);
        if (vector == null)
            return [];

        return fund == null
            ? await _embeddingRepository.SearchSimilarChunks(
                vector,
                _model,
                _options.CandidatePoolSize,
                ticker,
                documentId,
                documentType,
                ToUtc(startDate),
                ToUtc(endDate),
                cancellationToken
            )
            : await _embeddingRepository.SearchSimilarChunks(
                fund,
                vector,
                _model,
                _options.CandidatePoolSize,
                ticker,
                documentId,
                documentType,
                ToUtc(startDate),
                ToUtc(endDate),
                cancellationToken
            );
    }

    // Resolves fused ids back to Chunk entities in fused order. BM25 chunks are already loaded; the
    // corpus arm can contribute ids outside the BM25 pool, so those are fetched in one query.
    private async Task<List<Chunk>> MaterializeInOrder(
        List<Guid> orderedIds,
        IReadOnlyList<Chunk> bm25Pool,
        CancellationToken cancellationToken
    )
    {
        var byId = bm25Pool.ToDictionary(chunk => chunk.Id);

        var missing = orderedIds.Where(id => !byId.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            var fetched = await _chunkRepository
                .GetAll()
                .Where(chunk => missing.Contains(chunk.Id))
                .ToListAsync(cancellationToken);
            foreach (var chunk in fetched)
                byId[chunk.Id] = chunk;
        }

        return orderedIds.Where(id => byId.ContainsKey(id)).Select(id => byId[id]).ToList();
    }

    private static DateTime? ToUtc(DateOnly? date)
    {
        if (!date.HasValue)
            return null;

        return DateTime.SpecifyKind(date.Value.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);
    }

    private static double CosineSimilarity(float[] a, float[] b)
    {
        double dot = 0,
            normA = 0,
            normB = 0;
        var length = Math.Min(a.Length, b.Length);
        for (var i = 0; i < length; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }

        if (normA == 0 || normB == 0)
            return 0;

        return dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
    }
}
