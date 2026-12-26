using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Equibles.Sec.Data.Models.Chunks;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// The rows a reader needs before an excerpt that starts inside a table: the table's opening rows,
/// which name its period and columns, and the nearest heading above the excerpt. Keep one instance
/// per document and answer, so rows already printed for one excerpt are named, not printed again,
/// for the next.
/// </summary>
/// <param name="lines">The document's normalized text, line by line.</param>
public sealed class TableOpeningNotes(IReadOnlyList<string> lines)
{
    // How far a stored start line may stand from the passage's real one.
    private const int StartLineSlack = 100;

    // Fewer characters of cells than this could stand in many tables.
    private const int MinCellChars = 40;

    private static readonly Regex Markup = new(
        @"!\[[^\]]*\]\([^)]*\)|</?[A-Za-z][^>]*>|<[!?][^>]*>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant
    );

    private readonly Dictionary<int, DocumentTable> _tables = [];
    private readonly HashSet<int> _printed = [];
    private int[] _starts;

    /// <summary>
    /// The first line (1-based) of the table that holds the line, when that is another line; null
    /// when the line is outside a table or starts one.
    /// </summary>
    public static int? TableStartAbove(IReadOnlyList<string> lines, int lineNumber) =>
        DocumentTable.FirstRowOf(lines, lineNumber - 1) is { } first && first < lineNumber - 1
            ? first + 1
            : null;

    /// <summary>
    /// The note to print above an excerpt of <paramref name="chunk"/>, ending in a line break, or
    /// null when its first line is not inside a table or cannot be found in the document exactly.
    /// No row that reaches into <paramref name="otherParts"/>, places in the text that are about other funds, is printed.
    /// </summary>
    public string Above(
        Chunk chunk,
        PassageExcerpt excerpt,
        IReadOnlyList<(int Start, int End)> otherParts = null
    ) =>
        Locate(excerpt, chunk.StartLineNumber) is (var index, var cutMidLine)
            ? Above(index + 1, cutMidLine, otherParts)
            : null;

    /// <summary>
    /// The note to print above text that starts on the 1-based line, or null when that line is not
    /// inside a table. <paramref name="cutMidLine"/> says the text starts part-way through it.
    /// </summary>
    public string Above(
        int lineNumber,
        bool cutMidLine = false,
        IReadOnlyList<(int Start, int End)> otherParts = null
    )
    {
        var index = lineNumber - 1;
        if (DocumentTable.FirstRowOf(lines, index) is not { } firstRow)
            return null;
        if (firstRow == index && !cutMidLine)
            return null;

        if (!_tables.TryGetValue(firstRow, out var table))
            _tables[firstRow] = table = new DocumentTable(lines, firstRow);

        var (above, uncertain) = table.RowsAbove(index, cutMidLine);
        var rows = otherParts is { Count: > 0 }
            ? above.Where(row => !ReachesInto(otherParts, row)).ToList()
            : above;
        var unprinted = rows.Where(_printed.Add).ToList();

        var note = new StringBuilder();
        note.Append($"_Starts inside the table that begins on line {firstRow + 1}.");
        if (uncertain)
            note.Append(
                $" Header uncertain: the rows that name its period and columns could not be established, so read from line {firstRow + 1} with ReadDocumentLines."
            );
        if (rows.Count < above.Count)
            note.Append(
                $" Rows above this text that belong to another fund's part are left out; ReadDocumentLines shows them from line {firstRow + 1}."
            );
        if (unprinted.Count > 0)
            note.Append(
                rows.Count == unprinted.Count
                    ? " Its opening rows and the nearest headings above this text (one may cover only the rows right below it):"
                    : " Its opening rows are printed above; the nearest headings above this text (one may cover only the rows right below it):"
            );
        else if (rows.Count > 0)
            note.Append(" Its opening rows are printed above.");
        note.AppendLine("_");

        if (unprinted.Count > 0)
            AppendRows(note, unprinted, firstRow, index, cutMidLine);
        return note.ToString();
    }

    private void AppendRows(
        StringBuilder note,
        List<int> rows,
        int firstRow,
        int excerptRow,
        bool cutMidLine
    )
    {
        var next = firstRow;
        foreach (var row in rows)
        {
            AppendGap(note, next, row - 1);
            note.AppendLine(NumberedLine.Format(row + 1, lines[row].TrimEnd()));
            next = row + 1;
        }
        // The row an excerpt was cut in is shown in part, so its start is among what is left out.
        AppendGap(note, next, cutMidLine ? excerptRow : excerptRow - 1, endsMidLine: cutMidLine);
    }

    private void AppendGap(StringBuilder note, int from, int to, bool endsMidLine = false)
    {
        if (!Enumerable.Range(from, Math.Max(0, to - from + 1)).Any(HoldsText))
            return;
        var omitted = from == to ? $"line {from + 1}" : $"lines {from + 1}–{to + 1}";
        note.AppendLine(
            endsMidLine
                ? $"     … │ [{omitted} left out, up to where the text below starts]"
                : $"     … │ [{omitted} left out]"
        );
    }

    private bool ReachesInto(IReadOnlyList<(int Start, int End)> parts, int row)
    {
        if (_starts == null)
        {
            _starts = new int[lines.Count];
            for (var i = 1; i < lines.Count; i++)
                _starts[i] = _starts[i - 1] + lines[i - 1].Length + 1;
        }
        var start = _starts[row];
        var end = start + lines[row].Length;
        return parts.Any(part => part.Start < end && part.End > start);
    }

    private bool HoldsText(int index) => lines[index].Any(char.IsLetterOrDigit);

    // Chunks are cleaned copies of the text: markup gone, entities decoded, blank runs collapsed and
    // in older ones every line break too. So both sides are compared without white space, and the
    // text above a cut excerpt goes with it, which tells apart two tables with the same rows.
    private (int Index, bool CutMidLine)? Locate(PassageExcerpt excerpt, int startLineNumber)
    {
        if (startLineNumber <= 0 || startLineNumber > lines.Count)
            return null;
        var above = Squeeze(excerpt.TextAbove);
        var sought = above + Squeeze(excerpt.Text);
        if (sought.Length == above.Length)
            return null;

        var first = Math.Max(0, startLineNumber - 1 - StartLineSlack);
        var text = new StringBuilder();
        var starts = new List<int>();
        var expected = 0;
        var linesPastEnd = 0;
        for (var i = first; i < lines.Count && linesPastEnd <= StartLineSlack; i++)
        {
            if (i == startLineNumber - 1)
                expected = text.Length;
            starts.Add(text.Length);
            text.Append(Squeeze(WebUtility.HtmlDecode(Markup.Replace(lines[i], string.Empty))));
            if (i >= startLineNumber - 1 && text.Length - expected >= sought.Length)
                linesPastEnd++;
        }

        var searched = text.ToString();
        var match = NearestMatch(searched, sought, expected);
        var skipped = 0;
        if (match == null)
        {
            // A cut inside a tag or an entity leaves a scrap of it at either end of the chunk, which
            // the text here does not hold, so the cells between the outer pipes decide.
            skipped = Math.Max(0, sought.IndexOf('|'));
            var end = sought.LastIndexOf('|');
            if (end <= above.Length || end - skipped < MinCellChars)
                return null;
            match = NearestMatch(searched, sought[skipped..(end + 1)], expected);
        }
        if (match is not { } found)
            return null;

        var intoMatch = above.Length - skipped;
        var position = found + Math.Max(0, intoMatch);
        var line = starts.FindLastIndex(start => start <= position);
        // Every row opens with a pipe, so text ahead of one belongs to an earlier line, not found here.
        if (intoMatch < 0 && position == starts[line])
            return null;
        return (first + line, position > starts[line]);
    }

    // Two matches equally far from the stored start line leave the place open.
    private static int? NearestMatch(string text, string sought, int expected)
    {
        int? nearest = null;
        var tied = false;
        for (
            var at = text.IndexOf(sought, StringComparison.Ordinal);
            at >= 0;
            at = text.IndexOf(sought, at + 1, StringComparison.Ordinal)
        )
        {
            var distance = Math.Abs(at - expected);
            var best = nearest is { } known ? Math.Abs(known - expected) : int.MaxValue;
            tied = distance == best || (tied && distance > best);
            if (distance < best)
                nearest = at;
        }
        return tied ? null : nearest;
    }

    private static string Squeeze(string text) =>
        string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
}
