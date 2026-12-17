namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>The headings over the columns of one table: the rows without figures that name more than the rows.</summary>
internal sealed class FilingColumnHeadings
{
    private readonly FilingTextTable _table;
    private readonly TokenCounts _counts;
    private readonly int _labelColumn;
    private readonly int _firstData;

    public FilingColumnHeadings(FilingTextTable table)
    {
        _table = table;
        _firstData = table.Rows.TakeWhile(row => !row.IsData).Count();
        _labelColumn = table
            .Rows.Where(row => row.IsData && row.LabelColumn > 0)
            .Select(row => row.LabelColumn)
            .DefaultIfEmpty()
            .Min();
        _counts = new(
            table
                .Rows.Where(IsHeading)
                .SelectMany(row => row.Cells.Where((_, i) => row.CellColumns[i] > _labelColumn))
                .Select(Key)
        );
    }

    /// <summary>The column of a row's name, or where the other rows have theirs when the row lost its own.</summary>
    public int LabelColumn(FilingTextRow row) =>
        row.LabelColumn > 0 ? row.LabelColumn : _labelColumn;

    // Below the first figures a row with a name of its own is an entry in words ("Net loss margin | n/m | n/m"),
    // unless it names periods.
    private bool IsHeading(FilingTextRow row, int index) =>
        !row.IsData
        && (
            index < _firstData
            || row.CellColumns[0] > _labelColumn
            || row.Cells.Skip(1).Any(FilingTextComparison.NamesPeriod)
        );

    /// <summary>
    /// What stands over a figure in each heading row above it. Converters write a heading into the first column it
    /// spans, so a column without one of its own reads the nearest to its left.
    /// </summary>
    public List<Heading> Over(int row, int column)
    {
        var label = LabelColumn(_table.Rows[row]);
        var headings = new List<Heading>();
        foreach (var heading in _table.Rows.Take(row).Where(IsHeading))
        {
            var at = heading.CellColumns.Count(cell => cell <= column) - 1;
            if (
                at >= 0
                && heading.CellColumns[at] > label
                && Key(heading.Cells[at]) is { Length: > 0 } key
            )
                headings.Add(new(key, heading.Cells[at], heading.CellColumns[at] == column));
        }
        return headings;
    }

    /// <summary>
    /// Whether a figure under <paramref name="own"/> stands under other headings in the other text. Only headings
    /// the stored table still has can tell: where one was lost, the figure falls under its left neighbour's.
    /// </summary>
    public static bool Differ(
        FilingColumnHeadings stored,
        List<Heading> own,
        FilingColumnHeadings rebuilt,
        List<Heading> other
    )
    {
        if (own.Count == 0)
            return false;

        bool IsWhole(Heading heading) =>
            rebuilt._counts.Count(heading.Key) is > 0 and var count
            && stored._counts.Count(heading.Key) >= count;

        var someLost = !other.TrueForAll(IsWhole);
        var expected = other.Where(IsWhole).Select(heading => heading.Key).ToList();
        var at = 0;
        foreach (var heading in own.Where(IsWhole))
        {
            if (at < expected.Count && expected[at] == heading.Key)
                at++;
            else if (heading.IsOwn || !someLost)
                return true;
        }
        if (at < expected.Count)
            return true;

        // A heading the two write differently: joined with another, or without the part that was lost.
        var words = new FilingTextRow(other.Select(heading => heading.Text).ToList());
        var held = words.Words.Concat(words.Figures.Select(figure => figure.Digits)).ToHashSet();
        return own.Exists(heading =>
            !IsWhole(heading)
            && (heading.IsOwn || !someLost)
            && !words.RowKey.Contains(new FilingTextRow([heading.Text]).RowKey)
            && !new TokenCounts([new FilingTextRow([heading.Text])]).Tokens.All(held.Contains)
        );
    }

    // "$ Change" and "% Change" are two columns. A bare number is the figure of a row that lost its name.
    private static string Key(string cell)
    {
        if (!cell.Any(char.IsLetter) && !FilingTextRow.IsDate(cell))
            return string.Empty;
        var key = new FilingTextRow([cell]).CellKeys[0];
        return key.Length > 0 && cell.Contains('%') ? $"{key}%" : key;
    }

    /// <param name="IsOwn">Whether it stands in the figure's own column rather than in one to its left.</param>
    internal readonly record struct Heading(string Key, string Text, bool IsOwn);
}
