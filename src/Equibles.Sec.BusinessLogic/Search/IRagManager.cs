using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;

namespace Equibles.Sec.BusinessLogic.Search;

public interface IRagManager
{
    public Task<List<Chunk>> SearchRelevantChunks(
        string query,
        int maxResults = 5,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        IReadOnlyCollection<string> excludeTickers = null,
        int maxResultsPerCompany = 0,
        bool broadenSparseResults = false,
        SearchMatch match = SearchMatch.Ranked,
        CancellationToken cancellationToken = default
    );
    public Task<List<Chunk>> SearchRelevantChunksByCompany(
        string query,
        string ticker,
        int maxResults = 5,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        bool broadenSparseResults = false,
        SearchMatch match = SearchMatch.Ranked,
        CancellationToken cancellationToken = default
    );
    public Task<List<Chunk>> SearchRelevantChunksByDocumentType(
        string query,
        DocumentType documentType,
        int maxResults = 5,
        CancellationToken cancellationToken = default
    );
    public Task<List<Chunk>> SearchRelevantChunksByDocument(
        string query,
        Guid documentId,
        int maxResults = 5,
        bool broadenSparseResults = false,
        CancellationToken cancellationToken = default
    );

    // The Detailed variants also report whether a keyword pass ran out of budget, so a caller can
    // tell "only N matched" from "the search stopped after finding N".
    public Task<ChunkSearchOutcome> SearchRelevantChunksDetailed(
        string query,
        int maxResults = 5,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        IReadOnlyCollection<string> excludeTickers = null,
        int maxResultsPerCompany = 0,
        bool broadenSparseResults = false,
        SearchMatch match = SearchMatch.Ranked,
        CancellationToken cancellationToken = default
    );
    public Task<ChunkSearchOutcome> SearchRelevantChunksByCompanyDetailed(
        string query,
        string ticker,
        int maxResults = 5,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        bool broadenSparseResults = false,
        SearchMatch match = SearchMatch.Ranked,
        CancellationToken cancellationToken = default
    );

    // The company search for a ticker that is a share class of one fund: its registrant files one report
    // for many funds, so the fund's own parts come first and its siblings' parts are left out.
    public Task<ChunkSearchOutcome> SearchRelevantChunksByFundDetailed(
        string query,
        string ticker,
        string fundSeriesId,
        int maxResults = 5,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        bool broadenSparseResults = false,
        SearchMatch match = SearchMatch.Ranked,
        CancellationToken cancellationToken = default
    );

    // Searches several resolved companies sequentially under one shared query embedding and budget,
    // returning one outcome per target in caller order so every company gets an explicit answer.
    public Task<List<CompanySearchResult>> SearchRelevantChunksByCompaniesDetailed(
        string query,
        IReadOnlyList<CompanySearchTarget> targets,
        int maxResultsPerCompany,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        bool broadenSparseResults = false,
        SearchMatch match = SearchMatch.Ranked,
        CancellationToken cancellationToken = default
    );
    public Task<ChunkSearchOutcome> SearchRelevantChunksByDocumentDetailed(
        string query,
        Guid documentId,
        int maxResults = 5,
        bool broadenSparseResults = false,
        CancellationToken cancellationToken = default
    );

    // query places a length-limited excerpt around the words that matched; without it an excerpt
    // is cut from the start of its passage. An excerpt that starts inside a table is led by the
    // table's opening rows, on top of maxExcerptChars.
    public Task<string> BuildContext(
        List<Chunk> chunks,
        bool includeDocumentIds = false,
        int maxExcerptChars = 0,
        bool includeExcerptLinks = false,
        string query = null,
        CancellationToken cancellationToken = default
    );

    // Same as BuildContext, reusing host document annotations fetched in one batch across several
    // company blocks so multi-company answers do not invoke the annotator once per company.
    public Task<string> BuildContext(
        List<Chunk> chunks,
        bool includeDocumentIds,
        int maxExcerptChars,
        bool includeExcerptLinks,
        string query,
        IReadOnlyDictionary<Guid, string> precomputedAnnotations,
        CancellationToken cancellationToken = default
    );
}
