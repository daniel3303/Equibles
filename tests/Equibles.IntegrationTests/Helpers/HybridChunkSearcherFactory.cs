using Equibles.Data;
using Equibles.Sec.BusinessLogic.Embeddings;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Equibles.IntegrationTests.Helpers;

/// <summary>
/// Builds a <see cref="HybridChunkSearcher"/> wired for tests that assert the real ParadeDB BM25
/// ranking without an embedding server. The semantic arm is disabled, so the searcher degrades to
/// exactly the keyword-only path those tests were written against. Without a word list, searches
/// inside one document ask the index too.
/// </summary>
public static class HybridChunkSearcherFactory
{
    public static HybridChunkSearcher Bm25Only(
        EquiblesFinancialDbContext dbContext,
        PassageWordCounts wordCounts = null,
        FundPassages fundPassages = null,
        ChunkRepository chunks = null
    )
    {
        return new HybridChunkSearcher(
            chunks ?? new ChunkRepository(dbContext),
            new EmbeddingRepository(dbContext),
            embeddingClient: null,
            Options.Create(new HybridSearchOptions { Enabled = false }),
            Options.Create(new EmbeddingConfig()),
            NullLogger<HybridChunkSearcher>.Instance,
            wordCounts == null ? null : new Lazy<PassageWordCounts>(wordCounts),
            fundPassages
        );
    }
}
