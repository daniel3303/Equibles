using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Equibles.Core.AutoWiring;
using Equibles.Sec.BusinessLogic.Tokenization;
using Microsoft.ML.Tokenizers;

namespace Equibles.Sec.BusinessLogic.Processing;

[Service]
public class ChunkingStrategy
{
    private const int ChunkTokenSize = 1024;
    private const int OverlapTokenSize = 128;

    // A passage cut inside a token counts a few more than the window it was cut from.
    private const int CutTokenSlack = 16;

    private readonly TiktokenTokenizer _tokenizer;

    public ChunkingStrategy(TokenCounter tokenCounter)
    {
        _tokenizer = tokenCounter.Tokenizer;
    }

    public List<ChunkInfo> SplitIntoChunks(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        // One encode places every token in the text, so a boundary is a lookup. Decoding the
        // tokens before each boundary instead made a filing's cost grow with the square of its
        // length, and copied the text read so far for every chunk.
        var tokens = _tokenizer.EncodeToTokens(text, out _);
        var tables = new TableCutPoints(text);
        var chunks = new List<ChunkInfo>();
        var startPosition = 0;
        var startLineNumber = 1;
        var linesCountedTo = 0;

        while (startPosition < text.Length)
        {
            var firstToken = TableCutPoints.FirstAtOrAfter(
                tokens.Count,
                index => tokens[index].Offset.Start.Value,
                startPosition
            );
            var windowEnd = Math.Min(firstToken + ChunkTokenSize, tokens.Count);
            var endPosition = FindCharPosition(text, tokens, windowEnd);
            var overlapPosition = FindCharPosition(
                text,
                tokens,
                firstToken + ChunkTokenSize - OverlapTokenSize
            );

            if (windowEnd < tokens.Count)
            {
                endPosition = FindBreak(text, tables, startPosition, overlapPosition, endPosition);
            }

            startLineNumber += text.AsSpan(linesCountedTo, startPosition - linesCountedTo)
                .Count('\n');
            linesCountedTo = startPosition;

            chunks.Add(
                new ChunkInfo(
                    startPosition,
                    endPosition,
                    startLineNumber,
                    CleanSpan(text, tables, startPosition, endPosition)
                )
            );

            startPosition = FindNextStart(text, tables, overlapPosition, endPosition);
        }

        return chunks;
    }

    /// <summary>
    /// Whether these stored passages say what the text says: together they cover it, and each is
    /// the cleaned text of its own stretch and names the line it starts on. Where they were cut
    /// does not matter.
    /// </summary>
    public bool HoldTheirText(string text, IReadOnlyList<ChunkInfo> passages)
    {
        if (FindGap(text, passages) != null)
            return false;

        var tables = new TableCutPoints(text);
        var line = 1;
        var linesCountedTo = 0;
        foreach (var (start, end, startLine, content) in passages)
        {
            line += text.AsSpan(linesCountedTo, start - linesCountedTo).Count('\n');
            linesCountedTo = start;
            if (startLine != line)
                return false;
            // The rest of a tag reads as text: "td>001-36421".
            if (tables.DepthAt(start) > 0 && OpenTagAt(text, 0, start) >= 0)
                return false;
            if (content != CleanSpan(text, tables, start, end))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Why these new passages may not take the place of stored ones, or null when they may: they
    /// cover the text without a gap, each starts later than the one before it, and none is longer
    /// than a window.
    /// </summary>
    public string FindFault(string text, IReadOnlyList<ChunkInfo> passages)
    {
        if (FindGap(text, passages) is { } gap)
            return gap;
        foreach (var (start, end, _, _) in passages)
        {
            var length = _tokenizer.CountTokens(text.AsSpan(start, end - start));
            if (length > ChunkTokenSize + CutTokenSlack)
                return $"The passage at {start} is {length} tokens long.";
        }
        return null;
    }

    private static string FindGap(string text, IReadOnlyList<ChunkInfo> passages)
    {
        if (passages.Count == 0)
            return "The text gives no passage.";

        var coveredTo = 0;
        var previousStart = -1;
        foreach (var (start, end, _, _) in passages)
        {
            if (start <= previousStart || end <= start || end > text.Length)
                return $"The passage from {start} to {end} follows one that starts at {previousStart}.";
            if (start > coveredTo)
                return $"No passage holds the text from {coveredTo} to {start}.";
            previousStart = start;
            coveredTo = end;
        }
        return coveredTo == text.Length ? null : $"No passage holds the text from {coveredTo} on.";
    }

    private string CleanSpan(string text, TableCutPoints tables, int start, int end) =>
        CleanText(ReopenTables(tables.DepthAt(start)) + text[start..end]);

    // A piece that starts inside an HTML table lacks the tags that make its cells cells: parsed
    // without them, "<td>a</td><td>b</td>" reads as "ab".
    private static string ReopenTables(int depth) =>
        string.Concat(Enumerable.Repeat("<table><tr><td>", depth));

    // Prose ends at a sentence within the overlap. A table ends before the row the window cuts, or
    // before the cell when that row alone is longer than a window.
    private int FindBreak(
        string text,
        TableCutPoints tables,
        int start,
        int overlapPosition,
        int end
    )
    {
        if (tables.TableAt(end) != null)
            return tables.Last(start, end) ?? FindBreakInCell(text, start, overlapPosition, end);

        var sentenceEnd = FindLastSentenceEnd(text, overlapPosition, end);
        // A full stop inside a table is a decimal point as often as not.
        if (tables.TableAt(sentenceEnd) is { } table)
            return table.End;
        return sentenceEnd > start ? sentenceEnd : end;
    }

    // The next piece repeats the overlap, except the part of a table that would start inside a row.
    private static int FindNextStart(
        string text,
        TableCutPoints tables,
        int overlapPosition,
        int end
    )
    {
        if (overlapPosition >= end)
            return end;
        if (tables.TableAt(overlapPosition) == null)
            return overlapPosition;
        return tables.First(overlapPosition, end)
            ?? Math.Min(end, SkipTag(text, overlapPosition, end));
    }

    // A cell too long for one window is cut at a space, which no figure holds, and never inside one
    // of its tags.
    private static int FindBreakInCell(string text, int start, int overlapPosition, int end)
    {
        var space = text.LastIndexOf(' ', end - 1, end - overlapPosition);
        var position = space > start ? space : end;
        var tagStart = OpenTagAt(text, start, position);
        return tagStart > start ? tagStart : position;
    }

    private static int SkipTag(string text, int position, int end)
    {
        if (OpenTagAt(text, 0, position) < 0)
            return position;
        var tagEnd = text.IndexOf('>', position, end - position);
        return tagEnd < 0 ? end : tagEnd + 1;
    }

    // Where the tag the position stands inside begins, or -1.
    private static int OpenTagAt(string text, int from, int position)
    {
        var bracket = text.AsSpan(from, position - from).LastIndexOfAny('<', '>');
        return bracket >= 0 && text[from + bracket] == '<' ? from + bracket : -1;
    }

    /// <summary>Part of a chunk's text, read the way the chunk itself was.</summary>
    public static string ReadPiece(string text, int start, int end) =>
        Clean(ReopenTables(new TableCutPoints(text).DepthAt(start)) + text[start..end]);

    public string CleanText(string text) => Clean(text);

    private static string Clean(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        // Strip any residual HTML tags using AngleSharp
        var parser = new HtmlParser();
        using var document = parser.ParseDocument($"<body>{text}</body>");

        // TextContent concatenates the text of ALL descendants — including
        // raw-text elements (<script>/<style>) and comments. SEC EDGAR HTML
        // routinely carries boilerplate inline JS/CSS; left in, its source
        // pollutes embeddings and document search. Remove those nodes first.
        foreach (var node in document.QuerySelectorAll("script, style").ToList())
        {
            node.Remove();
        }
        foreach (var comment in document.Body.Descendants<IComment>().ToList())
        {
            comment.Remove();
        }

        // TextContent concatenates descendant text with NO separator, so adjacent
        // block-level cells (a table label and its figure, or sibling <p>/<div>/<li>)
        // glue into one junk token ("Net income1000") that never matches a search
        // query. Join distinct text nodes with a space, but preserve line breaks already
        // present in Markdown so filing-table rows remain independently readable.
        text = string.Join(" ", document.Body.Descendants<IText>().Select(node => node.Data));

        text = Regex.Replace(text, @"[^\S\r\n]+", " ");
        text = Regex.Replace(text, @" *\r?\n *", "\n");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");
        return text.Trim();
    }

    // Where a token starts in the text. The tokenizer never starts one inside a character, so a
    // chunk cut here holds whole characters only.
    private static int FindCharPosition(
        string text,
        IReadOnlyList<EncodedToken> tokens,
        int tokenIndex
    ) => tokenIndex >= tokens.Count ? text.Length : tokens[tokenIndex].Offset.Start.Value;

    private int FindLastSentenceEnd(string text, int start, int end)
    {
        if (start < 0)
            start = 0;
        var searchText = text.Substring(start, end - start);
        var sentenceEndings = new[] { ".", "!", "?", "\n\n" };

        var lastIndex = sentenceEndings.Max(ending =>
            searchText.LastIndexOf(ending, StringComparison.Ordinal)
        );

        return lastIndex > -1 ? start + lastIndex + 1 : -1;
    }
}
