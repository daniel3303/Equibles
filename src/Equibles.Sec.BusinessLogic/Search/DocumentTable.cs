using System.Text.RegularExpressions;
using Equibles.Sec.BusinessLogic.Normalizers;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// One Markdown table of a document's normalized text: the rows that open it, which name its period
/// and columns, and the headings further down that start a new section. Rows are 0-based line indexes.
/// </summary>
internal sealed class DocumentTable
{
    private const int MaxOpeningRows = 8;
    private const int MaxOpeningChars = 800;
    private const int MaxHeadingChars = 400;

    // A longer single-cell row is a footnote or a paragraph, not a heading.
    private const int MaxLabelChars = 200;

    // How many rows without figures go with a heading, above it and below it.
    private const int HeadingReach = 2;

    // A year, a span of months or "quarter ended": what tells one stacked section from the next.
    private static readonly Regex Period = new(
        @"(?<!\d)(?:19|20)\d{2}(?!\d)|\b(?:three|six|nine|twelve)[ -]months?\b|\b(?:months?|weeks?|quarters?|years?)\b.*\bended\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    );

    private readonly IReadOnlyList<string> _lines;
    private readonly int _lastRow;
    private readonly int? _firstFigureRow;
    private readonly List<int> _opening = [];
    private readonly bool _openingCapped;
    private readonly HashSet<string> _openingTexts = [];

    // Rows without figures below the opening rows, and whether each is a label or starts a section.
    private readonly SortedDictionary<int, (bool IsLabel, bool StartsSection)> _textRows = [];

    public DocumentTable(IReadOnlyList<string> lines, int firstRow)
    {
        _lines = lines;
        FirstRow = firstRow;
        _lastRow = firstRow;
        while (
            _lastRow + 1 < lines.Count
            && IsRow(lines[_lastRow + 1])
            && !StartsTable(lines, _lastRow + 1)
        )
        {
            _lastRow++;
        }

        var chars = 0;
        for (var row = firstRow; row <= _lastRow; row++)
        {
            if (IsSeparator(lines[row]))
                continue;
            var cells = Cells(lines[row]);
            var filled = cells.Where(cell => cell.Length > 0).ToList();
            if (filled.Count == 0)
                continue;
            if (filled.Any(TableFigure.IsMatch))
            {
                _firstFigureRow ??= row;
                continue;
            }
            if (_firstFigureRow != null)
            {
                _textRows[row] = Classify(cells, filled, lines[row]);
                continue;
            }

            NamesColumns |= cells.Skip(1).Any(cell => cell.Length > 0);
            _openingTexts.Add(string.Join('|', filled));
            chars += lines[row].Length;
            _openingCapped |= _opening.Count == MaxOpeningRows || chars > MaxOpeningChars;
            if (!_openingCapped)
                _opening.Add(row);
            else
                FirstRowLeftOut ??= row;
        }
    }

    public int FirstRow { get; }

    private bool NamesColumns { get; }

    private int? FirstRowLeftOut { get; }

    /// <summary>
    /// The rows a reader who starts at <paramref name="row"/> has not seen: the opening rows above
    /// it, then the nearest label and the nearest start of a section. A row cut in its
    /// middle counts as not seen.
    /// </summary>
    public (IReadOnlyList<int> Rows, bool HeaderUncertain) RowsAbove(int row, bool cutMidRow)
    {
        bool Unseen(int candidate) => candidate < row || (cutMidRow && candidate == row);

        var rows = new SortedSet<int>(_opening.Where(Unseen));
        var openingCapped = FirstRowLeftOut is { } leftOut && Unseen(leftOut);
        var openingNamesColumns = _opening.Count > 0 && NamesColumns;
        var uncertain = openingCapped || (_firstFigureRow <= row && !openingNamesColumns);

        var chars = 0;
        foreach (var part in NearestHeadings(Unseen).Where(part => !rows.Contains(part)))
        {
            chars += _lines[part].Length;
            if (chars <= MaxHeadingChars)
                rows.Add(part);
            else
                uncertain = true;
        }
        return (rows.ToList(), uncertain);
    }

    private IEnumerable<int> NearestHeadings(Func<int, bool> unseen)
    {
        var above = _textRows.Where(textRow => unseen(textRow.Key)).Reverse().ToList();
        var label = above.Where(textRow => textRow.Value.IsLabel).Take(1);
        var section = above.Where(textRow => textRow.Value.StartsSection).Take(1);
        return label
            .Concat(section)
            .SelectMany(heading => WithNeighbours(heading.Key))
            .Where(unseen)
            .Distinct()
            .ToList();
    }

    // The heading first, so a cap drops its neighbours before it. A stacked header is often two rows:
    // the period, then the years.
    private IEnumerable<int> WithNeighbours(int heading)
    {
        yield return heading;
        foreach (var step in new[] { -1, 1 })
        {
            for (var offset = 1; offset <= HeadingReach; offset++)
            {
                var row = heading + step * offset;
                if (!_textRows.ContainsKey(row))
                    break;
                yield return row;
            }
        }
    }

    private (bool IsLabel, bool StartsSection) Classify(
        List<string> cells,
        List<string> filled,
        string line
    )
    {
        // A label set in every column is one label.
        var isLabel =
            line.Length <= MaxLabelChars
            && filled.Distinct().Count() == 1
            && filled[0].Any(char.IsLetterOrDigit);
        // Column heads set again further down head a new section, whether or not they name a period.
        var startsSection = isLabel
            ? Period.IsMatch(filled[0])
            : _openingTexts.Contains(string.Join('|', filled))
                || cells.Skip(1).Count(cell => Period.IsMatch(cell)) >= 2;
        return (isLabel, startsSection);
    }

    /// <summary>
    /// The first row of the table that holds the line, or null when the line is not in a table.
    /// Filing text can set two tables without a blank line between them, so a separator row ends the
    /// search as well as a line that is no row.
    /// </summary>
    public static int? FirstRowOf(IReadOnlyList<string> lines, int index)
    {
        if (index < 0 || index >= lines.Count || !IsRow(lines[index]))
            return null;
        var row = index;
        while (!StartsTable(lines, row))
        {
            row--;
        }
        return row;
    }

    private static bool StartsTable(IReadOnlyList<string> lines, int row)
    {
        if (row == 0 || !IsRow(lines[row - 1]))
            return true;
        return !IsSeparator(lines[row]) && row + 1 < lines.Count && IsSeparator(lines[row + 1]);
    }

    private static bool IsRow(string line) => line.AsSpan().TrimStart().StartsWith("|");

    private static bool IsSeparator(string line) =>
        line.AsSpan().TrimStart().StartsWith("|")
        && line.AsSpan().IndexOfAnyExcept("|-: \t\r") < 0
        && line.Contains("---", StringComparison.Ordinal);

    // Emphasis marks and zero-width padding are dressing, so a bold figure is a figure still.
    private static List<string> Cells(string line)
    {
        var row = line.Trim();
        row = row[1..];
        if (row.EndsWith('|'))
            row = row[..^1];
        return row.Split('|').Select(cell => cell.Trim(CellDressing)).ToList();
    }

    private static readonly char[] CellDressing =
    [
        ' ',
        '\t',
        '\r',
        '\u00A0',
        '\u200B',
        '\uFEFF',
        '*',
        '_',
    ];
}
