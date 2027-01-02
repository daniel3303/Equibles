using System.Text;
using Equibles.Core.Contracts;
using Equibles.Mcp;
using Equibles.Mcp.Helpers;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic.Search;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Mcp.Captures;
using Equibles.Sec.Repositories;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.Mcp.Tools;

// The exact-match scan used by SearchDocument's searchMode="exact" and its test seam:
// loads the document text, matches the keyword as a typography-folded case-insensitive substring
// per line, and renders each match with one line of context, grep-style. One implementation so the
// two tools can never drift on folding, counting, or rendering.
internal static class DocumentKeywordScan
{
    // Exact mode is a literal per-line substring; callers often send a keyword bag, an OR list or a
    // table figure with its currency sign, none of which a single filing line holds verbatim.
    internal const string NoMatchGuidance =
        "searchMode \"exact\" matches one literal, case-insensitive substring within a single line: no keyword "
        + "bags, no '|' OR syntax, and normalized tables omit '$'. Retry with a shorter 1–2 word literal term, ";

    private const string TrySemantic =
        "or use searchMode \"semantic\" for multi-word or conceptual queries.";

    // A document dated by first seeing it has no passages, so semantic mode would only send the caller back here.
    private const string TryReading = "or read it with ReadDocumentLines.";

    internal static async Task<string> Run(
        DocumentRepository documentRepository,
        IFileManager fileManager,
        Guid documentId,
        string keyword,
        int maxResults,
        IDocumentExcerptLinkBuilder linkBuilder = null,
        int maxExcerptChars = 0,
        CancellationToken cancellationToken = default,
        IDocumentMetadataAnnotator metadataAnnotator = null,
        ILogger logger = null
    ) =>
        (
            await Scan(
                documentRepository,
                fileManager,
                documentId,
                keyword,
                maxResults,
                linkBuilder,
                maxExcerptChars,
                cancellationToken,
                metadataAnnotator,
                logger
            )
        ).Text;

    // Run's reply plus whether the document was readable and held no matching line, so a caller
    // can add a fallback to a genuine miss without reading the reply text.
    internal static async Task<KeywordScanResult> Scan(
        DocumentRepository documentRepository,
        IFileManager fileManager,
        Guid documentId,
        string keyword,
        int maxResults,
        IDocumentExcerptLinkBuilder linkBuilder = null,
        int maxExcerptChars = 0,
        CancellationToken cancellationToken = default,
        IDocumentMetadataAnnotator metadataAnnotator = null,
        ILogger logger = null
    )
    {
        var (document, lines, error) = await LoadDocumentLines(
            documentRepository,
            fileManager,
            documentId,
            cancellationToken
        );
        if (error != null)
            return new KeywordScanResult(error, false);

        maxResults = McpLimit.Clamp(maxResults);

        // Fold typography on BOTH sides: filings store smart punctuation (U+2019
        // apostrophes, curly quotes) while callers type ASCII, so an unfolded
        // ordinal Contains reports false negatives for text the document contains.
        var foldedKeyword = TypographyFold.Fold(keyword);
        var allMatches = Enumerable
            .Range(0, lines.Length)
            .Where(i =>
                TypographyFold
                    .Fold(lines[i])
                    .Contains(foldedKeyword, StringComparison.OrdinalIgnoreCase)
            )
            .ToList();

        // A populated filing that lacks the phrase is not missing data, so the miss is not marked.
        if (allMatches.Count == 0)
            return new KeywordScanResult(
                $"No matches found for \"{keyword}\" in {DocumentTextFormat.Header(document)}. {NoMatchGuidance}{(document.DocumentType?.DatedByFirstSeen == true ? TryReading : TrySemantic)}",
                true
            );

        // Count BEFORE truncating: presenting the capped count as the total makes
        // the caller state "the filing mentions X exactly N times" and stop early.
        var matches = allMatches.Take(maxResults).ToList();

        var result = new StringBuilder();
        result.AppendLine(
            $"Keyword search for \"{keyword}\" in {DocumentTextFormat.Header(document)} — {McpFormat.WholeNumber(allMatches.Count)} matching line(s):"
        );
        var annotation = await AnnotateOne(metadataAnnotator, document, logger, cancellationToken);
        if (annotation != null)
            result.AppendLine(annotation);
        result.AppendLine();

        var (clipped, blocks) = AppendMatchBlocks(
            result,
            lines,
            matches,
            keyword,
            document,
            linkBuilder,
            maxExcerptChars
        );

        result.AppendLine(McpOutput.TruncationNote(matches.Count, allMatches.Count));
        if (clipped)
            result.AppendLine(
                $"_Lines longer than {McpFormat.WholeNumber(maxExcerptChars)} characters are cut around the match (…) — raise maxExcerptChars or use ReadDocumentLines for the full text._"
            );

        McpResultCapture.Record(
            new DocumentExactMatchCapture(
                document.Id,
                document.DocumentType,
                blocks,
                allMatches.Count
            )
        );
        return new KeywordScanResult(result.ToString(), false);
    }

    // Optional host metadata for one opened document; failures degrade to the plain header.
    internal static async Task<string> AnnotateOne(
        IDocumentMetadataAnnotator metadataAnnotator,
        Document document,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        if (metadataAnnotator == null || document == null)
            return null;
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var annotations = await metadataAnnotator.Annotate([document], cancellationToken);
            return
                annotations != null
                && annotations.TryGetValue(document.Id, out var line)
                && !string.IsNullOrWhiteSpace(line)
                ? line.Trim()
                : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(
                exception,
                "Annotating document {DocumentId} with host metadata failed",
                document.Id
            );
            return null;
        }
    }

    // A multi-word, OR-joined or currency-signed query is the kind exact mode misses although the
    // filing discusses it; a single plain word is literal by intent and gets no semantic substitute.
    internal static bool WarrantsSemanticRescue(string query) =>
        !string.IsNullOrWhiteSpace(query)
        && (
            query.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length >= 2
            || query.IndexOfAny(['|', ';', '$']) >= 0
        );

    internal static async Task<(Document Document, string[] Lines, string Error)> LoadDocumentLines(
        DocumentRepository documentRepository,
        IFileManager fileManager,
        Guid documentId,
        CancellationToken cancellationToken = default
    )
    {
        // Every caller answers with the error as it stands, so the empty-answer mark is set here once.
        var document = await documentRepository.GetVisibleWithContent(
            documentId,
            cancellationToken,
            includeFirstSeen: true
        );
        if (document == null)
        {
            AnswerOutcome.Mark(AnswerOutcome.UnknownIdentifier, documentId.ToString());
            return (null, null, $"Document {documentId} not found.");
        }
        if (document.Content == null)
        {
            AnswerOutcome.Mark(AnswerOutcome.NoData, documentId.ToString());
            return (null, null, $"Document {documentId} has no content.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var bytes = await fileManager.GetContent(document.Content);
        if (bytes == null)
        {
            AnswerOutcome.Mark(AnswerOutcome.NoData, documentId.ToString());
            return (null, null, $"Document {documentId} has no content.");
        }

        var text = Encoding.UTF8.GetString(bytes);
        return (document, text.Split('\n'), null);
    }

    // Renders each match with one line of context on each side, merging overlapping and
    // adjacent blocks grep-style so a document line never prints twice; a blank line
    // separates non-contiguous blocks. When a link builder is registered, each block ends
    // with a link anchored on the block's line span and its first matched line's full text. A block
    // that starts inside a table is led by that table's opening rows.
    // A positive maxExcerptChars cuts every printed line to it (a filing whose lines are whole
    // paragraphs otherwise prints thousands of characters per match). Returns whether it cut one, and
    // the printed blocks in document order.
    internal static (bool Clipped, IReadOnlyList<DocumentExactMatchSpan> Blocks) AppendMatchBlocks(
        StringBuilder result,
        string[] lines,
        List<int> matches,
        string keyword,
        Document document,
        IDocumentExcerptLinkBuilder linkBuilder,
        int maxExcerptChars = 0
    )
    {
        var clipped = false;
        var blocks = new List<DocumentExactMatchSpan>();
        var matchSet = matches.ToHashSet();
        var linesToPrint = new SortedSet<int>();
        foreach (var lineIndex in matches)
        {
            if (lineIndex > 0)
                linesToPrint.Add(lineIndex - 1);
            linesToPrint.Add(lineIndex);
            if (lineIndex < lines.Length - 1)
                linesToPrint.Add(lineIndex + 1);
        }

        int? previous = null;
        int? blockStart = null;
        int? blockFirstMatch = null;
        var tableNotes = new TableOpeningNotes(lines);
        foreach (var lineIndex in linesToPrint)
        {
            if (previous.HasValue && lineIndex > previous.Value + 1)
            {
                CloseBlock();
                result.AppendLine();
                blockStart = null;
                blockFirstMatch = null;
            }

            if (blockStart == null)
            {
                blockStart = lineIndex;
                result.Append(tableNotes.Above(lineIndex + 1));
            }
            var isMatch = matchSet.Contains(lineIndex);
            if (isMatch && blockFirstMatch == null)
                blockFirstMatch = lineIndex;

            var line = lines[lineIndex];
            // A context line keeps the side nearest a match: the head below one, the tail above one.
            var shown =
                isMatch ? ClipAroundMatch(line, keyword, maxExcerptChars)
                : matchSet.Contains(lineIndex - 1) ? ClipHead(line, maxExcerptChars)
                : ClipTail(line, maxExcerptChars);
            clipped |= !ReferenceEquals(shown, line);
            var content = isMatch ? HighlightKeyword(shown, keyword) : shown;
            result.AppendLine(DocumentTextFormat.Line(lineIndex + 1, content));
            previous = lineIndex;
        }

        CloseBlock();
        result.AppendLine();
        return (clipped, blocks);

        void CloseBlock()
        {
            if (blockStart == null || previous == null || blockFirstMatch == null)
                return;

            // Line numbers are rendered 1-based; the span and its link get the same basis.
            var block = new DocumentExactMatchSpan(
                blockStart.Value + 1,
                previous.Value + 1,
                blockFirstMatch.Value + 1
            );
            blocks.Add(block);
            AppendBlockLink(result, lines, document, linkBuilder, block);
        }
    }

    // A matched line cut to maxChars around its first match, so the hit always stays in view (a
    // query longer than maxChars widens the window to the whole match); each cut side is marked
    // with an ellipsis and never splits a word next to the window.
    internal static string ClipAroundMatch(string line, string keyword, int maxChars)
    {
        var matchLength = string.IsNullOrEmpty(keyword) ? 0 : keyword.Length;
        maxChars = maxChars <= 0 ? 0 : Math.Max(maxChars, matchLength);
        if (maxChars == 0 || line.Length <= maxChars)
            return line;

        var matchIndex =
            matchLength == 0
                ? 0
                : Math.Max(
                    0,
                    TypographyFold
                        .Fold(line)
                        .IndexOf(TypographyFold.Fold(keyword), StringComparison.OrdinalIgnoreCase)
                );
        var lead = Math.Max(0, (maxChars - matchLength) / 2);
        var start = Math.Clamp(matchIndex - lead, 0, line.Length - maxChars);
        var end = start + maxChars;
        if (start > 0)
        {
            var space = line.IndexOf(' ', start);
            if (space >= 0 && space < matchIndex)
                start = space + 1;
        }
        if (end < line.Length)
        {
            var space = line.LastIndexOf(' ', end - 1);
            if (space >= matchIndex + matchLength)
                end = space;
        }
        return (start > 0 ? "…" : "") + line[start..end].Trim() + (end < line.Length ? "…" : "");
    }

    private static string ClipHead(string line, int maxChars)
    {
        if (maxChars <= 0 || line.Length <= maxChars)
            return line;
        var cut = line.LastIndexOf(' ', maxChars - 1);
        return line[..(cut > 0 ? cut : maxChars)].TrimEnd() + "…";
    }

    private static string ClipTail(string line, int maxChars)
    {
        if (maxChars <= 0 || line.Length <= maxChars)
            return line;
        var start = line.Length - maxChars;
        var space = line.IndexOf(' ', start);
        return "…"
            + line[(space >= 0 && space < line.Length - 1 ? space + 1 : start)..].TrimStart();
    }

    private static void AppendBlockLink(
        StringBuilder result,
        string[] lines,
        Document document,
        IDocumentExcerptLinkBuilder linkBuilder,
        DocumentExactMatchSpan block
    )
    {
        if (linkBuilder == null)
            return;

        var url = linkBuilder.BuildExcerptUrl(
            document,
            block.FromLine,
            block.ToLine,
            lines[block.FirstMatchLine - 1]
        );
        if (url != null)
            result.AppendLine($"Link: {url}");
    }

    private static string HighlightKeyword(string line, string keyword)
    {
        // An empty keyword makes IndexOf return the start position every
        // iteration, so index never advances and the loop runs unbounded
        // (DoS — keyword reaches here unvalidated from the MCP tool).
        if (string.IsNullOrEmpty(keyword))
            return line;

        // Match on the folded pair so typography-folded matches still bold; the fold is
        // one-to-one per char, so folded indices address the same span in the original
        // line, which is what gets emitted.
        var foldedLine = TypographyFold.Fold(line);
        var foldedKeyword = TypographyFold.Fold(keyword);

        var result = new StringBuilder();
        var index = 0;

        while (index < line.Length)
        {
            var matchIndex = foldedLine.IndexOf(
                foldedKeyword,
                index,
                StringComparison.OrdinalIgnoreCase
            );
            if (matchIndex < 0)
            {
                result.Append(line, index, line.Length - index);
                break;
            }

            result.Append(line, index, matchIndex - index);
            result.Append("**");
            result.Append(line, matchIndex, foldedKeyword.Length);
            result.Append("**");
            index = matchIndex + foldedKeyword.Length;
        }

        return result.ToString();
    }
}
