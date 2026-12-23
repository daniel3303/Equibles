namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>
/// Whether a new text still holds what the stored one has outside the tables' layout: its prose, line by line, and
/// every figure as often. The detector matches tables; here nothing is matched, only counted.
/// </summary>
internal static class FilingTextPreservation
{
    /// <summary>The first stored line of prose the new text does not hold, or null.</summary>
    public static string LostLine(FilingText stored, FilingText rebuilt, IEnumerable<string> titles)
    {
        var storedKeys = new TokenCounts(stored.Prose.Select(line => line.RowKey));
        var rebuiltKeys = new TokenCounts(rebuilt.All.Select(row => row.RowKey));
        // Converters break lines in other places, so the rest is looked for across them. What is found is blanked:
        // a line stored twice needs two places.
        var rest = rebuilt.All.Where(row => !storedKeys.Take(row.RowKey)).ToList();
        var text = string.Concat(rest.Select(row => row.RowKey));
        var words = $" {string.Join(' ', rest.Select(row => row.Text.Trim()))} ";
        var exempt = new TokenCounts(titles);

        foreach (var line in stored.Prose)
        {
            if (line.RowKey.Length == 0 || rebuiltKeys.Take(line.RowKey))
                continue;
            // Few letters stand inside other words, so a short line must be there as words of its own.
            var found =
                line.RowKey.Length < FilingTextPool.TellingKey && line.Text.Length > 0
                    ? Blank(ref words, line.Text)
                    : Blank(ref text, line.RowKey);
            if (!found && !exempt.Take(line.RowKey))
                return line.Cells[0];
        }
        return null;
    }

    private static bool Blank(ref string text, string part)
    {
        var at = text.IndexOf(part, StringComparison.Ordinal);
        if (at < 0)
            return false;
        text = string.Concat(text.AsSpan(0, at), " \n ", text.AsSpan(at + part.Length));
        return true;
    }

    /// <summary>The figures standing less often in the new text than in the stored one.</summary>
    public static List<string> LostFigures(
        FilingText stored,
        FilingText rebuilt,
        IEnumerable<string> titles
    )
    {
        var exempt = new TokenCounts(titles);
        var held = new TokenCounts(Figures(rebuilt.All));
        return Figures(stored.All.Where(row => !exempt.Take(row.RowKey)))
            .Where(figure => !held.Take(figure))
            .ToList();
    }

    /// <summary>
    /// The first figure the two texts hold in the same row under different column headings, or null. The new text and
    /// the detector's reading of the page come from one converter, so only the stored text can show that it put a
    /// figure into the wrong column.
    /// </summary>
    public static string MovedFigure(FilingText stored, FilingText rebuilt)
    {
        var rows = FilingTextComparison.PairedRows(rebuilt, stored);
        if (rows == null)
            return "The tables have too many rows to match.";

        var headings = new Dictionary<FilingTextTable, FilingColumnHeadings>();
        FilingColumnHeadings Of(FilingTextTable table) =>
            headings.TryGetValue(table, out var known)
                ? known
                : headings[table] = new FilingColumnHeadings(table);

        foreach (var (now, before) in rows)
        {
            var (row, partner) = (now.Table.Rows[now.Row], before.Table.Rows[before.Row]);
            if (!partner.IsData)
                continue;
            var left = row
                .Figures.Where(figure => figure.Column > Of(now.Table).LabelColumn(row))
                .ToList();
            var label = Of(before.Table).LabelColumn(partner);
            foreach (var figure in partner.Figures.Where(f => !f.IsNil && f.Column > label))
            {
                var own = Of(before.Table).Over(before.Row, figure.Column);
                var places = left.Where(place => place.Digits == figure.Digits)
                    .Select(place =>
                        (Figure: place, Over: Of(now.Table).Over(now.Row, place.Column))
                    )
                    .ToList();
                if (places.Count == 0)
                    continue;
                // A row can give one figure twice; either of the two may be the one that was lost.
                var same = places.FindIndex(place =>
                    !FilingColumnHeadings.Differ(Of(before.Table), own, Of(now.Table), place.Over)
                );
                if (same < 0)
                    return $"{partner.Label ?? partner.Cells[0]}: {figure} under {Names(own)}, in the new text under {Names(places[0].Over)}";
                left.Remove(places[same].Figure);
            }
        }
        return null;
    }

    private static string Names(List<FilingColumnHeadings.Heading> headings) =>
        headings.Count == 0
            ? "no heading"
            : $"\"{string.Join(" / ", headings.Select(heading => heading.Text))}\"";

    private static IEnumerable<string> Figures(IEnumerable<FilingTextRow> rows) =>
        rows.SelectMany(row =>
            row.Figures.Where(figure => !figure.IsNil)
                .Select(figure => figure.Token)
                .Concat(row.Notes)
        );
}
