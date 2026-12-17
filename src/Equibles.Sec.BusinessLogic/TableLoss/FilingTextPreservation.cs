using System.Text;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>
/// Whether a new text still holds what the stored one has outside the tables' layout: its prose, line by line, and
/// every figure as often. The detector matches tables; here nothing is matched, only counted.
/// </summary>
internal static class FilingTextPreservation
{
    /// <summary>The first stored line of prose the new text does not hold, or null.</summary>
    public static string LostLine(FilingText stored, FilingText rebuilt, HashSet<string> titles)
    {
        var storedKeys = new TokenCounts(stored.Prose.Select(line => line.RowKey));
        var rebuiltKeys = new TokenCounts(rebuilt.All.Select(row => row.RowKey));
        // Converters break lines in other places, so the rest is looked for across them. What is found is blanked:
        // a line stored twice needs two places.
        var rest = new StringBuilder();
        foreach (var row in rebuilt.All.Where(row => !storedKeys.Take(row.RowKey)))
            rest.Append(row.RowKey);
        var text = rest.ToString();

        foreach (var line in stored.Prose)
        {
            if (line.RowKey.Length == 0 || rebuiltKeys.Take(line.RowKey))
                continue;
            var at = text.IndexOf(line.RowKey, StringComparison.Ordinal);
            if (at >= 0)
                text = string.Concat(
                    text.AsSpan(0, at),
                    "\n",
                    text.AsSpan(at + line.RowKey.Length)
                );
            else if (!titles.Contains(line.RowKey))
                return line.Cells[0];
        }
        return null;
    }

    /// <summary>The figures standing less often in the new text than in the stored one.</summary>
    public static List<string> LostFigures(
        FilingText stored,
        FilingText rebuilt,
        HashSet<string> titles
    )
    {
        var held = new TokenCounts(Figures(rebuilt.All));
        return Figures(stored.All.Where(row => !titles.Contains(row.RowKey)))
            .Where(figure => !held.Take(figure))
            .ToList();
    }

    private static IEnumerable<string> Figures(IEnumerable<FilingTextRow> rows) =>
        rows.SelectMany(row =>
            row.Figures.Where(figure => !figure.IsNil)
                .Select(figure => figure.Token)
                .Concat(row.Notes)
        );
}
