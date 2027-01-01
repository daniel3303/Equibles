using System.ComponentModel;
using System.Text;
using Equibles.Errors.BusinessLogic;
using Equibles.Errors.BusinessLogic.Extensions;
using Equibles.Mcp;
using Equibles.Mcp.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Mcp.Captures;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace Equibles.Sec.Mcp.Tools;

[McpServerToolType]
public class DocumentTextTools
{
    private readonly DocumentRepository _documentRepository;
    private readonly IFileManager _fileManager;
    private readonly IDocumentExcerptLinkBuilder _excerptLinkBuilder;
    private readonly IDocumentMetadataAnnotator _metadataAnnotator;
    private readonly ILogger<DocumentTextTools> _logger;
    private readonly McpToolRunner _runner;

    public DocumentTextTools(
        DocumentRepository documentRepository,
        ErrorManager errorManager,
        IFileManager fileManager,
        ILogger<DocumentTextTools> logger,
        IDocumentExcerptLinkBuilder excerptLinkBuilder = null,
        IDocumentMetadataAnnotator metadataAnnotator = null
    )
    {
        _documentRepository = documentRepository;
        _fileManager = fileManager;
        _excerptLinkBuilder = excerptLinkBuilder;
        _metadataAnnotator = metadataAnnotator;
        _logger = logger;
        _runner = new McpToolRunner(logger, errorManager.AsMcpErrorReporter());
    }

    // Kept as a non-tool seam for exact-search tests and callers migrating to
    // SearchDocument(searchMode: "exact").
    public Task<string> SearchDocumentKeyword(
        Guid documentId,
        string keyword,
        int maxResults = 20
    ) =>
        _runner.Execute(
            () =>
                DocumentKeywordScan.Run(
                    _documentRepository,
                    _fileManager,
                    documentId,
                    keyword,
                    maxResults,
                    _excerptLinkBuilder,
                    metadataAnnotator: _metadataAnnotator,
                    logger: _logger
                ),
            "SearchDocument",
            $"documentId: {documentId}, query: {keyword}, searchMode: exact",
            "An error occurred while searching the document. Please try again."
        );

    // Ceiling on the number of lines a single call returns: prod documents reach 500k+
    // lines, and an uncapped range request would return megabytes in one MCP response,
    // blowing the consumer's context window. The truncation note makes continuation
    // self-describing.
    private const int MaxLinesPerRead = 2000;

    // Default page size when endLine is omitted: small enough to skim an opening or
    // follow a SearchDocument hit without flooding the caller's context window.
    private const int DefaultLinesPerRead = 200;

    [McpServerTool(Name = "ReadDocumentLines", Title = "Read Filing Lines", ReadOnly = true)]
    [Description(
        "Read numbered lines from one SEC filing or earnings-call transcript: line numbers from SearchDocument, or a known range. Omit startLine to start at line 1 and omit endLine for a 200-line window; explicit ranges return at most 2,000 lines, with the next startLine when more lines remain."
    )]
    public Task<string> ReadDocumentLines(
        [Description("Document ID from ListFilings")] Guid documentId,
        [Description("First line, 1-based (default 1)")] int startLine = 1,
        [Description(
            "Last line, inclusive; omit for 200 lines from startLine. An explicit range over 2,000 lines is cut, with a note on how to continue"
        )]
            int? endLine = null,
        CancellationToken cancellationToken = default
    )
    {
        return _runner.Execute(
            async () =>
            {
                var (document, lines, error) = await DocumentKeywordScan.LoadDocumentLines(
                    _documentRepository,
                    _fileManager,
                    documentId,
                    cancellationToken
                );
                if (error != null)
                    return error;

                var totalLines = lines.Length;

                // Validate against the ORIGINAL arguments before any clamping: an error
                // message quoting a clamped value the caller never sent reads as if the
                // tool misparsed the request.
                if (endLine is { } requestedEnd && requestedEnd < startLine)
                {
                    return $"Invalid line range: {startLine} to {requestedEnd} — startLine is after endLine.";
                }

                if (startLine > totalLines)
                {
                    return $"startLine {McpFormat.WholeNumber(startLine)} is beyond the end of the document ({McpFormat.WholeNumber(totalLines)} lines).";
                }

                startLine = Math.Max(1, startLine);

                int effectiveEnd;
                var truncatedExplicitRange = false;
                if (endLine is { } explicitEnd)
                {
                    effectiveEnd = Math.Min(totalLines, explicitEnd);
                    if (effectiveEnd < startLine)
                    {
                        return $"Invalid line range: {startLine} to {effectiveEnd} (document has {McpFormat.WholeNumber(totalLines)} lines).";
                    }

                    truncatedExplicitRange = (long)effectiveEnd - startLine + 1 > MaxLinesPerRead;
                    if (truncatedExplicitRange)
                    {
                        effectiveEnd = startLine + MaxLinesPerRead - 1;
                    }
                }
                else
                {
                    effectiveEnd = (int)
                        Math.Min((long)totalLines, (long)startLine + DefaultLinesPerRead - 1);
                }

                var result = new StringBuilder();
                result.AppendLine(
                    $"{DocumentTextFormat.Header(document)} — lines {McpFormat.WholeNumber(startLine)} to {McpFormat.WholeNumber(effectiveEnd)} of {McpFormat.WholeNumber(totalLines)}:"
                );
                var annotation = await DocumentKeywordScan.AnnotateOne(
                    _metadataAnnotator,
                    document,
                    _logger,
                    cancellationToken
                );
                if (annotation != null)
                    result.AppendLine(annotation);
                if (TableOpeningNotes.TableStartAbove(lines, startLine) is { } tableStart)
                    result.AppendLine(
                        $"_Line {startLine} is inside the table that begins on line {tableStart}; start there for the rows that name its period and columns._"
                    );
                result.AppendLine();

                for (var i = startLine - 1; i < effectiveEnd; i++)
                {
                    result.AppendLine(DocumentTextFormat.Line(i + 1, lines[i]));
                }

                // Unformatted integer in startLine= so callers can copy it straight into the next JSON call.
                var nextStartLine = McpFormat.Invariant(effectiveEnd + 1, "D");
                if (truncatedExplicitRange)
                {
                    result.AppendLine();
                    result.AppendLine(
                        $"_Returned the first {McpFormat.WholeNumber(MaxLinesPerRead)} lines of the requested range — continue with startLine={nextStartLine}._"
                    );
                }
                else if (endLine == null && effectiveEnd < totalLines)
                {
                    result.AppendLine();
                    result.AppendLine(
                        $"_Showing lines {McpFormat.WholeNumber(startLine)} to {McpFormat.WholeNumber(effectiveEnd)} of {McpFormat.WholeNumber(totalLines)} — continue with startLine={nextStartLine}._"
                    );
                }

                McpResultCapture.Record(
                    new DocumentLinesCapture(
                        document.Id,
                        document.DocumentType,
                        startLine,
                        effectiveEnd,
                        totalLines
                    )
                );
                return result.ToString();
            },
            "ReadDocumentLines",
            $"documentId: {documentId}, lines: {startLine}-{(endLine is { } end ? end.ToString() : "default")}",
            "An error occurred while reading document lines. Please try again."
        );
    }
}
