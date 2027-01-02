using System.ComponentModel;
using System.Text;
using Equibles.CommonStocks.Data.Helpers;
using Equibles.CommonStocks.Data.Models;
using Equibles.CommonStocks.Repositories;
using Equibles.CommonStocks.Repositories.Extensions;
using Equibles.Core.Contracts;
using Equibles.Core.Extensions;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Errors.Data.Models;
using Equibles.Mcp;
using Equibles.Mcp.Contracts;
using Equibles.Mcp.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.BusinessLogic.Search.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Mcp.Contracts;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Sec.Mcp.Tools;

[McpServerToolType]
public class RagSearchTools
{
    private const int MaxExcludedTickers = 25;
    private const int MaxIncludedTickers = 10;

    // Attribute descriptions are compile-time constants, so they cannot enumerate types
    // registered at host startup (DocumentType.Register). They name the built-in filing
    // values plus the most useful registered example, and the strict rejection below
    // returns the FULL runtime list on any unrecognized value, so a caller self-corrects
    // in one round-trip. Deliberately: only unconditionally-parseable values are single-
    // quoted — RagSearchToolsParseDocumentTypeContractTests requires every quoted value
    // to round-trip through ParseDocumentType in THIS build, and EarningsCallTranscript
    // is registered by the commercial host only.
    private const string DocumentTypeDescription =
        "Document type: 'TenK', 'TenQa', 'EightK', 'TwentyF', 'Def14A', 'Defa14A', 'SThree', 'TenderOfferThirdParty', a deployment-registered type such as EarningsCallTranscript, or an SEC form name ('10-K', '20-F/A', 'DEFA14A', 'S-3ASR', 'SC TO-T', 'NT 10-Q'). An unknown value lists every accepted one";

    private const string DocumentTypesDescription =
        "Document types: TenK, TenQ, EightK, TwentyF, SixK, FortyF, Def14A, SOne, a deployment's own such as EarningsCallTranscript, or SEC form names (10-K, DEFA14A, S-3, SC TO-T, NT 10-K). An invalid value returns the full list";

    private const string MaxExcerptCharsDescription =
        "Characters per excerpt (default 0, full excerpt); e.g. 400 for a compact scan. A cut excerpt says so; one that starts inside a table adds its opening rows";

    private readonly IRagManager _ragManager;
    private readonly ISecDocumentService _secDocumentService;
    private readonly EquityIssuerRepository _commonStockRepository;
    private readonly DocumentRepository _documentRepository;
    private readonly IFileManager _fileManager;
    private readonly IDocumentExcerptLinkBuilder _excerptLinkBuilder;
    private readonly IDocumentMetadataAnnotator _metadataAnnotator;
    private readonly IListingFilingSource _listingFilingSource;
    private readonly ILogger<RagSearchTools> _logger;
    private readonly McpToolRunner _runner;

    // Optional: a host that resolves a retired US ticker answers it after this tool's own miss, led by its note.
    private readonly IRetiredTickerSource _retiredTickers;

    // Optional: without the fund directory a fund's ticker searches its registrant's filings as a whole.
    private readonly FundSeriesRepository _fundSeriesRepository;

    // The excerpt link builder, metadata annotator, and listing filing source are optional by design —
    // no framework registration exists, and the container falls back to null on deployments without a
    // public viewer, extra document metadata, or non-US filing registers.
    public RagSearchTools(
        IRagManager ragManager,
        ISecDocumentService secDocumentService,
        EquityIssuerRepository commonStockRepository,
        DocumentRepository documentRepository,
        IFileManager fileManager,
        ErrorManager errorManager,
        ILogger<RagSearchTools> logger,
        IDocumentExcerptLinkBuilder excerptLinkBuilder = null,
        IListingFilingSource listingFilingSource = null,
        IRetiredTickerSource retiredTickers = null,
        FundSeriesRepository fundSeriesRepository = null,
        IDocumentMetadataAnnotator metadataAnnotator = null
    )
    {
        _fundSeriesRepository = fundSeriesRepository;
        _retiredTickers = retiredTickers;
        _ragManager = ragManager;
        _secDocumentService = secDocumentService;
        _commonStockRepository = commonStockRepository;
        _documentRepository = documentRepository;
        _fileManager = fileManager;
        _excerptLinkBuilder = excerptLinkBuilder;
        _metadataAnnotator = metadataAnnotator;
        _listingFilingSource = listingFilingSource;
        _logger = logger;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    [McpServerTool(Name = "SearchDocuments", Title = "Search SEC Filings", ReadOnly = true)]
    [Description(
        "Search SEC filings and earnings-call transcripts with hybrid keyword and semantic retrieval, or with match 'phrase' for only the excerpts containing an exact phrase. Pass ticker for one company, tickers for up to 10 companies together, or omit both to search every company. Returns excerpts with document IDs for SearchDocument or ReadDocumentLines. Use excludeTickers for market-wide discovery; to browse filings newest first without a text query use ListFilings."
    )]
    public Task<string> SearchDocuments(
        [Description(
            "Keywords or a short phrase in filing terms ('Data Center revenue'); when too few excerpts match every word, any word matches. With match 'phrase', the exact phrase"
        )]
            string query,
        [Description(
            "Stock ticker, MIC:TICKER for a non-US listing (XPAR:AIR), or a US listing's ID; omit to search every company (or pass tickers for up to 10). A fund's ticker searches that fund's parts of its trust's reports first"
        )]
            string ticker = null,
        [Description("Excerpts to return (default 5, max 500)")] int maxResults = 5,
        [Description(DocumentTypesDescription)] string[] documentTypes = null,
        [Description("First day, YYYY-MM-DD")] DateTime? startDate = null,
        [Description("Last day, YYYY-MM-DD")] DateTime? endDate = null,
        [Description(
            "Up to 25 tickers to leave out of a market-wide search; not with ticker or tickers"
        )]
            string[] excludeTickers = null,
        [Description(
            "Results per company (default 0: unlimited market-wide, or spread evenly across tickers); a small value such as 2 spreads results across companies"
        )]
            int maxResultsPerCompany = 0,
        [Description(MaxExcerptCharsDescription)] int maxExcerptChars = 0,
        [Description(
            "'ranked' (default): relevance-ranked keyword and semantic search. 'phrase': only excerpts holding the query's words consecutively and in order, ignoring case and punctuation"
        )]
            string match = "ranked",
        [Description(
            "Up to 10 tickers (AAPL, XPAR:AIR, or US listing IDs) to search together instead of ticker; not with ticker or excludeTickers"
        )]
            string[] tickers = null,
        CancellationToken cancellationToken = default
    )
    {
        RetiredTickerMatch retired = null;
        return _runner.Execute(
            async () =>
            {
                // The answer is read first: the read sets retired.
                var answer = await Read();
                return retired.Lead(answer);
            },
            "SearchDocuments",
            tickers is { Length: > 0 }
                ? $"tickers: {string.Join(",", tickers)}, query: {query}"
                : $"ticker: {ticker}, query: {query}",
            lead: ListingIdLead.For(_commonStockRepository, ticker, cancellationToken)
        );

        async Task<string> Read()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dateError = ValidateDateRange(startDate, endDate);
            if (dateError != null)
                return dateError;

            if (!TryParseSearchMatch(match, out var searchMatch))
                return $"Unknown match \"{match}\" — pass 'ranked' (default) or 'phrase'.";

            if (!TryParseDocumentTypes(documentTypes, out var parsedTypes, out var typeError))
                return typeError;

            // Their text is never cut into passages, so an empty search would read as "none exist".
            var unsearchable = parsedTypes?.FirstOrDefault(type => type.DatedByFirstSeen);
            if (unsearchable != null)
                return $"documentTypes '{unsearchable.Value}' is not in filing search. List those reports with ListFilings documentType '{unsearchable.Value}', then read one with ReadDocumentLines or SearchDocument searchMode 'exact'.";

            if (!TryParseTickers(excludeTickers, out var parsedTickers, out var tickerError))
                return tickerError;

            maxResults = McpLimit.Clamp(maxResults);
            if (tickers is { Length: > 0 })
            {
                if (!string.IsNullOrWhiteSpace(ticker))
                    return "ticker and tickers cannot be combined.";
                if (parsedTickers != null)
                    return "tickers and excludeTickers cannot be combined.";

                return await SearchMultipleCompanies(
                    query,
                    tickers,
                    maxResults,
                    parsedTypes,
                    startDate,
                    endDate,
                    maxResultsPerCompany,
                    maxExcerptChars,
                    searchMatch,
                    cancellationToken
                );
            }

            ChunkSearchOutcome outcome;
            string filer = null;
            string filerTicker = null;
            if (!string.IsNullOrWhiteSpace(ticker))
            {
                if (parsedTickers != null)
                    return "ticker and excludeTickers cannot be combined.";

                (var stock, var venue, filer, _, retired, var filerError) = await ResolveFiler(
                    ticker,
                    RetiredTickerRead.FilingSearch,
                    cancellationToken: cancellationToken
                );
                if (filerError != null)
                    return filerError;

                filerTicker = TickerOf(filer, stock);
                var fund =
                    venue == null && retired == null
                        ? await ResolveFund(
                            FundTickerOf(ticker, stock),
                            stock.Id,
                            cancellationToken
                        )
                        : null;
                outcome = await SearchOrTimeoutFault(
                    () =>
                        fund == null
                            ? _ragManager.SearchRelevantChunksByCompanyDetailed(
                                query,
                                filer,
                                maxResults,
                                parsedTypes,
                                ToDateOnly(startDate),
                                ToDateOnly(endDate),
                                broadenSparseResults: true,
                                match: searchMatch,
                                cancellationToken: cancellationToken
                            )
                            : _ragManager.SearchRelevantChunksByFundDetailed(
                                query,
                                filer,
                                fund,
                                maxResults,
                                parsedTypes,
                                ToDateOnly(startDate),
                                ToDateOnly(endDate),
                                broadenSparseResults: true,
                                match: searchMatch,
                                cancellationToken: cancellationToken
                            ),
                    scoped: true,
                    match: searchMatch,
                    query: query
                );
            }
            else
            {
                outcome = await SearchOrTimeoutFault(
                    () =>
                        _ragManager.SearchRelevantChunksDetailed(
                            query,
                            maxResults,
                            parsedTypes,
                            ToDateOnly(startDate),
                            ToDateOnly(endDate),
                            parsedTickers,
                            Math.Max(maxResultsPerCompany, 0),
                            broadenSparseResults: true,
                            match: searchMatch,
                            cancellationToken: cancellationToken
                        ),
                    scoped: false,
                    match: searchMatch,
                    query: query
                );
            }

            if (outcome.Chunks.Count == 0)
            {
                var hasFilters =
                    startDate.HasValue || endDate.HasValue || parsedTypes is { Count: > 0 };
                var scopeNote =
                    filer != null && hasFilters
                        ? await DescribeEmptyFilteredScope(
                            filer,
                            filerTicker,
                            startDate,
                            endDate,
                            parsedTypes,
                            cancellationToken
                        )
                        : null;
                if (scopeNote != null)
                    return scopeNote;
                // A populated corpus that lacks an exact literal phrase is not missing data.
                if (searchMatch != SearchMatch.Phrase)
                {
                    AnswerOutcome.Mark(AnswerOutcome.NoData, ticker);
                    AnswerOutcome.MarkQuery(query);
                }
            }

            var context = await _ragManager.BuildContext(
                outcome.Chunks,
                includeDocumentIds: true,
                maxExcerptChars: maxExcerptChars,
                includeExcerptLinks: true,
                query: query,
                cancellationToken: cancellationToken
            );
            return AppendShortfallNote(
                context,
                outcome.Chunks.Count,
                maxResults,
                outcome.Incomplete,
                outcome.Unread
            );
        }
    }

    [McpServerTool(Name = "SearchDocument", Title = "Search Within One Filing", ReadOnly = true)]
    [Description(
        "Search one SEC filing or earnings-call transcript by document ID. semantic mode (default) suits multi-word concepts, phrases whose words may be separated, or questions, and returns excerpts in document order with approximate line numbers. exact mode matches ONE short literal substring (case-insensitive) within a single line and returns precise lines: no keyword bags, no '|' OR syntax, and tables omit '$'. Get document IDs from SearchDocuments or ListFilings; use ReadDocumentLines for surrounding text."
    )]
    public Task<string> SearchDocument(
        [Description(
            "Keywords or a short phrase; when too few excerpts match every word, any word matches. In 'exact' mode, one literal term of 1-2 words"
        )]
            string query,
        [Description("Document ID from ListFilings or a SearchDocuments result")] Guid documentId,
        [Description("Excerpts to return (default 5)")] int maxResults = 5,
        [Description(MaxExcerptCharsDescription)] int maxExcerptChars = 0,
        [Description(
            "'semantic' (default) for concepts, phrases with words between, or questions; 'exact' for one short literal term on a single line, with precise line numbers"
        )]
            string searchMode = "semantic",
        CancellationToken cancellationToken = default
    )
    {
        return _runner.Execute(
            async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                maxResults = McpLimit.Clamp(maxResults);

                // Exact mode uses the same literal scan as the non-tool test seam, so a
                // caller can flip modes without switching tools. Unknown values get a
                // corrective error, never a silent semantic search the caller would misread
                // as exact-match results.
                var mode = (searchMode ?? "semantic").Trim().ToLowerInvariant();
                if (mode == "exact")
                {
                    var scan = await DocumentKeywordScan.Scan(
                        _documentRepository,
                        _fileManager,
                        documentId,
                        query,
                        maxResults,
                        _excerptLinkBuilder,
                        maxExcerptChars,
                        cancellationToken,
                        _metadataAnnotator,
                        _logger
                    );
                    if (!scan.ReadableNoMatch || !DocumentKeywordScan.WarrantsSemanticRescue(query))
                        return scan.Text;
                    return scan.Text
                        + await SemanticRescue(
                            query,
                            documentId,
                            maxResults,
                            maxExcerptChars,
                            cancellationToken
                        );
                }
                if (mode != "semantic")
                    return $"Unknown searchMode \"{searchMode}\" — pass 'semantic' (default) or 'exact'.";
                var outcome = await SearchOrTimeoutFault(
                    () =>
                        _ragManager.SearchRelevantChunksByDocumentDetailed(
                            query,
                            documentId,
                            maxResults,
                            broadenSparseResults: true,
                            cancellationToken: cancellationToken
                        ),
                    scoped: true,
                    query: query
                );
                var chunks = outcome.Chunks;

                if (chunks.Count == 0)
                {
                    // Zero matches on a bad ID must not read as "this filing says nothing
                    // about the topic" — tell the caller the ID itself is wrong.
                    var document = await _documentRepository
                        .GetVisibleDocuments(includeFirstSeen: true)
                        .FirstOrDefaultAsync(d => d.Id == documentId, cancellationToken);
                    if (document == null)
                    {
                        AnswerOutcome.Mark(AnswerOutcome.UnknownIdentifier, documentId.ToString());
                        return $"Document {documentId} not found — obtain a valid document ID from ListFilings.";
                    }

                    // Its passages are not indexed, so the empty search says nothing about its text.
                    if (document.DocumentType.DatedByFirstSeen)
                        return $"This document ({document.DocumentType} {document.DatedLabel}) is not in the semantic index. Pass searchMode 'exact' with one short literal term, or read it with ReadDocumentLines.";

                    AnswerOutcome.Mark(AnswerOutcome.NoData, documentId.ToString());
                    AnswerOutcome.MarkQuery(query);

                    return $"No matching excerpts found in this document ({document.DocumentType} {document.DatedLabel}). Try searchMode 'exact' for literal-term matches.";
                }

                var context = await _ragManager.BuildContext(
                    chunks,
                    includeDocumentIds: true,
                    maxExcerptChars: maxExcerptChars,
                    includeExcerptLinks: true,
                    query: query,
                    cancellationToken: cancellationToken
                );
                return context
                    + $"_{chunks.Count} excerpt(s) returned (maxResults {maxResults}); excerpts are in document order — pass an excerpt's line number to ReadDocumentLines for surrounding context._"
                    + (outcome.Incomplete ? "\n" + IncompleteNote : "");
            },
            "SearchDocument",
            $"documentId: {documentId}, query: {query}, searchMode: {searchMode}"
        );
    }

    // Related passages for an exact-mode miss on a multi-word or operator query, labelled as semantic
    // suggestions so they never read as exact line matches. Bounded to three excerpts, and any search
    // failure degrades to the plain miss: the exact answer is already complete without them.
    private async Task<string> SemanticRescue(
        string query,
        Guid documentId,
        int maxResults,
        int maxExcerptChars,
        CancellationToken cancellationToken
    )
    {
        ChunkSearchOutcome fallback;
        try
        {
            fallback = await _ragManager.SearchRelevantChunksByDocumentDetailed(
                query,
                documentId,
                Math.Min(maxResults, 3),
                broadenSparseResults: true,
                cancellationToken: cancellationToken
            );
        }
        catch (Exception exception)
            when (exception is not OperationCanceledException
                && !cancellationToken.IsCancellationRequested
            )
        {
            _logger.LogWarning(
                exception,
                "Semantic fallback for an exact-mode miss failed for document {DocumentId}",
                documentId
            );
            return "";
        }
        if (fallback.Chunks.Count == 0)
            return "";

        var context = await _ragManager.BuildContext(
            fallback.Chunks,
            includeDocumentIds: true,
            maxExcerptChars: maxExcerptChars,
            includeExcerptLinks: true,
            query: query,
            cancellationToken: cancellationToken
        );
        return "\n\nRelated passages from semantic search (use searchMode 'semantic' for multi-word or conceptual queries, or ReadDocumentLines for exact wording):\n\n"
            + context;
    }

    // An empty filtered search for one filer is not missing data when the filters excluded every
    // document, or when the matching filings are stored but not yet chunked for search; null leaves
    // the plain empty answer.
    private async Task<string> DescribeEmptyFilteredScope(
        string filer,
        string filerTicker,
        DateTime? startDate,
        DateTime? endDate,
        IReadOnlyCollection<DocumentType> documentTypes,
        CancellationToken cancellationToken
    )
    {
        var scope = await _secDocumentService.CountSearchScope(
            filer,
            startDate,
            endDate,
            documentTypes,
            cancellationToken
        );
        if (scope.Unindexed > 0)
            return $"{McpFormat.WholeNumber(scope.Unindexed)} matching filing(s) for {filerTicker} were recently ingested and are still being indexed for text search — use ListFilings and ReadDocumentLines to read them now, or retry SearchDocuments shortly.";
        if (scope.Matching == 0 && scope.Unfiltered > 0)
            return $"No filings match the given filters for {filerTicker} — {McpFormat.WholeNumber(scope.Unfiltered)} document(s) exist without them. Relax documentTypes/startDate/endDate.";
        return null;
    }

    [McpServerTool(Name = "ListFilings", Title = "List Filings", ReadOnly = true)]
    [Description(
        "List stored SEC filings, transcripts, and, for a listing outside the US (MIC:TICKER), any filing register covered for it, newest first. Omit ticker for a market-wide feed. Stored rows carry company identity, document IDs, types, filing and reporting dates (Reporting For is — when the filing states no period), SEC item numbers, line counts, EDGAR accession numbers and acceptance times (UTC), summaries when available, and page links; pass a stored document ID to SearchDocument or ReadDocumentLines. Register rows outside the US (narrowed by query or regime) carry filing dates, categories, titles and page links without searchable text. Hidden document types stay excluded unless requested."
    )]
    public Task<string> ListFilings(
        [Description(
            "Stock ticker, e.g. AAPL, a US listing's ID, or MIC:TICKER for a non-US listing (XPAR:AIR, XTSE:SHOP), which adds its ESEF reports and any covered filing register; omit for all companies"
        )]
            string ticker = null,
        [Description("Page number (default 1)")] int page = 1,
        [Description("Documents per page (default 10)")] int maxItems = 10,
        [Description("First day, YYYY-MM-DD")] DateTime? startDate = null,
        [Description("Last day, YYYY-MM-DD")] DateTime? endDate = null,
        [Description(DocumentTypeDescription)] string documentType = null,
        [Description("Exact SEC current-report item number, e.g. 2.02, 5.02 or 1.01")]
            string itemNumber = null,
        [Description("Title or category words (up to 6), for filing registers outside the US")]
            string query = null,
        [Description(
            "Filing regime key, when a non-US listing is covered by more than one filing source"
        )]
            string regime = null,
        CancellationToken cancellationToken = default
    )
    {
        RetiredTickerMatch retired = null;
        return _runner.Execute(
            async () =>
            {
                // The answer is read first: the read sets retired.
                var answer = await Read();
                return retired.Lead(answer);
            },
            "ListFilings",
            $"ticker: {ticker}, itemNumber: {itemNumber}, query: {query}, regime: {regime}",
            lead: ListingIdLead.For(_commonStockRepository, ticker, cancellationToken)
        );

        async Task<string> Read()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (page < 1)
                return $"Invalid page {page} — pages are numbered from 1.";

            var dateError = ValidateDateRange(startDate, endDate);
            if (dateError != null)
                return dateError;

            DocumentType parsedType = null;
            if (!string.IsNullOrWhiteSpace(documentType))
            {
                parsedType = ParseDocumentType(documentType);
                if (parsedType == null)
                    return UnknownDocumentType("documentType", documentType);
            }

            var normalizedItemNumber = SecFilingItemNumber.Normalize(itemNumber);
            if (!string.IsNullOrWhiteSpace(itemNumber) && normalizedItemNumber == null)
                return $"Invalid itemNumber '{itemNumber}'. Use an SEC item number such as 2.02, 5.02, or 1.01.";

            var normalizedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
            var normalizedRegime = string.IsNullOrWhiteSpace(regime) ? null : regime.Trim();

            EquityIssuer stock = null;
            EquityListing venue = null;
            string filer = null;
            string recordedLineNotice = null;
            if (!string.IsNullOrWhiteSpace(ticker))
            {
                (stock, venue, filer, recordedLineNotice, retired, var filerError) =
                    await ResolveFiler(
                        ticker,
                        RetiredTickerRead.FilingList,
                        allowRecordedLine: true,
                        cancellationToken: cancellationToken
                    );
                if (filerError != null)
                    return filerError;
            }

            maxItems = McpLimit.Clamp(maxItems);
            var offset = ((long)page - 1) * maxItems;
            if (offset > McpLimit.MaxOffset)
                return $"Page {page} starts beyond the maximum supported offset of {McpFormat.WholeNumber(McpLimit.MaxOffset)} — lower page or narrow the filing filters.";

            // Dated by the day they were first stored, so they are listed apart and never among filings.
            var firstSeen = parsedType?.DatedByFirstSeen == true;
            var bounded = startDate.HasValue || endDate.HasValue;
            if (venue != null && _listingFilingSource != null && !firstSeen)
            {
                if (
                    normalizedQuery != null
                    || normalizedRegime != null
                    || await _listingFilingSource.CoversListing(venue, cancellationToken)
                )
                {
                    var listed = await _listingFilingSource.Read(
                        new ListingFilingQuery(
                            stock,
                            venue,
                            filer,
                            page,
                            maxItems,
                            ToDateOnly(startDate),
                            ToDateOnly(endDate),
                            parsedType,
                            normalizedItemNumber,
                            normalizedQuery,
                            normalizedRegime,
                            recordedLineNotice
                        ),
                        cancellationToken
                    );
                    return parsedType == null
                        ? listed + await FirstSeenNote(filer, cancellationToken)
                        : listed;
                }
            }
            else if (normalizedQuery != null || normalizedRegime != null)
            {
                if (_listingFilingSource != null)
                {
                    var filterError = await _listingFilingSource.ValidateStoredOnlyCall(
                        stock,
                        normalizedQuery,
                        normalizedRegime,
                        cancellationToken
                    );
                    if (filterError != null)
                        return filterError;
                }
                else
                {
                    return normalizedQuery != null
                        ? "query filters filing registers outside the US in deployments that configure a listing filing source; use SearchDocuments to search filing text."
                        : "regime filters filing registers outside the US in deployments that configure a listing filing source; omit regime to read stored documents.";
                }
            }

            int totalCount;
            List<SecDocumentInfo> documents;
            try
            {
                totalCount = await _secDocumentService.CountDocuments(
                    filer,
                    startDate,
                    endDate,
                    parsedType,
                    normalizedItemNumber,
                    includeFirstSeen: firstSeen,
                    cancellationToken: cancellationToken
                );
                documents = await _secDocumentService.GetRecentDocuments(
                    filer,
                    startDate,
                    endDate,
                    maxItems,
                    page,
                    parsedType,
                    normalizedItemNumber,
                    includeFirstSeen: firstSeen,
                    cancellationToken: cancellationToken
                );
            }
            catch (ApplicationException ex)
            {
                return ex.Message;
            }

            if (totalCount == 0)
            {
                // Distinguish "the filters excluded everything" from "nothing is
                // ingested for this company" — the ticker itself is already known good.
                var hasFilters = bounded || parsedType != null || normalizedItemNumber != null;
                if (!hasFilters)
                {
                    AnswerOutcome.Mark(AnswerOutcome.NoData, filer);
                    if (stock == null)
                        return "No filings are stored.";
                    var empty =
                        $"No documents found for ticker {TickerOf(filer, stock)}"
                        + await FirstSeenNote(filer, cancellationToken);
                    if (venue == null && _listingFilingSource != null)
                    {
                        var elsewhere = await _listingFilingSource.ListingsElsewhere(
                            stock,
                            cancellationToken
                        );
                        if (!string.IsNullOrWhiteSpace(elsewhere))
                            return $"{empty}\n\n{elsewhere}";
                    }
                    return empty;
                }

                var scope = stock == null ? "the market-wide corpus" : TickerOf(filer, stock);
                var unfiltered = await _secDocumentService.CountDocuments(
                    filer,
                    cancellationToken: cancellationToken
                );
                return $"No documents match the given filters for {scope} — {McpFormat.WholeNumber(unfiltered)} document(s) exist without them. Relax documentType/itemNumber/startDate/endDate."
                    + (firstSeen && bounded ? $" {PeriodBounds}" : "");
            }

            var totalPages = (totalCount + maxItems - 1) / maxItems;
            if (documents.Count == 0)
                return $"Page {page} is out of range — {McpFormat.WholeNumber(totalCount)} matching document(s) fill only {McpFormat.WholeNumber(totalPages)} page(s) of {maxItems}.";

            // The Summary column appears only when a row on this page has one, so deployments
            // without summaries keep the original table.
            var withSummary = documents.Any(d => !string.IsNullOrWhiteSpace(d.Summary));
            // The Link column follows the same rule: it needs a deployment link builder and
            // a row on this page that has a public page.
            var links = documents.ToDictionary(
                d => d.Id,
                d => _excerptLinkBuilder?.BuildDocumentUrl(d.Id, d.Ticker)
            );
            var withLink = links.Values.Any(url => !string.IsNullOrEmpty(url));
            var result = MarkdownTable.Start(
                stock == null
                    ? $"Market-wide filings — page {page} of {McpFormat.WholeNumber(totalPages)} ({McpFormat.WholeNumber(totalCount)} documents):"
                    : $"Financial documents for {MarkdownTable.EscapeCell(stock.Name)} ({MarkdownTable.EscapeCell(TickerOf(filer, stock))}) — page {page} of {McpFormat.WholeNumber(totalPages)} ({McpFormat.WholeNumber(totalCount)} documents):",
                $"Ticker | Company | ID | Type | {(firstSeen ? "First seen" : "Filed")} | Reporting For | Items | Lines | Accession | Accepted (UTC)"
                    + (withSummary ? " | Summary" : "")
                    + (withLink ? " | Link" : ""),
                "-------|---------|----|------|-------|---------------|-------|-------|-----------|---------------"
                    + (withSummary ? "|--------" : "")
                    + (withLink ? "|-----" : "")
            );

            result.AppendRows(
                documents,
                doc =>
                {
                    var items = string.Join(",", SecFilingItemNumber.ParseStored(doc.Items));
                    var accepted = doc.AcceptedAt is { } at
                        ? McpFormat.Invariant(at, "yyyy-MM-dd HH:mm:ss")
                        : "—";
                    var period = doc.ReportingForDate is { } date
                        ? McpFormat.Invariant(date, "yyyy-MM-dd")
                        : "—";
                    var row =
                        $"{MarkdownTable.EscapeCell(doc.Ticker)} | {MarkdownTable.EscapeCell(doc.CompanyName)} | {doc.Id} | {doc.DocumentType} | {McpFormat.Invariant(doc.ReportingDate, "yyyy-MM-dd")} | {period} | {MarkdownTable.EscapeCell(items, "—")} | {McpFormat.WholeNumber(doc.LineCount)} | {MarkdownTable.EscapeCell(doc.AccessionNumber, "—")} | {accepted}";
                    if (withSummary)
                        row += $" | {MarkdownTable.EscapeCell(doc.Summary, "—")}";
                    if (withLink)
                        row += $" | {MarkdownTable.EscapeCell(links[doc.Id], "—")}";
                    return row;
                }
            );

            return firstSeen
                ? result
                    + "\n_First seen is the day we first stored each file. The company's own site states no publication date, so it is not one. The list runs by the period covered, latest first."
                    + (bounded ? $" {PeriodBounds}" : "")
                    + "_"
                : result + (stock == null ? "" : await FirstSeenNote(filer, cancellationToken));
        }
    }

    private const string PeriodBounds =
        "startDate and endDate were applied to the period covered, not to the first-seen day.";

    // A filer's reports that no list dates among its filings are named once, with how to ask for them.
    private async Task<string> FirstSeenNote(string filer, CancellationToken cancellationToken)
    {
        var count = await _secDocumentService.CountFirstSeen(filer, cancellationToken);
        if (count == 0)
            return "";
        var types = DocumentType
            .GetAll()
            .Where(type => type.DatedByFirstSeen)
            .Select(type => $"'{type.Value}'")
            .Order(StringComparer.Ordinal);
        return $"\n\n_{McpFormat.WholeNumber(count)} report(s) whose source states no publication date are listed apart: pass documentType {string.Join(" or ", types)}._";
    }

    private static DocumentType ParseDocumentType(string documentType)
    {
        if (string.IsNullOrWhiteSpace(documentType))
            return null;

        var name = documentType.Trim();
        var type = DocumentType.FromDisplayName(name) ?? DocumentType.FromValue(name);
        // "Form 4", "Form 10-K": the SEC form name with its spoken prefix.
        const string formPrefix = "Form ";
        if (type == null && name.StartsWith(formPrefix, StringComparison.OrdinalIgnoreCase))
            type = DocumentType.FromDisplayName(name[formPrefix.Length..].Trim());
        return type;
    }

    // An unrecognized entry rejects the call with the full accepted list instead of silently
    // searching unfiltered: a near-miss
    // like '10K' or 'Transcript' would otherwise return results the caller believes are
    // filtered, and the mistake is invisible in the output. The accepted list is built from
    // DocumentType.GetAll() at call time, so types registered at host startup (e.g.
    // 'EarningsCallTranscript') are always listed.
    private static bool TryParseDocumentTypes(
        IReadOnlyCollection<string> documentTypes,
        out IReadOnlyCollection<DocumentType> parsed,
        out string error
    )
    {
        parsed = null;
        error = null;
        if (documentTypes == null || documentTypes.Count == 0)
            return true;

        var result = new List<DocumentType>();
        foreach (var entry in documentTypes)
        {
            var type = ParseDocumentType(entry);
            if (type == null)
            {
                error = UnknownDocumentType("documentTypes", entry);
                return false;
            }
            result.Add(type);
        }

        parsed = result.Count > 0 ? result.Distinct().ToList() : null;
        return true;
    }

    private static string UnknownDocumentType(string parameterName, string value) =>
        McpOutput.InvalidArgument(parameterName, value, AcceptedDocumentTypes());

    // Built at call time from the runtime registry so deployment-registered types are
    // always included. Sorted for a stable, scannable list.
    private static string AcceptedDocumentTypes() =>
        string.Join(
            ", ",
            DocumentType
                .GetAll()
                .OrderBy(t => t.Value, StringComparer.Ordinal)
                .Select(t =>
                    t.DisplayName == t.Value ? $"'{t.Value}'" : $"'{t.Value}' ({t.DisplayName})"
                )
        );

    // A bare ticker is the US filer, as before. MIC:TICKER, or a provider suffix after a US miss, names
    // a listing outside the US, scoped to that issuer's documents under the listing's display symbol. After a
    // plain US miss a host's retired US ticker answers for the company it stood for, before a provider suffix.
    private async Task<(
        EquityIssuer Stock,
        EquityListing Venue,
        string Filer,
        string RecordedLineNotice,
        RetiredTickerMatch Retired,
        string Error
    )> ResolveFiler(
        string ticker,
        RetiredTickerRead retiredRead,
        bool allowRecordedLine = false,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (EquityListingSymbol.TryParse(ticker, out _, out _))
        {
            var (venueStock, venue, venueError) = await _commonStockRepository.ResolveListing(
                ticker
            );
            if (venue != null)
                return (venueStock, venue, EquityListingSymbol.Display(venue), null, null, null);
            if (allowRecordedLine && _listingFilingSource != null)
            {
                var recorded = await _listingFilingSource.ResolveRecordedListing(
                    ticker,
                    cancellationToken
                );
                if (recorded != null)
                    return (
                        recorded.Issuer,
                        recorded.Listing,
                        recorded.Symbol,
                        recorded.RecordedLineNotice,
                        null,
                        null
                    );
            }
            AnswerOutcome.Mark(AnswerOutcome.UnknownIdentifier, ticker);
            return (null, null, null, null, null, venueError);
        }

        // A named listing is read by its company, whoever else has its ticker or files under it, so the ID itself is the
        // scope.
        if (UsListingId.TryParse(ticker, out var listingId))
        {
            var (company, listing) = await _commonStockRepository.ResolveUsListingById(
                listingId,
                cancellationToken
            );
            return listing != null
                ? (company, null, listingId.ToString(), null, null, null)
                : (
                    null,
                    null,
                    null,
                    null,
                    null,
                    McpToolExecutor.MarkTickerResolutionError(
                        ticker,
                        UsListingId.NotFound(listingId)
                    )
                );
        }

        var normalizedTicker = McpToolExecutor.NormalizeTicker(ticker);
        if (normalizedTicker == null)
            return (null, null, null, null, null, McpToolExecutor.StockNotFound(ticker));
        EquityIssuer stock = await _commonStockRepository.GetUsByTicker(
            normalizedTicker,
            cancellationToken
        );
        if (stock != null)
            return (stock, null, EquityListingSymbol.Display(stock), null, null, null);

        var retired = await _retiredTickers.AfterMiss(ticker, retiredRead);
        if (retired?.Refusal != null)
            return (null, null, null, null, null, retired.Refusal);
        if (retired?.Stock != null)
            return (retired.Stock, null, retired.ReadTicker, null, retired, null);

        var (suffixStock, suffixVenue, _) = await _commonStockRepository.ResolveSuffixAfterUsMiss(
            ticker,
            McpToolExecutor.StockNotFoundText(ticker)
        );
        if (suffixVenue != null)
            return (
                suffixStock,
                suffixVenue,
                EquityListingSymbol.Display(suffixVenue),
                null,
                null,
                null
            );

        // A plain miss names what the ticker reads instead: a retired US listing, then MIC:TICKER spellings abroad.
        var notFound = McpToolExecutor.StockNotFound(ticker);
        var described = await _commonStockRepository.DescribeRetiredUsTicker(ticker);
        var (venues, more) = await _commonStockRepository.FindVenuesForBareTicker(ticker);
        return (
            null,
            null,
            null,
            null,
            null,
            ListingSymbolResolutionExtensions.NameVenueSpellings(
                described.AnyRetired ? $"{notFound} {described.Note}" : notFound,
                ticker,
                venues,
                more
            )
        );
    }

    // What an answer prints for its scope: the ticker of a listing scoped by its ID.
    private static string TickerOf(string filer, EquityIssuer stock) =>
        NamedListing(filer, stock)?.Ticker ?? filer;

    // A listing that ended names no fund of today, whatever fund has its ticker now.
    private static string FundTickerOf(string ticker, EquityIssuer stock) =>
        NamedListing(ticker, stock) is { } listing
            ? listing.Active
                ? listing.Ticker
                : null
            : ticker;

    private static EquityListing NamedListing(string symbol, EquityIssuer stock) =>
        UsListingId.TryParse(symbol, out var listingId)
            ? stock
                .Securities.SelectMany(security => security.Listings)
                .First(listing => listing.Id == listingId)
            : null;

    // The one fund the asked ticker is a share class of, read before the ticker gives way to its registrant's.
    private async Task<string> ResolveFund(
        string ticker,
        Guid issuerId,
        CancellationToken cancellationToken
    ) =>
        _fundSeriesRepository == null || ticker == null
            ? null
            : await _fundSeriesRepository
                .ResolveListedClassTicker(ticker, issuerId)
                .Select(series => series.SeriesId)
                .FirstOrDefaultAsync(cancellationToken);

    private static bool TryParseTickers(
        IReadOnlyCollection<string> tickers,
        out IReadOnlyCollection<string> parsed,
        out string error
    )
    {
        parsed = null;
        error = null;
        if (tickers == null || tickers.Count == 0)
            return true;

        var segments = tickers.Select(ticker => ticker?.Trim()).ToList();
        if (segments.Count > MaxExcludedTickers)
        {
            error = $"Maximum {MaxExcludedTickers} excluded tickers per request.";
            return false;
        }

        var normalized = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var segment in segments)
        {
            var ticker = TickerNormalizer.NormalizeDashListed(segment);
            if (ticker == null)
            {
                error =
                    $"Invalid excluded ticker '{segment}'. Use 1-32 ASCII letters, digits, dots, or dashes.";
                return false;
            }
            if (seen.Add(ticker))
                normalized.Add(ticker);
        }

        parsed = normalized;
        return true;
    }

    // A contradictory window (start after end) must error instead of returning the generic
    // empty-result message — the caller would conclude no such documents exist.
    private static string ValidateDateRange(DateTime? startDate, DateTime? endDate) =>
        startDate.HasValue && endDate.HasValue && startDate.Value > endDate.Value
            ? $"startDate {McpFormat.Invariant(startDate.Value, "yyyy-MM-dd")} is after endDate {McpFormat.Invariant(endDate.Value, "yyyy-MM-dd")} — swap the values."
            : null;

    // Turns a BM25 statement-budget timeout into a fault the caller can act on, keeping the
    // original exception attached so the recorded Errors row still shows what actually failed.
    // Every other failure keeps the executor's catch-all wording.
    internal static async Task<T> SearchOrTimeoutFault<T>(
        Func<Task<T>> search,
        bool scoped,
        SearchMatch match = SearchMatch.Ranked,
        string query = null
    )
    {
        try
        {
            return await search();
        }
        catch (ChunkSearchTimeoutException exception)
        {
            throw new McpToolFaultException(
                SearchTimeoutAdvice.For(scoped, match, query),
                exception,
                McpToolErrorReason.Timeout
            );
        }
        catch (FundPassagesUnreadException exception)
        {
            throw new McpToolFaultException(exception.Message, exception);
        }
    }

    internal static bool TryParseSearchMatch(string value, out SearchMatch match)
    {
        switch ((value ?? "ranked").Trim().ToLowerInvariant())
        {
            case "ranked":
                match = SearchMatch.Ranked;
                return true;
            case "phrase":
                match = SearchMatch.Phrase;
                return true;
            default:
                match = SearchMatch.Ranked;
                return false;
        }
    }

    internal const string IncompleteNote =
        "_The search ran out of time, so these are the best-ranked excerpts found so far and more may match. Retry the same call for a complete ranking._";

    internal const string UnreadNote =
        "_Some of this fund's passages could not be read, so more may match. Retry the same call, or narrow it with a date window or a document type._";

    // Signposts a result shortfall so the caller knows relaxing filters (not paging or
    // retrying) is the next move. Empty results keep the plain empty-state message. An incomplete
    // search never claims only N matched: it stopped early, so a retry is the next move.
    internal static string AppendShortfallNote(
        string context,
        int returned,
        int requested,
        bool incomplete = false,
        bool unread = false
    )
    {
        if (returned == 0)
            return context;
        if (unread)
            return context + UnreadNote;
        if (incomplete)
            return context + IncompleteNote;
        return returned < requested
            ? context
                + $"_Only {returned} excerpt(s) matched the query and filters — broaden the query or relax the filters to find more._"
            : context;
    }

    private static DateOnly? ToDateOnly(DateTime? value) =>
        value.HasValue ? DateOnly.FromDateTime(value.Value) : null;

    private sealed record ResolvedCompanySearch(
        string Requested,
        EquityIssuer Stock,
        string Filer,
        string FilerTicker,
        string Fund,
        RetiredTickerMatch Retired
    );

    private const string ContextLeadHeader = "Relevant financial document excerpts:";

    private async Task<string> SearchMultipleCompanies(
        string query,
        string[] tickers,
        int maxResults,
        IReadOnlyCollection<DocumentType> parsedTypes,
        DateTime? startDate,
        DateTime? endDate,
        int maxResultsPerCompany,
        int maxExcerptChars,
        SearchMatch searchMatch,
        CancellationToken cancellationToken
    )
    {
        if (tickers.Length > MaxIncludedTickers)
            return $"At most {MaxIncludedTickers} tickers per SearchDocuments call — split a larger list into separate calls.";

        var cleaned = new List<string>(tickers.Length);
        foreach (var entry in tickers)
        {
            if (string.IsNullOrWhiteSpace(entry))
                return "tickers cannot contain blank entries.";
            cleaned.Add(entry.Trim());
        }

        var resolved = new List<ResolvedCompanySearch>();
        var seenScopes = new Dictionary<(Guid IssuerId, string Fund), string>();
        var foldedAliases = new List<(string Alias, string Kept)>();
        var unresolved = new List<(string Input, string Error)>();
        var seenUnresolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in cleaned)
        {
            var (stock, venue, filer, _, retiredMatch, filerError) = await ResolveFiler(
                entry,
                RetiredTickerRead.FilingSearch,
                cancellationToken: cancellationToken
            );
            if (filerError != null)
            {
                if (seenUnresolved.Add(entry))
                    unresolved.Add((entry, filerError));
                continue;
            }

            var filerTicker = TickerOf(filer, stock);
            var fund =
                venue == null && retiredMatch == null
                    ? await ResolveFund(FundTickerOf(entry, stock), stock.Id, cancellationToken)
                    : null;
            var key = (stock.Id, fund);
            if (seenScopes.TryGetValue(key, out var keptLabel))
            {
                if (!string.Equals(entry, keptLabel, StringComparison.OrdinalIgnoreCase))
                    foldedAliases.Add((entry, keptLabel));
                continue;
            }

            seenScopes[key] = filerTicker;
            resolved.Add(
                new ResolvedCompanySearch(entry, stock, filer, filerTicker, fund, retiredMatch)
            );
        }

        if (resolved.Count == 0)
            return string.Join("\n", unresolved.Select(u => u.Error));

        // Bound total returned excerpts across both default and explicit per-company limits:
        // cap at maxResults when it covers at least one hit per company, and otherwise allow
        // one top hit per company so smaller maxResults values never drop later tickers silently.
        var totalBudget = Math.Max(maxResults, resolved.Count);
        var perCompany =
            maxResultsPerCompany > 0
                ? Math.Min(maxResultsPerCompany, totalBudget)
                : Math.Max(1, (int)Math.Ceiling((double)totalBudget / resolved.Count));
        var targets = resolved
            .Select(item => new CompanySearchTarget(item.Filer, item.Fund))
            .ToList();
        var results = await _ragManager.SearchRelevantChunksByCompaniesDetailed(
            query,
            targets,
            perCompany,
            parsedTypes,
            ToDateOnly(startDate),
            ToDateOnly(endDate),
            broadenSparseResults: true,
            match: searchMatch,
            cancellationToken: cancellationToken
        );

        if (results.All(result => result.TimedOut && result.Chunks.Count == 0))
            throw new McpToolFaultException(
                SearchTimeoutAdvice.For(scoped: true, searchMatch, query),
                null,
                McpToolErrorReason.Timeout
            );

        var keptByCompany = TrimToBudget(results, totalBudget);
        var precomputedAnnotations = await AnnotateMultiCompanyDocuments(
            keptByCompany,
            cancellationToken
        );

        var hasFilters = startDate.HasValue || endDate.HasValue || parsedTypes is { Count: > 0 };
        var body = new StringBuilder();
        var outcomes = new List<string>(resolved.Count);
        var totalExcerpts = 0;

        for (var i = 0; i < resolved.Count; i++)
        {
            var item = resolved[i];
            var result = results[i];
            var kept = keptByCompany[i];
            var label = item.FilerTicker;
            if (kept.Count > 0)
            {
                var context =
                    precomputedAnnotations != null
                        ? await _ragManager.BuildContext(
                            kept,
                            includeDocumentIds: true,
                            maxExcerptChars: maxExcerptChars,
                            includeExcerptLinks: true,
                            query: query,
                            precomputedAnnotations: precomputedAnnotations,
                            cancellationToken: cancellationToken
                        )
                        : await _ragManager.BuildContext(
                            kept,
                            includeDocumentIds: true,
                            maxExcerptChars: maxExcerptChars,
                            includeExcerptLinks: true,
                            query: query,
                            cancellationToken: cancellationToken
                        );
                if (totalExcerpts > 0)
                    context = StripContextLeadHeader(context);
                if (item.Retired != null)
                    context = item.Retired.Lead(context);
                if (body.Length > 0 && !body.ToString().EndsWith('\n'))
                    body.AppendLine();
                body.Append(context);
                totalExcerpts += kept.Count;

                var note =
                    result.Unread ? " (partial — some fund passages could not be read)"
                    : result.TimedOut || result.Incomplete ? " (partial — search ran out of time)"
                    : "";
                var trimmed = result.Chunks.Count - kept.Count;
                var countText =
                    trimmed > 0
                        ? $"{kept.Count} of {result.Chunks.Count} excerpt(s) (trimmed by total limit)"
                        : $"{kept.Count} excerpt(s)";
                outcomes.Add($"- {label}: {countText}{note}");
            }
            else if (result.TimedOut)
            {
                outcomes.Add(
                    $"- {label}: not searched or timed out (retry with fewer tickers or narrower filters)"
                );
            }
            else if (result.Unread)
            {
                outcomes.Add($"- {label}: fund passages could not be read");
            }
            else
            {
                var scopeNote = hasFilters
                    ? await DescribeEmptyFilteredScope(
                        item.Filer,
                        item.FilerTicker,
                        startDate,
                        endDate,
                        parsedTypes,
                        cancellationToken
                    )
                    : null;
                var retiredSuffix = string.IsNullOrWhiteSpace(item.Retired?.Note)
                    ? ""
                    : $" ({item.Retired.Note})";
                outcomes.Add(
                    scopeNote != null
                        ? $"- {label}: {scopeNote}{retiredSuffix}"
                        : $"- {label}: no matching excerpts{retiredSuffix}"
                );
            }
        }

        if (totalExcerpts == 0)
        {
            if (
                searchMatch != SearchMatch.Phrase
                && results.All(result => !result.TimedOut && !result.Unread)
            )
            {
                AnswerOutcome.Mark(
                    AnswerOutcome.NoData,
                    string.Join(",", resolved.Select(item => item.FilerTicker))
                );
                AnswerOutcome.MarkQuery(query);
            }
            body.AppendLine("No matching excerpts found for the requested companies.");
            body.AppendLine();
        }
        else if (!body.ToString().EndsWith("\n\n", StringComparison.Ordinal))
        {
            body.AppendLine();
        }

        var capSummary =
            totalBudget > maxResults
                ? $"up to {perCompany} excerpt(s) per company, capped at {totalBudget} total — 1 per company minimum"
                : $"up to {perCompany} excerpt(s) per company, capped at {totalBudget} total";
        body.AppendLine($"**Company outcomes** (grouped in requested order, {capSummary}):");
        foreach (var line in outcomes)
            body.AppendLine(line);
        foreach (var (alias, kept) in foldedAliases)
            body.AppendLine($"- {alias}: same issuer as {kept} (searched once)");

        if (unresolved.Count > 0)
        {
            body.AppendLine();
            body.AppendLine("**Not found:**");
            foreach (var (input, error) in unresolved)
                body.AppendLine($"- {input}: {error}");
        }

        return body.ToString().TrimEnd();
    }

    // Round-robin by per-company rank so every matching company keeps its top hit(s) before any
    // company takes a deeper rank, while total excerpts stay within totalBudget.
    private static List<List<Chunk>> TrimToBudget(
        IReadOnlyList<CompanySearchResult> results,
        int totalBudget
    )
    {
        var totalFound = results.Sum(result => result.Chunks.Count);
        if (totalFound <= totalBudget)
            return results.Select(result => result.Chunks).ToList();

        var keptCounts = new int[results.Count];
        var remaining = totalBudget;
        while (remaining > 0)
        {
            var progressed = false;
            for (var i = 0; i < results.Count && remaining > 0; i++)
            {
                if (keptCounts[i] < results[i].Chunks.Count)
                {
                    keptCounts[i]++;
                    remaining--;
                    progressed = true;
                }
            }
            if (!progressed)
                break;
        }

        var trimmed = new List<List<Chunk>>(results.Count);
        for (var i = 0; i < results.Count; i++)
        {
            var count = keptCounts[i];
            trimmed.Add(
                count == results[i].Chunks.Count
                    ? results[i].Chunks
                    : results[i].Chunks.GetRange(0, count)
            );
        }
        return trimmed;
    }

    private static readonly IReadOnlyDictionary<Guid, string> EmptyAnnotations =
        new Dictionary<Guid, string>();

    // Batch host document annotations once across every returned company block rather than invoking
    // the annotator inside each company's BuildContext call. On a non-cancellation error, return an
    // empty dictionary so BuildContext degrades once instead of retrying per company.
    private async Task<IReadOnlyDictionary<Guid, string>> AnnotateMultiCompanyDocuments(
        IReadOnlyList<List<Chunk>> keptByCompany,
        CancellationToken cancellationToken
    )
    {
        if (_metadataAnnotator == null)
            return null;

        var documents = keptByCompany
            .SelectMany(chunks => chunks)
            .Select(chunk => chunk.Document)
            .Where(document => document != null)
            .DistinctBy(document => document.Id)
            .ToList();
        if (documents.Count == 0)
            return null;

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await _metadataAnnotator.Annotate(documents, cancellationToken)
                ?? EmptyAnnotations;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Annotating {Count} document(s) with host metadata failed",
                documents.Count
            );
            return EmptyAnnotations;
        }
    }

    private static string StripContextLeadHeader(string context)
    {
        if (
            string.IsNullOrEmpty(context)
            || !context.StartsWith(ContextLeadHeader, StringComparison.Ordinal)
        )
            return context;
        return context[ContextLeadHeader.Length..].TrimStart('\r', '\n');
    }
}
