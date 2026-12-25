using System.Globalization;
using System.Text.RegularExpressions;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;

/// <summary>
/// One Markdown table of a stored earnings release: the header rows above its first data row,
/// and each data row as a label plus the numeric cells it states.
/// </summary>
public sealed partial class ReleaseTable
{
    private const int MinTableLines = 4;
    private const int MaxTitleLines = 5;
    private const int MaxTitleLength = 120;

    /// <summary>The short lines right above the table, which name whose figures it holds and on what basis.</summary>
    public IReadOnlyList<string> Titles { get; private init; } = [];

    public List<string[]> HeaderRows { get; } = [];
    public List<ReleaseTableRow> Rows { get; } = [];

    // Commas must group thousands: a footnote digit flattened into a cell ("127,2361") is no figure.
    [GeneratedRegex(@"^\(?-?\$?\s*\(?\s*((?:[0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)(?:\.[0-9]+)?)\s*\)?$")]
    private static partial Regex NumberPattern();

    // Stored Markdown escapes the punctuation of a cell: a loss reads "\(3.22\)".
    [GeneratedRegex(@"\\([^\w\s])")]
    private static partial Regex EscapePattern();

    [GeneratedRegex("[A-Za-z]{3}")]
    private static partial Regex WordPattern();

    public static List<ReleaseTable> ReadAll(string text)
    {
        var tables = new List<ReleaseTable>();
        var block = new List<(int Line, string[] Cells)>();
        var above = new List<string>();
        var lines = text.Split('\n');
        for (var i = 0; i <= lines.Length; i++)
        {
            var line = i < lines.Length ? lines[i] : string.Empty;
            if (line.TrimStart().StartsWith('|'))
            {
                var joint = JointBefore(line, i + 1 < lines.Length ? lines[i + 1] : string.Empty);
                if (joint > 0)
                {
                    block.Add((i + 1, CellsOf(line[..joint])));
                    Close();
                    line = line[joint..];
                }

                block.Add((i + 1, CellsOf(line)));
                continue;
            }

            Close();
            if (!string.IsNullOrWhiteSpace(line))
                above.Add(Clean(line));
        }

        return tables;

        void Close()
        {
            if (block.Count == 0)
                return;
            if (block.Count >= MinTableLines)
                tables.Add(FromBlock(block, Titles()));
            block.Clear();
            above.Clear();
        }

        List<string> Titles() =>
            [
                .. above
                    .AsEnumerable()
                    .Reverse()
                    .TakeWhile(title => title.Length <= MaxTitleLength)
                    .Take(MaxTitleLines),
            ];
    }

    private static string[] CellsOf(string line) => line.Trim().Trim('|').Split('|');

    // Stored text can run a table's last row into the next one's header ("| (unaudited) ||  | Three
    // Months Ended |"). The separator under the header tells how many cells are its own. Returns where
    // the header begins, or -1.
    private static int JointBefore(string line, string below)
    {
        var separator = CellsOf(below);
        if (!below.Contains("---") || !separator.All(IsSeparator))
            return -1;
        var joint = line.LastIndexOf("||", StringComparison.Ordinal);
        return
            joint > 0
            && CellsOf(line).Length != separator.Length
            && CellsOf(line[(joint + 1)..]).Length == separator.Length
            ? joint + 1
            : -1;
    }

    private static ReleaseTable FromBlock(
        List<(int Line, string[] Cells)> block,
        IReadOnlyList<string> titles
    )
    {
        var table = new ReleaseTable { Titles = titles };
        var headings = new List<string>();
        foreach (var (line, cells) in block)
        {
            if (cells.All(IsSeparator))
                continue;

            string label = null;
            var values = new Dictionary<int, decimal>();
            for (var i = 0; i < cells.Length; i++)
            {
                if (TryParseNumber(cells[i], out var value))
                    values[i] = value;
                else if (label == null && WordPattern().IsMatch(cells[i]))
                    label = Clean(cells[i]);
            }

            // A row of bare years is the header's year line, not figures.
            var bareYears =
                values.Count > 0
                && values.Values.All(v => v >= 1990 && v <= 2100 && v == decimal.Truncate(v));
            if (label != null && values.Count > 0 && !bareYears)
                table.Rows.Add(new ReleaseTableRow(label, values, cells, line, [.. headings]));
            else if (table.Rows.Count > 0 && label != null && values.Count == 0)
                headings.Add(label);
            else if (table.Rows.Count == 0)
                table.HeaderRows.Add(cells);
        }

        return table;
    }

    /// <summary>
    /// The header text over a column: per header row, the last non-empty cell at or left of the
    /// column, since a spanning header cell keeps only its first index in Markdown.
    /// </summary>
    public string HeaderOver(int column) => string.Join(' ', HeaderPartsOver(column));

    /// <summary>What <see cref="HeaderOver"/> joins: one text a header row, the lowest row last.</summary>
    public List<string> HeaderPartsOver(int column)
    {
        var parts = new List<string>();
        foreach (var cells in HeaderRows)
        {
            var text = string.Empty;
            for (var i = Math.Min(column, cells.Length - 1); i >= 0; i--)
            {
                var cell = Clean(cells[i]);
                if (cell.Length == 0)
                    continue;
                text = cell;
                break;
            }

            parts.Add(text);
        }

        return parts;
    }

    public static string Clean(string cell) =>
        EscapePattern()
            .Replace(cell, "$1")
            .Trim()
            .Replace("**", string.Empty)
            .Replace("\u200B", string.Empty)
            .Replace('—', '-')
            .Replace('–', '-')
            .Replace(' ', ' ')
            .Trim();

    public static bool HasDecimals(string cell) => Clean(cell).Contains('.');

    private static bool IsSeparator(string cell) => cell.All(c => c is '-' or ':' or ' ');

    private static bool TryParseNumber(string cell, out decimal value)
    {
        value = 0;
        var text = Clean(cell);
        if (text.Length == 0 || text is "$" or ")" or "%" or "-" || text.EndsWith('%'))
            return false;

        var match = NumberPattern().Match(text);
        if (!match.Success)
            return false;
        if (
            !decimal.TryParse(
                match.Groups[1].Value.Replace(",", string.Empty),
                NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var magnitude
            )
        )
            return false;

        var negative =
            text.StartsWith('(')
            || text.StartsWith('-')
            || text.StartsWith("$(", StringComparison.Ordinal)
            || text.StartsWith("$ (", StringComparison.Ordinal)
            || text.StartsWith("$-", StringComparison.Ordinal);
        value = negative ? -magnitude : magnitude;
        return true;
    }
}

public sealed record ReleaseTableRow(
    string Label,
    IReadOnlyDictionary<int, decimal> Values,
    string[] Cells,
    int Line,
    // The rows above that state a label and no figure, the nearest one last.
    IReadOnlyList<string> Headings = null
)
{
    /// <summary>The nearest of the rows above that name what follows, such as "Net loss per share:".</summary>
    public string Heading => Headings is { Count: > 0 } ? Headings[^1] : null;
}
