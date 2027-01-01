using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.Processing;

/// <summary>
/// Where a text may be cut without separating a table's figures from their labels. A filing's
/// tables are Markdown rows, one per line, or HTML the Markdown conversion could not express, often
/// on a single line. Cut points are ranked: rows of the outermost table first, then the cells of
/// such a row, then the rows and cells of a table nested inside a cell.
/// </summary>
internal sealed class TableCutPoints
{
    private static readonly Regex TableTag = new(
        @"<(?<close>/)?(?<name>table|tr|td|th)\b[^>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    private readonly string _text;
    private readonly List<(int Start, int End)> _tables = [];
    private readonly List<List<int>> _cutsByRank = [];

    // The number of HTML tables open from each position on.
    private readonly List<(int Position, int Depth)> _depths = [];

    // Where a table opens that the text never closes.
    private readonly HashSet<int> _neverClosed;

    public TableCutPoints(string text)
    {
        _text = text;
        _neverClosed = FindNeverClosed(text);
        var tag = TableTag.Match(text);
        var line = 0;
        while (line < text.Length)
        {
            var nextLine = LineAfter(line);
            if (text[line] == '|')
            {
                line = ReadMarkdownTable(line);
                while (tag.Success && tag.Index < line)
                    tag = tag.NextMatch();
                continue;
            }

            while (tag.Success && tag.Index < nextLine && !Opens(tag, "table"))
                tag = tag.NextMatch();
            if (!tag.Success || tag.Index >= nextLine)
            {
                line = nextLine;
                continue;
            }

            var end = ReadHtmlTable(ref tag);
            // Text that follows a table on its line belongs to no Markdown row.
            var endsMidLine = text[end - 1] != '\n';
            line =
                endsMidLine && !(tag.Success && tag.Index < LineAfter(end)) ? LineAfter(end) : end;
        }
    }

    /// <summary>The table the position is inside, or null when it stands before or after one.</summary>
    public (int Start, int End)? TableAt(int position)
    {
        var index = FirstAtOrAfter(_tables.Count, i => _tables[i].End, position + 1);
        return index < _tables.Count && _tables[index].Start < position ? _tables[index] : null;
    }

    /// <summary>
    /// The last cut point after <paramref name="after"/> and up to <paramref name="upTo"/>, taken
    /// from the highest rank that has one; null when a single cell fills the stretch.
    /// </summary>
    public int? Last(int after, int upTo)
    {
        foreach (var cuts in _cutsByRank)
        {
            var index = FirstAtOrAfter(cuts.Count, i => cuts[i], upTo + 1) - 1;
            if (index >= 0 && cuts[index] > after)
                return cuts[index];
        }
        return null;
    }

    /// <summary>
    /// The first cut point from <paramref name="from"/> up to <paramref name="upTo"/>, taken from
    /// the highest rank that has one.
    /// </summary>
    public int? First(int from, int upTo)
    {
        foreach (var cuts in _cutsByRank)
        {
            var index = FirstAtOrAfter(cuts.Count, i => cuts[i], from);
            if (index < cuts.Count && cuts[index] <= upTo)
                return cuts[index];
        }
        return null;
    }

    /// <summary>How many HTML tables are open where a piece starts.</summary>
    public int DepthAt(int position)
    {
        var index = FirstAtOrAfter(_depths.Count, i => _depths[i].Position, position + 1) - 1;
        return index < 0 ? 0 : _depths[index].Depth;
    }

    // Every line that opens with a pipe is a row, as the Markdown converter writes one.
    private int ReadMarkdownTable(int start)
    {
        var row = start;
        while (row < _text.Length && _text[row] == '|')
        {
            AddCut(0, row);
            var next = LineAfter(row);
            var rowEnd = _text.AsSpan(row, next - row).TrimEnd().Length + row;
            for (var i = row + 1; i < rowEnd - 1; i++)
            {
                if (_text[i] == '|' && _text[i - 1] != '\\')
                    AddCut(1, i);
            }
            row = next;
        }
        AddCut(0, row);
        _tables.Add((start, row));
        return row;
    }

    // A table the text never closes ends with the line it opens on, where the stored tables end too.
    // Read to the end of the text, it would take every later table's rows for its own.
    private int ReadHtmlTable(ref Match tag)
    {
        var start = tag.Index;
        var end = _neverClosed.Contains(start) ? LineAfter(start) : _text.Length;
        var neverClosed = 0;
        // Per open table: whether it has a row yet, and whether that row has a cell yet.
        var open = new Stack<(bool HasRow, bool HasCell)>();
        for (; tag.Success; tag = tag.NextMatch())
        {
            // A table inside it that does close is read to its own end.
            if (tag.Index >= end && open.Count == neverClosed)
                break;
            // A tag may itself run over the line break, and the table never ends inside one.
            if (tag.Index + tag.Length > end)
                end = LineAfter(tag.Index + tag.Length - 1);
            if (Opens(tag, "table"))
            {
                if (_neverClosed.Contains(tag.Index))
                    neverClosed++;
                AddCut(open.Count * 2, tag.Index);
                open.Push((false, false));
                _depths.Add((tag.Index + tag.Length, open.Count));
            }
            else if (Opens(tag, "tr"))
            {
                // The first row takes its table's opening tag with it.
                if (open.Pop().HasRow)
                    AddCut(open.Count * 2, tag.Index);
                open.Push((true, false));
            }
            else if (Opens(tag, "td") || Opens(tag, "th"))
            {
                if (open.Pop().HasCell)
                    AddCut((open.Count * 2) + 1, tag.Index);
                open.Push((true, true));
            }
            else if (Closes(tag, "table"))
            {
                open.Pop();
                AddCut(open.Count * 2, tag.Index + tag.Length);
                _depths.Add((tag.Index + tag.Length, open.Count));
                if (open.Count == 0)
                {
                    end = tag.Index + tag.Length;
                    tag = tag.NextMatch();
                    break;
                }
            }
        }
        if (open.Count > 0)
        {
            AddCut(0, end);
            _depths.Add((end, 0));
        }
        _tables.Add((start, end));
        return end;
    }

    private static HashSet<int> FindNeverClosed(string text)
    {
        var open = new Stack<int>();
        for (var tag = TableTag.Match(text); tag.Success; tag = tag.NextMatch())
        {
            if (Opens(tag, "table"))
                open.Push(tag.Index);
            else if (Closes(tag, "table"))
                open.TryPop(out _);
        }
        return [.. open];
    }

    private void AddCut(int rank, int position)
    {
        while (_cutsByRank.Count <= rank)
            _cutsByRank.Add([]);
        _cutsByRank[rank].Add(position);
    }

    private int LineAfter(int position)
    {
        var lineBreak = position < _text.Length ? _text.IndexOf('\n', position) : -1;
        return lineBreak < 0 ? _text.Length : lineBreak + 1;
    }

    private static bool Opens(Match tag, string name) =>
        !tag.Groups["close"].Success && Named(tag, name);

    private static bool Closes(Match tag, string name) =>
        tag.Groups["close"].Success && Named(tag, name);

    private static bool Named(Match tag, string name) =>
        tag.Groups["name"].ValueSpan.Equals(name, StringComparison.OrdinalIgnoreCase);

    // The index of the first of count ascending values that is at least the bound.
    internal static int FirstAtOrAfter(int count, Func<int, int> valueAt, int bound)
    {
        var low = 0;
        var high = count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (valueAt(middle) < bound)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }
}
