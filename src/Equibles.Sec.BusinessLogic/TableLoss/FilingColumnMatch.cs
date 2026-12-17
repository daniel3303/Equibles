namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>
/// Which stored cell each column of an original table went to, learnt from the rows whose figures are whole. An
/// amount with an empty cell beside it can stand under the wrong period though the row lacks nothing.
/// </summary>
internal sealed class FilingColumnMatch
{
    // Rows that must agree before a column counts as known.
    private const int Witnesses = 2;

    private readonly Dictionary<(int Original, int Stored), int> _seen = [];

    public FilingColumnMatch(
        IEnumerable<FilingTextRow> rows,
        Dictionary<FilingTextRow, FilingTextRow> partners
    )
    {
        var pairs = rows.Where(partners.ContainsKey)
            .Select(row => (Row: row, Partner: partners[row]))
            .Where(match => SameFigures(match.Row, match.Partner))
            .SelectMany(match => Columns(match.Row, match.Partner).Distinct());
        foreach (var pair in pairs)
            _seen[pair] = _seen.GetValueOrDefault(pair) + 1;
    }

    /// <summary>The figures that stand where other rows have another column's.</summary>
    public List<int> Moved(FilingTextRow row, FilingTextRow partner) =>
        !SameFigures(row, partner)
            ? []
            : Columns(row, partner)
                .Select((pair, i) => (pair, i))
                .Where(figure =>
                    _seen.GetValueOrDefault(figure.pair) < Witnesses
                    && _seen.Any(seen =>
                        seen.Value >= Witnesses
                        && seen.Key.Original == figure.pair.Original
                        && seen.Key.Stored != figure.pair.Stored
                    )
                    && _seen.Any(seen =>
                        seen.Value >= Witnesses
                        && seen.Key.Stored == figure.pair.Stored
                        && seen.Key.Original != figure.pair.Original
                    )
                )
                .Select(figure => figure.i)
                .ToList();

    private static bool SameFigures(FilingTextRow row, FilingTextRow partner) =>
        row.Figures.Select(f => f.Digits).SequenceEqual(partner.Figures.Select(f => f.Digits));

    private static IEnumerable<(int Original, int Stored)> Columns(
        FilingTextRow row,
        FilingTextRow partner
    ) => row.Figures.Zip(partner.Figures, (figure, other) => (figure.Column, other.Column));
}
