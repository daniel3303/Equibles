using System.Net;
using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>The tables and prose lines of a filing's Markdown, as any generation of the converter wrote them.</summary>
internal sealed class FilingText
{
    private const int LinesAboveKept = 4;

    private static readonly Regex Image = new(@"!\[[^\]]*\]\([^)\s]*\)", RegexOptions.Compiled);
    private static readonly Regex Link = new(@"\[([^\]]*)\]\([^)\s]*\)", RegexOptions.Compiled);

    // A link without text was once written as its bare target, between the pieces of a split link.
    private static readonly Regex BareTarget = new(
        @"(?<=\))[^\s()\[\]|]+\.html?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );
    private static readonly Regex Tag = new(@"</?[a-zA-Z][^>]*>", RegexOptions.Compiled);
    private static readonly Regex Escape = new(@"\\([^\w\s])", RegexOptions.Compiled);
    private static readonly Regex Blank = new(@"[\s\u200B\uFEFF]+", RegexOptions.Compiled);
    private static readonly Regex Dash = new(@"[‐‑‒–—―−]", RegexOptions.Compiled);

    // Earlier converters folded a currency into a note under the table, its code in a heading included.
    private static readonly Regex Currency = new(@"\bUSD\b", RegexOptions.Compiled);
    private static readonly Regex CurrencyNote = new(
        @"^\*?All values are in [^.]+\.\*?$",
        RegexOptions.Compiled
    );
    private static readonly Regex CellBoundary = new(@"(?<!\\)\|", RegexOptions.Compiled);
    private static readonly Regex SeparatorCell = new(@"^:?-{3,}:?$", RegexOptions.Compiled);

    // What starts a line of its own; any other line right under a prose line is the rest of it, wrapped.
    private static readonly Regex Opener = new(
        @"^(#+|[-+•▪·●◦]|\*|\d+\\?[.)])\s",
        RegexOptions.Compiled
    );

    private readonly List<FilingTextTable> _tables = [];
    private readonly List<FilingTextRow> _lines = [];
    private readonly List<FilingTextRow> _all = [];

    public FilingText(string markdown, string exhibit = null)
    {
        var above = new List<FilingTextRow>();
        FilingTextTable current = null;
        var afterEmptyRow = false;

        foreach (var line in Lines(markdown))
        {
            if (line[0] != '|')
            {
                current = null;
                var row = new FilingTextRow([Plain(line)]);
                if (row.Text.Length == 0)
                    continue;
                _lines.Add(row);
                _all.Add(row);
                above.Add(row);
                if (above.Count > LinesAboveKept)
                    above.RemoveAt(0);
                continue;
            }

            // Older text runs a table's last row into the next table's first one ("… || …"); an empty cell is
            // always written with a space, so a doubled bar is a row boundary.
            foreach (
                var cells in line.Split("||")
                    .Select(
                        (row, i) =>
                            // Nothing stands before a row's first bar, which the doubled one took from a later row.
                            CellBoundary
                                .Split(i == 0 ? row : $"|{row}")
                                .Select(cell => cell.Trim())
                                .ToList()
                    )
            )
            {
                var filled = cells.Where(cell => cell.Length > 0).ToList();
                if (filled.Count > 0 && filled.TrueForAll(SeparatorCell.IsMatch))
                {
                    // The row above a separator is a table's first; more rows before it are the previous table's.
                    if (current is { Rows.Count: > 0 } && afterEmptyRow)
                        current = Start(exhibit, above);
                    else if (current is { Rows.Count: > 1 })
                    {
                        var first = current.Rows[^1];
                        current.Rows.RemoveAt(current.Rows.Count - 1);
                        current = Start(exhibit, above);
                        current.Rows.Add(first);
                    }
                    continue;
                }

                current ??= Start(exhibit, above);
                var row = new FilingTextRow(
                    cells.Where(cell => !SeparatorCell.IsMatch(cell)).Select(Plain).ToList()
                );
                afterEmptyRow = row.Text.Length == 0;
                if (afterEmptyRow)
                    continue;
                current.Rows.Add(row);
                _all.Add(row);
            }
        }

        _tables.RemoveAll(table =>
            table.Rows.Count == 0 || (table.Rows.Count == 1 && table.Rows[0].IsPageNumber)
        );
    }

    public IReadOnlyList<FilingTextTable> Tables => _tables;

    /// <summary>The prose lines.</summary>
    public IReadOnlyList<FilingTextRow> Prose => _lines;

    /// <summary>Every prose line and table row in order.</summary>
    public IReadOnlyList<FilingTextRow> All => _all;

    private static IEnumerable<string> Lines(string markdown)
    {
        var lines = markdown.Split('\n').Select(line => line.Trim()).Append(string.Empty).ToList();
        string prose = null;
        foreach (var (line, next) in lines.Zip(lines.Skip(1)))
        {
            var isProse = line.Length > 0 && line[0] != '|' && !CurrencyNote.IsMatch(line);
            // A page's number ends the page's last paragraph without being part of it.
            var endsPage = next.Length == 0 && FilingTextRow.PageNumber.IsMatch(line);
            if (isProse && prose != null && !Opener.IsMatch(line) && !endsPage)
            {
                prose = $"{prose} {line}";
                continue;
            }
            if (prose != null)
                yield return prose;
            prose = isProse && !endsPage ? line : null;
            if (line.Length > 0 && line[0] == '|')
                yield return line;
        }
        if (prose != null)
            yield return prose;
    }

    private FilingTextTable Start(string exhibit, List<FilingTextRow> above)
    {
        var table = new FilingTextTable
        {
            Exhibit = exhibit,
            Position = _tables.Count + 1,
            Above = above.ToList(),
        };
        // What stands above one table says nothing about the next.
        above.Clear();
        _tables.Add(table);
        return table;
    }

    /// <summary>The text as read: no images, link targets, tags, escapes or emphasis, one kind of dash and space.</summary>
    private static string Plain(string text)
    {
        text = Link.Replace(BareTarget.Replace(Image.Replace(text, " "), ""), "$1");
        text = WebUtility.HtmlDecode(Tag.Replace(text, " "));
        text = Escape.Replace(text, "$1").Replace("*", "");
        text = Dash.Replace(Currency.Replace(text, " "), "-");
        return Blank.Replace(text, " ").Trim();
    }
}
