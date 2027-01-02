using System.Globalization;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.Core.AutoWiring;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.BusinessLogic.Search;

[Service(ServiceLifetime.Scoped, typeof(IRagManager))]
public class RagManager : IRagManager
{
    private readonly HybridChunkSearcher _hybridChunkSearcher;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly ILogger<RagManager> _logger;
    private readonly IDocumentExcerptLinkBuilder _excerptLinkBuilder;
    private readonly DocumentRepository _documentRepository;
    private readonly IFileManager _fileManager;
    private readonly FundPassages _fundPassages;
    private readonly IDocumentMetadataAnnotator _metadataAnnotator;

    // Each text is one read of the content store, one after the other, so a very wide search stops
    // looking up table openings and says so.
    private const int MaxDocumentTextsPerAnswer = 25;

    // The link builder and metadata annotator are OPTIONAL dependencies by design: the framework
    // registers no implementation, and the DI container falls back to the default (null) when a
    // deployment has not registered a public document viewer or extra document metadata. Without the
    // document repository and file manager, excerpts that start inside a table carry no opening rows,
    // and without the fund passages none names its fund.
    public RagManager(
        HybridChunkSearcher hybridChunkSearcher,
        EquityIssuerRepository commonStockRepository,
        ILogger<RagManager> logger,
        IDocumentExcerptLinkBuilder excerptLinkBuilder = null,
        DocumentRepository documentRepository = null,
        IFileManager fileManager = null,
        FundPassages fundPassages = null,
        IDocumentMetadataAnnotator metadataAnnotator = null
    )
    {
        _hybridChunkSearcher = hybridChunkSearcher;
        _commonStockRepository = commonStockRepository;
        _logger = logger;
        _excerptLinkBuilder = excerptLinkBuilder;
        _documentRepository = documentRepository;
        _fileManager = fileManager;
        _fundPassages = fundPassages;
        _metadataAnnotator = metadataAnnotator;
    }

    public async Task<List<Chunk>> SearchRelevantChunks(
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
    ) =>
        (
            await SearchRelevantChunksDetailed(
                query,
                maxResults,
                documentTypes,
                startDate,
                endDate,
                excludeTickers,
                maxResultsPerCompany,
                broadenSparseResults,
                match,
                cancellationToken
            )
        ).Chunks;

    public async Task<ChunkSearchOutcome> SearchRelevantChunksDetailed(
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
    )
    {
        var outcome = await _hybridChunkSearcher.SearchDetailed(
            query,
            maxResults,
            excludeTickers: excludeTickers,
            documentTypes: documentTypes,
            maxResultsPerCompany: maxResultsPerCompany,
            startDate: startDate,
            endDate: endDate,
            disjunctiveFallback: broadenSparseResults,
            match: match,
            cancellationToken: cancellationToken
        );

        _logger.LogInformation("Found {Count} relevant chunks for query", outcome.Chunks.Count);
        return outcome;
    }

    public async Task<List<Chunk>> SearchRelevantChunksByCompany(
        string query,
        string ticker,
        int maxResults = 5,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        bool broadenSparseResults = false,
        SearchMatch match = SearchMatch.Ranked,
        CancellationToken cancellationToken = default
    ) =>
        (
            await SearchRelevantChunksByCompanyDetailed(
                query,
                ticker,
                maxResults,
                documentTypes,
                startDate,
                endDate,
                broadenSparseResults,
                match,
                cancellationToken
            )
        ).Chunks;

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
    ) =>
        SearchRelevantChunksByFundDetailed(
            query,
            ticker,
            fundSeriesId: null,
            maxResults,
            documentTypes,
            startDate,
            endDate,
            broadenSparseResults,
            match,
            cancellationToken
        );

    public async Task<ChunkSearchOutcome> SearchRelevantChunksByFundDetailed(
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
    )
    {
        ticker = await ResolvePrimaryTicker(ticker, cancellationToken);
        var outcome = await _hybridChunkSearcher.SearchDetailed(
            query,
            maxResults,
            ticker,
            documentTypes: documentTypes,
            startDate: startDate,
            endDate: endDate,
            disjunctiveFallback: broadenSparseResults,
            match: match,
            fundSeriesId: fundSeriesId,
            cancellationToken: cancellationToken
        );

        _logger.LogInformation(
            "Found {Count} relevant chunks for company {Ticker}",
            outcome.Chunks.Count,
            ticker
        );
        return outcome;
    }

    public async Task<List<CompanySearchResult>> SearchRelevantChunksByCompaniesDetailed(
        string query,
        IReadOnlyList<CompanySearchTarget> targets,
        int maxResultsPerCompany,
        IReadOnlyCollection<DocumentType> documentTypes = null,
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        bool broadenSparseResults = false,
        SearchMatch match = SearchMatch.Ranked,
        CancellationToken cancellationToken = default
    )
    {
        if (targets == null || targets.Count == 0)
            return [];

        var resolved = new List<CompanySearchTarget>(targets.Count);
        foreach (var target in targets)
        {
            var ticker = await ResolvePrimaryTicker(target.Ticker, cancellationToken);
            resolved.Add(target with { Ticker = ticker });
        }

        var results = await _hybridChunkSearcher.SearchByCompaniesDetailed(
            query,
            resolved,
            maxResultsPerCompany,
            documentTypes,
            startDate,
            endDate,
            broadenSparseResults,
            match,
            cancellationToken
        );

        _logger.LogInformation(
            "Found {Count} relevant chunks across {Companies} companies",
            results.Sum(result => result.Chunks.Count),
            results.Count
        );
        return results;
    }

    public async Task<List<Chunk>> SearchRelevantChunksByDocument(
        string query,
        Guid documentId,
        int maxResults = 5,
        bool broadenSparseResults = false,
        CancellationToken cancellationToken = default
    ) =>
        (
            await SearchRelevantChunksByDocumentDetailed(
                query,
                documentId,
                maxResults,
                broadenSparseResults,
                cancellationToken
            )
        ).Chunks;

    public async Task<ChunkSearchOutcome> SearchRelevantChunksByDocumentDetailed(
        string query,
        Guid documentId,
        int maxResults = 5,
        bool broadenSparseResults = false,
        CancellationToken cancellationToken = default
    )
    {
        var outcome = await _hybridChunkSearcher.SearchDetailed(
            query,
            maxResults,
            documentId: documentId,
            disjunctiveFallback: broadenSparseResults,
            cancellationToken: cancellationToken
        );

        _logger.LogInformation(
            "Found {Count} relevant chunks for document {DocumentId}",
            outcome.Chunks.Count,
            documentId
        );
        return outcome;
    }

    public async Task<List<Chunk>> SearchRelevantChunksByDocumentType(
        string query,
        DocumentType documentType,
        int maxResults = 5,
        CancellationToken cancellationToken = default
    )
    {
        return await SearchRelevantChunks(
            query,
            maxResults,
            [documentType],
            cancellationToken: cancellationToken
        );
    }

    public Task<string> BuildContext(
        List<Chunk> chunks,
        bool includeDocumentIds = false,
        int maxExcerptChars = 0,
        bool includeExcerptLinks = false,
        string query = null,
        CancellationToken cancellationToken = default
    ) =>
        BuildContext(
            chunks,
            includeDocumentIds,
            maxExcerptChars,
            includeExcerptLinks,
            query,
            precomputedAnnotations: null,
            cancellationToken
        );

    public async Task<string> BuildContext(
        List<Chunk> chunks,
        bool includeDocumentIds,
        int maxExcerptChars,
        bool includeExcerptLinks,
        string query,
        IReadOnlyDictionary<Guid, string> precomputedAnnotations,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!chunks.Any())
        {
            return "No relevant financial documents found.";
        }

        var context = new StringBuilder();
        context.AppendLine("Relevant financial document excerpts:");
        context.AppendLine();

        // Grouping keys on the document ID: two distinct filings of the same type filed the
        // same day (e.g. two 8-Ks) must render as two documents, especially when the header
        // carries the ID the caller will drill into.
        var groupedChunks = chunks
            .GroupBy(c => new
            {
                c.Document.Id,
                Ticker = EquityListingSymbol.Display(c.Document.Issuer),
                c.Document.DocumentType,
                c.Document.ReportingDate,
            })
            .ToList();

        var annotations = !includeDocumentIds
            ? null
            : precomputedAnnotations
                ?? await AnnotateDocuments(
                    groupedChunks.Select(group => group.First().Document).ToList(),
                    cancellationToken
                );
        var funds =
            _fundPassages == null ? null : await _fundPassages.NameFunds(chunks, cancellationToken);
        var canReadTexts = _documentRepository != null && _fileManager != null;
        var textsRead = 0;
        foreach (var group in groupedChunks)
        {
            TableOpeningNotes tableNotes = null;
            var textAsked = false;
            var firstChunk = group.First();
            // A filer that has not listed yet has no ticker; its heading is the name alone.
            context.AppendLine(
                string.IsNullOrEmpty(group.Key.Ticker)
                    ? $"## {firstChunk.Document.Issuer.Name}"
                    : $"## {firstChunk.Document.Issuer.Name} ({group.Key.Ticker})"
            );
            var filedOn = group.Key.ReportingDate.ToString(
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture
            );
            context.AppendLine(
                includeDocumentIds
                    ? $"**Document:** {group.Key.DocumentType} filed on {filedOn} (ID: {group.Key.Id})"
                    : $"**Document:** {group.Key.DocumentType} filed on {filedOn}"
            );
            if (
                annotations != null
                && annotations.TryGetValue(group.Key.Id, out var annotation)
                && !string.IsNullOrWhiteSpace(annotation)
            )
            {
                context.AppendLine(annotation.Trim());
            }
            context.AppendLine();

            foreach (var chunk in group.OrderBy(c => c.StartPosition))
            {
                var excerpt = PassageExcerpt.Around(chunk.Content, query, maxExcerptChars);
                var content = RenderExcerptContent(excerpt);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    var known = funds?.GetValueOrDefault(chunk.Id);
                    var fund = known == null ? string.Empty : $" — {known.Label}";
                    context.AppendLine(
                        chunk.StartLineNumber > 0
                            ? $"**Excerpt {chunk.Index + 1} (line ~{(chunk.StartLineNumber + excerpt.LinesAbove).ToString("N0", CultureInfo.InvariantCulture)}){fund}:**"
                            : $"**Excerpt {chunk.Index + 1}{fund}:**"
                    );
                    if (canReadTexts && MayStartInTable(excerpt.Text))
                    {
                        if (!textAsked && textsRead < MaxDocumentTextsPerAnswer)
                        {
                            textAsked = true;
                            textsRead++;
                            tableNotes = await ReadTableNotes(group.Key.Id, cancellationToken);
                        }
                        context.Append(
                            textAsked
                                ? tableNotes?.Above(chunk, excerpt, known?.OtherParts)
                                : OpeningNotLookedUp
                        );
                    }
                    context.AppendLine(content);
                    var link = BuildExcerptLink(chunk, includeExcerptLinks);
                    if (link != null)
                    {
                        context.AppendLine($"Link: {link}");
                    }
                    context.AppendLine();
                }
            }

            context.AppendLine("---");
            context.AppendLine();
        }

        return context.ToString();
    }

    // The link anchors on the chunk's line span in the normalized text — the same
    // (StartLineNumber, StartLineNumber + newline count) convention the excerpt header
    // and ReadDocumentLines use — plus the chunk's raw text for viewers that refine the
    // approximate line anchor by matching the passage itself.
    private string BuildExcerptLink(Chunk chunk, bool includeExcerptLinks)
    {
        if (!includeExcerptLinks || _excerptLinkBuilder == null || chunk.StartLineNumber <= 0)
        {
            return null;
        }

        var fromLine = chunk.StartLineNumber;
        var toLine = fromLine + (chunk.Content ?? string.Empty).Count(c => c == '\n');
        return _excerptLinkBuilder.BuildExcerptUrl(chunk.Document, fromLine, toLine, chunk.Content);
    }

    private static readonly string OpeningNotLookedUp =
        "_May start inside a table; its opening rows were not looked up, so read the lines above with ReadDocumentLines._"
        + Environment.NewLine;

    // Every row holds a pipe, so prose never costs a read of the document.
    private static bool MayStartInTable(string excerpt)
    {
        var lineEnd = excerpt.IndexOf('\n');
        return (lineEnd < 0 ? excerpt : excerpt[..lineEnd]).Contains('|');
    }

    // The excerpts answer the search without the opening rows, so a text that cannot be read costs
    // only the notes.
    private async Task<TableOpeningNotes> ReadTableNotes(
        Guid documentId,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var document = await _documentRepository.GetVisibleWithContent(
                documentId,
                cancellationToken
            );
            if (document?.Content == null)
                return null;
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = await _fileManager.GetContent(document.Content);
            return bytes == null
                ? null
                : new TableOpeningNotes(Encoding.UTF8.GetString(bytes).Split('\n'));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Reading the text of document {DocumentId} for its table headers failed",
                documentId
            );
            return null;
        }
    }

    // Says each cut happened — a silently shortened excerpt would read as the chunk's full text.
    private static string RenderExcerptContent(PassageExcerpt excerpt)
    {
        var content = excerpt.CutAbove ? $"[…] {excerpt.Text}" : excerpt.Text;
        if (excerpt.CutBelow)
        {
            return $"{content} […truncated — {FullTextAdvice}]";
        }

        return excerpt.CutAbove ? $"{content} [start truncated — {FullTextAdvice}]" : content;
    }

    private const string FullTextAdvice =
        "raise maxExcerptChars or use ReadDocumentLines for the full text";

    // Extra host metadata is additive, so a failed lookup degrades to the plain excerpts.
    private async Task<IReadOnlyDictionary<Guid, string>> AnnotateDocuments(
        IReadOnlyList<Document> documents,
        CancellationToken cancellationToken
    )
    {
        if (_metadataAnnotator == null || documents.Count == 0)
            return null;
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await _metadataAnnotator.Annotate(documents, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Annotating {Count} document(s) with host metadata failed",
                documents.Count
            );
            return null;
        }
    }

    // A venue symbol already names one listing; the repositories scope it by its issuer's documents.
    private async Task<string> ResolvePrimaryTicker(
        string ticker,
        CancellationToken cancellationToken
    )
    {
        if (EquityListingSymbol.TryParse(ticker, out _, out _))
            return ticker.Trim();
        EquityIssuer stock = await _commonStockRepository.GetUsByTicker(ticker, cancellationToken);
        return EquityListingSymbol.Display(stock) ?? ticker;
    }
}
