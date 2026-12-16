using System.Text;
using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>Reads the tables of a filing's Markdown, as any generation of the converter wrote them.</summary>
internal static class FilingTextTables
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
    private static readonly Regex CellBoundary = new(@"(?<!\\)\|", RegexOptions.Compiled);
    private static readonly Regex SeparatorCell = new(@"^:?-{3,}:?$", RegexOptions.Compiled);

    public static List<FilingTextTable> Read(string markdown, string exhibit = null)
    {
        var tables = new List<FilingTextTable>();
        var above = new List<string>();
        FilingTextTable current = null;

        foreach (var line in markdown.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
                continue;

            if (trimmed[0] != '|')
            {
                current = null;
                above.Add(Plain(trimmed));
                if (above.Count > LinesAboveKept)
                    above.RemoveAt(0);
                continue;
            }

            // Older text runs a table's last row into the next table's first one ("… || …"); an empty cell is
            // always written with a space, so a doubled bar is a row boundary.
            foreach (var row in trimmed.Split("||"))
            {
                var cells = CellBoundary.Split(row).Select(cell => cell.Trim()).ToList();
                var filled = cells.Where(cell => cell.Length > 0).ToList();
                if (filled.Count > 0 && filled.TrueForAll(SeparatorCell.IsMatch))
                {
                    // The row above a separator is a table's first; more rows before it are the previous table's.
                    if (current is { Rows.Count: > 1 })
                    {
                        var first = current.Rows[^1];
                        current.Rows.RemoveAt(current.Rows.Count - 1);
                        current = Start(tables, exhibit, above);
                        current.Rows.Add(first);
                    }
                    continue;
                }

                current ??= Start(tables, exhibit, above);
                current.Rows.Add(new FilingTextRow(cells.Select(Plain).ToList()));
            }
        }

        return tables;
    }

    /// <summary>The text as read: no images, link targets, tags, escapes or emphasis, one kind of dash and space.</summary>
    public static string Plain(string text)
    {
        text = Link.Replace(BareTarget.Replace(Image.Replace(text, " "), ""), "$1");
        text = Tag.Replace(text, " ");
        text = Escape.Replace(text, "$1").Replace("*", "");
        text = Dash.Replace(Currency.Replace(text, " "), "-");
        return Blank.Replace(text, " ").Trim();
    }

    /// <summary>The letters and digits of a text, which spacing, punctuation and case leave alone.</summary>
    public static string Key(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var key = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (char.IsLetterOrDigit(character))
                key.Append(char.ToLowerInvariant(character));
        }
        return key.ToString();
    }

    private static FilingTextTable Start(
        List<FilingTextTable> tables,
        string exhibit,
        List<string> above
    )
    {
        var table = new FilingTextTable
        {
            Exhibit = exhibit,
            Position = tables.Count + 1,
            Above = above.ToList(),
        };
        tables.Add(table);
        return table;
    }
}
