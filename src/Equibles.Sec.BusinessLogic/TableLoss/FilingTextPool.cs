namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>
/// The rows and lines of one text that have no partner in the other. What is found here is used up, so a second
/// occurrence needs a second place, and nothing is found across two lines.
/// </summary>
internal sealed class FilingTextPool
{
    // Letters and digits this long in a row are the same words; shorter ones ("change") stand inside others.
    public const int TellingKey = 16;

    private readonly List<(string Text, string Key)> _lines;

    public FilingTextPool(IEnumerable<FilingTextRow> lines) =>
        _lines = lines.Select(line => (line.Text, line.RowKey)).ToList();

    /// <summary>Whether a line holds the whole row, which is then taken out of it.</summary>
    public bool Take(FilingTextRow row)
    {
        var at = _lines.FindIndex(line => line.Key == row.RowKey);
        if (at >= 0)
        {
            _lines.RemoveAt(at);
            return true;
        }

        // One word or figure by itself is found in anything.
        if (row.Words.Count + row.Figures.Count > 1)
            at = _lines.FindIndex(line => line.Text.Contains(row.Text, StringComparison.Ordinal));
        if (at >= 0)
        {
            var (text, key) = _lines[at];
            _lines[at] = (Without(text, row.Text, " "), Without(key, row.RowKey, ""));
            return true;
        }

        if (row.RowKey.Length >= TellingKey)
            at = _lines.FindIndex(line => line.Key.Contains(row.RowKey, StringComparison.Ordinal));
        if (at < 0)
            return false;
        _lines[at] = (string.Empty, Without(_lines[at].Key, row.RowKey, ""));
        return true;
    }

    /// <summary>Takes one occurrence of a figure out of the lines.</summary>
    public bool Take(FilingFigure figure)
    {
        var text = $" {figure.Token} ";
        var at = _lines.FindIndex(line => line.Text.Contains(text, StringComparison.Ordinal));
        if (at < 0)
            return false;
        _lines[at] = (Without(_lines[at].Text, text, " "), _lines[at].Key);
        return true;
    }

    private static string Without(string line, string part, string between)
    {
        var start = line.IndexOf(part, StringComparison.Ordinal);
        return start < 0
            ? line
            : string.Concat(line.AsSpan(0, start), between, line.AsSpan(start + part.Length));
    }
}
