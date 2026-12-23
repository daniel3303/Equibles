using System.Text.RegularExpressions;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>
/// One comparison of a filing's stored text with its original. Tables are matched first, then the rows inside each
/// pair of tables, then the rows left over anywhere, so a table stored as two is still whole. What a row or line has
/// and its partner lacks is a difference, in either direction; what has no partner is looked for once among the
/// other side's rows and lines that have none either.
/// </summary>
internal sealed class FilingTextComparison
{
    // Below this share of common row labels and figures two tables are different tables.
    private const double SameTable = 0.35;

    // A document's title was written above its first line, which some documents repeat.
    private const int OpeningLines = 2;

    private static readonly Regex ScaleNote = new(
        @"\b(?:(?<word>thousand|million|billion)s?\b|(?<word>000)['’]?s\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex ScaleToken = new(
        "^((thousand|million|billion)s?|000)$",
        RegexOptions.Compiled
    );

    private static readonly Regex PeriodToken = new(
        "^((19|20)[0-9]{2}|[1-4]q|q[1-4]|quarters?|months?|weeks?|days?|years?|annual|ended|ending|fiscal|fy"
            + "|jan(uary)?|feb(ruary)?|mar(ch)?|apr(il)?|may|june?|july?|aug(ust)?|sept?(ember)?|oct(ober)?"
            + "|nov(ember)?|dec(ember)?)$",
        RegexOptions.Compiled
    );

    // Numbers that are part of a name: "EX-99.1", "ex_991.htm", "Q3'25".
    private static readonly Regex Name = new(
        @"\bex(hibit)?[\s.-]*\d{1,3}(\.\d+)*\b|(?<![\p{L}\d])\p{L}[\p{L}\d\\_.'’-]*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private readonly IReadOnlyList<FilingText> _originals;
    private readonly FilingText _stored;
    private readonly List<(FilingTextTable Table, int Row)> _originalRows = [];
    private readonly List<(FilingTextTable Table, int Row)> _storedRows = [];
    private readonly Dictionary<FilingTextTable, FilingTextTable> _tablePartners = [];
    private readonly Dictionary<FilingTextRow, FilingTextRow> _partners = new(
        ReferenceEqualityComparer.Instance
    );
    private readonly HashSet<FilingTextRow> _takenRows = new(ReferenceEqualityComparer.Instance);
    private readonly List<FilingTableLossFinding> _findings = [];
    private readonly HashSet<FilingTextTable> _storedOnlyTables = [];
    private readonly Lazy<HashSet<string>> _originalKeys;
    private readonly Lazy<string> _originalText;
    private readonly Lazy<string> _storedText;
    private readonly List<FilingTextRow> _storedOnlyLines = [];
    private int _storedOnlyFigures;

    public FilingTextComparison(IReadOnlyList<FilingText> originals, FilingText stored)
    {
        _originals = originals;
        _stored = stored;
        foreach (var table in originals.SelectMany(text => text.Tables))
            _originalRows.AddRange(Enumerable.Range(0, table.Rows.Count).Select(i => (table, i)));
        foreach (var table in stored.Tables)
            _storedRows.AddRange(Enumerable.Range(0, table.Rows.Count).Select(i => (table, i)));
        _originalKeys = new(() =>
            originals.SelectMany(text => text.All).Select(row => row.RowKey).ToHashSet()
        );
        _originalText = new(() => Joined(originals.SelectMany(text => text.All)));
        _storedText = new(() => Joined(stored.All));
    }

    public FilingTableLossReport Report()
    {
        var tables = _originals.SelectMany(text => text.Tables).ToList();
        if (!PairRows(tables))
            return new FilingTableLossReport
            {
                Outcome = FilingTableLossOutcome.NotCompared,
                Reason = "The tables have too many rows to match.",
            };

        CompareHeadings();
        ComparePairedRows();
        CompareUnpairedRows();
        CompareScales(tables);

        return new FilingTableLossReport
        {
            Outcome = Outcome(),
            Tables = tables.Count(table => table.Rows.Exists(row => row.StatesAmount)),
            AffectedTables = _findings.Select(f => (f.Exhibit, f.Table)).Distinct().Count(),
            LostFigures = _findings
                .Where(f =>
                    f.Kind
                        is FilingTableLossKind.TableLost
                            or FilingTableLossKind.RowLost
                            or FilingTableLossKind.FiguresLost
                            or FilingTableLossKind.SignChanged
                )
                .Sum(f => f.Positions.Count),
            LostPeriods = Count(FilingTableLossKind.PeriodLost),
            LostHeadings = Count(FilingTableLossKind.HeadingLost),
            LostLabels = Count(FilingTableLossKind.LabelLost),
            LostScales = Count(FilingTableLossKind.ScaleLost),
            StoredOnlyTables = _storedOnlyTables.Count,
            StoredOnlyFigures = _storedOnlyFigures,
            StoredOnlyLines = _storedOnlyLines.Count,
            Findings = _findings,
        };
    }

    private int Count(FilingTableLossKind kind) => _findings.Count(f => f.Kind == kind);

    private FilingTableLossOutcome Outcome()
    {
        if (
            _findings.Exists(f =>
                f.Kind
                    is not (FilingTableLossKind.FiguresMoved or FilingTableLossKind.TableUnmatched)
            )
        )
            return FilingTableLossOutcome.Damaged;
        // An original without something the text holds is not its whole source, so it proves nothing complete.
        return
            _findings.Count + _storedOnlyTables.Count + _storedOnlyFigures + _storedOnlyLines.Count
            > 0
            ? FilingTableLossOutcome.Ambiguous
            : FilingTableLossOutcome.Clean;
    }

    private bool PairRows(List<FilingTextTable> tables)
    {
        var originalProfiles = tables.Select(table => new TableProfile(table)).ToList();
        var storedProfiles = _stored.Tables.Select(table => new TableProfile(table)).ToList();
        var tablePartners = OrderedMatch.Pair(
            tables.Count,
            _stored.Tables.Count,
            (left, right) =>
            {
                var likeness = originalProfiles[left].Likeness(storedProfiles[right]);
                return likeness < SameTable ? 0 : likeness * originalProfiles[left].Weight;
            }
        );
        for (var i = 0; i < tables.Count; i++)
        {
            if (tablePartners[i] < 0)
                continue;
            var stored = _stored.Tables[tablePartners[i]];
            _tablePartners[tables[i]] = stored;
            if (!PairRows(tables[i].Rows, stored.Rows, false))
                return false;
        }

        // A table stored as two, or two as one: the rest of its rows stand in another table.
        return PairRows(
            _originalRows.Select(Row).Where(row => !_partners.ContainsKey(row)).ToList(),
            _storedRows.Select(Row).Where(row => !_takenRows.Contains(row)).ToList(),
            true
        );
    }

    private bool PairRows(List<FilingTextRow> original, List<FilingTextRow> stored, bool strict)
    {
        var partners = FilingRowMatcher.Pair(original, stored, strict);
        if (partners == null)
            return false;
        for (var i = 0; i < partners.Length; i++)
        {
            if (partners[i] < 0)
                continue;
            _partners[original[i]] = stored[partners[i]];
            _takenRows.Add(stored[partners[i]]);
        }
        return true;
    }

    private static FilingTextRow Row((FilingTextTable Table, int Row) place) =>
        place.Table.Rows[place.Row];

    /// <summary>
    /// The rows above a table's first amount, compared as one: converters join and split them. A heading standing
    /// above the stored table counts only when the original does not have it there too.
    /// </summary>
    private void CompareHeadings()
    {
        foreach (var (table, stored) in _tablePartners)
        {
            var rows = table.Rows.Take(table.HeadingRows).ToList();
            var storedRows = stored.Rows.Take(StoredHeadingRows(table, stored)).ToList();
            var above = new TokenCounts(table.Above);
            var storedAbove = new TokenCounts(stored.Above);

            var lost = Lost(rows, storedRows);
            lost.Subtract(storedAbove.Without(above));
            foreach (var row in rows)
            {
                var cells = LostCells(row, lost);
                if (cells.Count > 0)
                    _findings.Add(HeadingFinding(table, row, cells));
            }

            _findings.AddRange(
                rows.Where(row =>
                        _partners.TryGetValue(row, out var partner) && InAnotherOrder(row, partner)
                    )
                    .Select(row =>
                        Finding(table, FilingTableLossKind.FiguresMoved, row) with
                        {
                            Lost = row.Cells,
                        }
                    )
            );

            var extra = Lost(storedRows, rows);
            extra.Subtract(above.Without(storedAbove));
            _storedOnlyLines.AddRange(storedRows.Where(row => LostCells(row, extra).Count > 0));
        }
    }

    // "2026 | 2025" over columns that read "2025 | 2026" in the original.
    private static bool InAnotherOrder(FilingTextRow row, FilingTextRow partner) =>
        !row.SameCells(partner)
        && row.CellKeys.Where(key => key != "")
            .Order(StringComparer.Ordinal)
            .SequenceEqual(partner.CellKeys.Where(key => key != "").Order(StringComparer.Ordinal));

    // Cells with the same letters and digits are the same, however their line breaks read.
    private static TokenCounts Lost(List<FilingTextRow> rows, List<FilingTextRow> others)
    {
        var lost = new TokenCounts(Cells(rows, others));
        lost.Subtract(new TokenCounts(Cells(others, rows)));
        return lost;
    }

    private static IEnumerable<FilingTextRow> Cells(
        List<FilingTextRow> rows,
        List<FilingTextRow> others
    )
    {
        var counts = new TokenCounts(others.SelectMany(row => row.CellKeys));
        return rows.SelectMany(row => row.Cells.Where((_, i) => !counts.Take(row.CellKeys[i])))
            .Select(cell => new FilingTextRow([cell]));
    }

    // Up to the stored partner of the first row below the headings; a lost "December 31, 2025" often stands again
    // in a row further down, which heads no column.
    private int StoredHeadingRows(FilingTextTable table, FilingTextTable stored)
    {
        var first = table
            .Rows.Skip(table.HeadingRows)
            .Where(_partners.ContainsKey)
            .Select(row => stored.Rows.IndexOf(_partners[row]))
            .FirstOrDefault(i => i >= 0, -1);
        return first < 0 ? stored.HeadingRows : first;
    }

    // The cells of a row holding lost words or figures, with those.
    private static List<(string Cell, List<string> Tokens)> LostCells(
        FilingTextRow row,
        TokenCounts lost
    ) =>
        lost.IsEmpty
            ? []
            : row
                .Cells.Select(cell => (cell, lost.Take(new FilingTextRow([cell]))))
                .Where(cell => cell.Item2.Count > 0)
                .ToList();

    private static FilingTableLossFinding HeadingFinding(
        FilingTextTable table,
        FilingTextRow row,
        List<(string Cell, List<string> Tokens)> cells
    )
    {
        // A bullet above the first row of amounts ("A $2.3 million decrease"), which names no column.
        var amounts = cells
            .Where(cell => FilingTextRow.GivesAmount(cell.Cell))
            .SelectMany(cell => cell.Tokens)
            .ToHashSet();
        var figures = Enumerable
            .Range(0, row.Figures.Count)
            .Where(i => amounts.Contains(row.Figures[i].Digits))
            .ToList();
        if (figures.Count > 0)
            return FiguresFinding(table, FilingTableLossKind.FiguresLost, row, figures);

        var tokens = cells.SelectMany(cell => cell.Tokens).ToList();
        var kind =
            tokens.Exists(ScaleToken.IsMatch) ? FilingTableLossKind.ScaleLost
            : tokens.Exists(PeriodToken.IsMatch) ? FilingTableLossKind.PeriodLost
            : FilingTableLossKind.HeadingLost;
        return Finding(table, kind, row) with { Lost = cells.Select(cell => cell.Cell).ToList() };
    }

    private void ComparePairedRows()
    {
        var columns = _tablePartners.ToDictionary(
            pair => pair.Key,
            pair => new FilingColumnMatch(pair.Key.Rows, _partners)
        );
        foreach (var (table, i) in _originalRows)
        {
            var row = table.Rows[i];
            if (i < table.HeadingRows || !_partners.TryGetValue(row, out var partner))
                continue;

            if (row.IsData)
                CompareFigures(table, row, partner);
            if (row.RowKey != partner.RowKey)
                CompareWords(table, row, partner);

            if (
                columns.TryGetValue(table, out var match)
                && match.Moved(row, partner) is { Count: > 0 } moved
            )
                _findings.Add(
                    Finding(table, FilingTableLossKind.FiguresMoved, row) with
                    {
                        Positions = moved.Select(position => position + 1).ToList(),
                        Lost = moved.Select(position => row.Figures[position].ToString()).ToList(),
                    }
                );
        }
    }

    private void CompareWords(FilingTextTable table, FilingTextRow row, FilingTextRow partner)
    {
        // In a row without amounts a year is one of the words.
        var lost = row.IsData ? new TokenCounts(row.Words) : new TokenCounts([row]);
        lost.Subtract(row.IsData ? new TokenCounts(partner.Words) : new TokenCounts([partner]));
        lost.Subtract(new TokenCounts(partner.Notes));
        if (LostCells(row, lost) is { Count: > 0 } cells)
            _findings.Add(
                row.IsData
                    ? Finding(table, FilingTableLossKind.LabelLost, row) with
                    {
                        Lost = cells.Select(cell => cell.Cell).ToList(),
                    }
                    : HeadingFinding(table, row, cells)
            );

        var extra = row.IsData ? new TokenCounts(partner.Words) : new TokenCounts([partner]);
        extra.Subtract(row.IsData ? new TokenCounts(row.Words) : new TokenCounts([row]));
        extra.Subtract(new TokenCounts(row.Notes));
        if (!extra.IsEmpty)
            _storedOnlyLines.Add(partner);
    }

    private void CompareFigures(FilingTextTable table, FilingTextRow row, FilingTextRow partner)
    {
        var held = OrderedMatch.Pair(
            row.Figures.Count,
            partner.Figures.Count,
            (left, right) =>
            {
                var (figure, other) = (row.Figures[left], partner.Figures[right]);
                return figure.Digits != other.Digits
                    ? 0
                    : 1
                        - (figure.Negative == other.Negative ? 0 : 0.1)
                        - (figure.Percent == other.Percent ? 0 : 0.1);
            }
        );
        // The same letters and digits: "June 302024" for "June 30, 2024" lost a line break, not a figure.
        var sameText = row.SameCells(partner);
        var left = partner
            .Figures.Where((_, i) => !held.Contains(i))
            .Select(f => f.Digits)
            .ToList();
        // A footnote mark the other converter wrote as a number.
        foreach (var note in row.Notes)
            left.Remove(note);
        var notes = partner.Notes.ToList();
        var lost = Enumerable
            .Range(0, held.Length)
            .Where(i =>
                held[i] < 0 && !row.Figures[i].IsNil && !notes.Remove(row.Figures[i].Digits)
            )
            .ToList();

        if (lost.Count > 0 && !sameText)
        {
            var other = left.ToList();
            if (lost.TrueForAll(i => other.Remove(row.Figures[i].Digits)))
            {
                _findings.Add(FiguresFinding(table, FilingTableLossKind.FiguresMoved, row, lost));
                left = other;
            }
            else
                _findings.Add(FiguresFinding(table, FilingTableLossKind.FiguresLost, row, lost));
        }
        if (!sameText)
            _storedOnlyFigures += left.Count(digits => digits != FilingFigure.Nil);

        var changed = Enumerable
            .Range(0, held.Length)
            .Where(i => held[i] >= 0)
            .Select(i => (Index: i, Figure: row.Figures[i], Other: partner.Figures[held[i]]))
            .ToList();
        var flipped = changed.Where(f => f.Figure.Negative != f.Other.Negative).ToList();
        if (flipped.Count > 0)
            _findings.Add(
                FiguresFinding(
                    table,
                    FilingTableLossKind.SignChanged,
                    row,
                    flipped.Select(f => f.Index).ToList()
                )
            );
        // "8% | 8%" was once written "8 | 8 | %", so a figure right before one with its sign has it too.
        var unitless = new List<int>();
        var signed = false;
        foreach (var f in changed.AsEnumerable().Reverse())
        {
            signed = f.Other.Percent || (signed && f.Figure.Percent);
            if (f.Figure.Percent && !signed)
                unitless.Add(f.Index);
        }
        if (unitless.Count > 0)
            _findings.Add(
                FiguresFinding(
                    table,
                    FilingTableLossKind.FiguresLost,
                    row,
                    unitless.Order().ToList()
                )
            );
    }

    private static FilingTableLossFinding FiguresFinding(
        FilingTextTable table,
        FilingTableLossKind kind,
        FilingTextRow row,
        List<int> figures
    ) =>
        Finding(table, kind, row) with
        {
            Positions = figures.Select(i => i + 1).ToList(),
            Lost = figures.Select(i => row.Figures[i].ToString()).ToList(),
        };

    private void CompareUnpairedRows()
    {
        var originalLines = Unpaired(_originals.SelectMany(text => text.Prose), _stored.Prose);
        var storedLines = Unpaired(_stored.Prose, _originals.SelectMany(text => text.Prose));
        var originalRows = _originalRows.Where(p => !_partners.ContainsKey(Row(p))).ToList();
        var storedRows = _storedRows.Where(p => !_takenRows.Contains(Row(p))).ToList();

        FindLostRows(originalRows, new(storedRows.Select(Row).Concat(storedLines)));

        var pool = new FilingTextPool(originalRows.Select(Row).Concat(originalLines));
        // Lines break in other places, so what counts of a line are its words and figures.
        var extra = new TokenCounts(storedLines.Concat(storedRows.Select(Row)));
        extra.Subtract(new TokenCounts(originalLines.Concat(originalRows.Select(Row))));
        var matched = _tablePartners.Values.ToHashSet();
        foreach (var (table, i) in storedRows)
        {
            var row = table.Rows[i];
            if (pool.Take(row))
                continue;
            if (!row.IsData)
            {
                // A heading repeated over the second part of a table is in the original once.
                if (!IsInOriginal(row) && extra.Take(row).Count > 0)
                    _storedOnlyLines.Add(row);
            }
            else if (matched.Contains(table))
                _storedOnlyFigures += row.Figures.Count(figure => !figure.IsNil);
            else
                _storedOnlyTables.Add(table);
        }

        var titles = new TokenCounts(Titles(_originals, _stored));
        _storedOnlyLines.AddRange(
            storedLines.Where(line =>
                !titles.Take(line.RowKey)
                && !pool.Take(line)
                && !IsInOriginal(line)
                && extra.Take(line).Count > 0
            )
        );
    }

    // As a line or row of its own, or within others when it is long enough to tell.
    private bool IsInOriginal(FilingTextRow row) =>
        _originalKeys.Value.Contains(row.RowKey)
        || (
            row.RowKey.Length >= FilingTextPool.TellingKey
            && _originalText.Value.Contains(row.RowKey, StringComparison.Ordinal)
        );

    /// <summary>
    /// The stored line right before the start of each of the original's documents, at most one for a document:
    /// earlier converters wrote its title there, which is no part of the page. A company's name opens a release and
    /// many of its tables, so only the place where the document itself starts counts. A line with figures is a
    /// title only when they are part of a name ("EX-99.1", "q2earnings.htm").
    /// </summary>
    internal static List<string> Titles(IReadOnlyList<FilingText> originals, FilingText stored)
    {
        var titles = new List<string>();
        var from = 0;
        foreach (var opening in originals.Select(text => text.All.Take(OpeningLines).ToList()))
        {
            var start = Start(stored.All, opening, from);
            if (start < 0)
                continue;
            if (
                start > from
                && stored.All[start - 1] is var line
                && !Name.Replace(string.Join(' ', line.Cells), "").Any(char.IsDigit)
            )
                titles.Add(line.RowKey);
            from = start + 1;
        }
        return titles;
    }

    // Where both opening lines follow each other, else the first place of either: the older text may lack one.
    private static int Start(
        IReadOnlyList<FilingTextRow> lines,
        List<FilingTextRow> opening,
        int from
    )
    {
        var places = Enumerable.Range(from, lines.Count - from).ToList();
        var whole = places.FindIndex(i =>
            opening.Count == OpeningLines
            && i + 1 < lines.Count
            && lines[i].RowKey == opening[0].RowKey
            && lines[i + 1].RowKey == opening[1].RowKey
        );
        return whole >= 0 ? from + whole
            : places.FindIndex(i => opening.Exists(line => line.RowKey == lines[i].RowKey))
                is >= 0
                    and var i
                ? from + i
            : -1;
    }

    /// <summary>The rows of the two texts that are the same row, or null when there are too many to match.</summary>
    internal static List<(
        (FilingTextTable Table, int Row) Original,
        (FilingTextTable Table, int Row) Stored
    )> PairedRows(FilingText original, FilingText stored)
    {
        var comparison = new FilingTextComparison([original], stored);
        if (!comparison.PairRows(original.Tables.ToList()))
            return null;
        var places = comparison._storedRows.ToDictionary(
            Row,
            place => place,
            ReferenceEqualityComparer.Instance
        );
        return comparison
            ._originalRows.Where(place => comparison._partners.ContainsKey(Row(place)))
            .Select(place => (place, places[comparison._partners[Row(place)]]))
            .ToList();
    }

    private void FindLostRows(
        List<(FilingTextTable Table, int Row)> unpaired,
        FilingTextPool storedPool
    )
    {
        var absent = unpaired.Where(place => !storedPool.Take(Row(place))).ToList();
        foreach (var group in absent.GroupBy(place => place.Table))
        {
            var table = group.Key;
            var partnered = _tablePartners.ContainsKey(table);
            // The headings of a matched table are compared as one already.
            var rows = group
                .Where(place => !partnered || place.Row >= table.HeadingRows)
                .Select(Row)
                .ToList();
            var data = rows.Where(row => row.IsData).ToList();
            if (!partnered && data.Count > 0 && data.Count == table.Rows.Count(row => row.IsData))
            {
                var figures = data.SelectMany(row => row.Figures).Where(f => !f.IsNil).ToList();
                var lost = Enumerable
                    .Range(0, figures.Count)
                    .Where(i => !storedPool.Take(figures[i]))
                    .ToList();
                _findings.Add(
                    Finding(
                        table,
                        lost.Count == 0
                            ? FilingTableLossKind.TableUnmatched
                            : FilingTableLossKind.TableLost
                    ) with
                    {
                        Positions = lost.Select(i => i + 1).ToList(),
                        Lost = lost.Select(i => figures[i].ToString()).ToList(),
                    }
                );
                continue;
            }

            foreach (var row in data)
                _findings.Add(
                    FiguresFinding(
                        table,
                        FilingTableLossKind.RowLost,
                        row,
                        Enumerable
                            .Range(0, row.Figures.Count)
                            .Where(i => !row.Figures[i].IsNil)
                            .ToList()
                    )
                );
            foreach (var row in rows.Where(row => !row.IsData))
                _findings.Add(HeadingFinding(table, row, LostCells(row, new TokenCounts([row]))));
        }
    }

    // The lines left when each is crossed out against an equal one of the other text.
    private static List<FilingTextRow> Unpaired(
        IEnumerable<FilingTextRow> lines,
        IEnumerable<FilingTextRow> others
    )
    {
        var counts = new TokenCounts(others.Select(line => line.RowKey));
        return lines.Where(line => !counts.Take(line.RowKey)).ToList();
    }

    // A note standing further from the table in the older text is still there for the reader, so it must be gone
    // from the whole text as well; the note of the table before says nothing about this one.
    private void CompareScales(List<FilingTextTable> tables)
    {
        foreach (var table in tables.Where(_tablePartners.ContainsKey))
        {
            var stored = _tablePartners[table];
            var gone = new TokenCounts(table.Above.Concat(table.Rows).SelectMany(Scales));
            gone.Subtract(new TokenCounts(stored.Above.Concat(stored.Rows).SelectMany(Scales)));
            var lost = table
                .Above.Where(line => Scales(line).Any(gone.Contains))
                .Where(line =>
                    Occurrences(_originalText.Value, line.RowKey)
                    > Occurrences(_storedText.Value, line.RowKey)
                )
                .SelectMany(line => line.Cells)
                .ToList();
            if (lost.Count > 0)
                _findings.Add(Finding(table, FilingTableLossKind.ScaleLost) with { Lost = lost });
        }
    }

    private static IEnumerable<string> Scales(FilingTextRow row) =>
        row
            .Cells.SelectMany(cell => ScaleNote.Matches(cell))
            .Select(match => match.Groups["word"].Value.ToLowerInvariant())
            .Select(word => word == "000" ? "thousand" : word);

    private static string Joined(IEnumerable<FilingTextRow> rows) =>
        string.Concat(rows.Select(row => row.RowKey));

    internal static bool NamesPeriod(string cell) =>
        new TokenCounts([new FilingTextRow([cell])]).Tokens.Any(PeriodToken.IsMatch);

    private static int Occurrences(string text, string line)
    {
        var count = 0;
        for (
            var at = text.IndexOf(line, StringComparison.Ordinal);
            at >= 0;
            at = text.IndexOf(line, at + line.Length, StringComparison.Ordinal)
        )
            count++;
        return count;
    }

    private static FilingTableLossFinding Finding(
        FilingTextTable table,
        FilingTableLossKind kind,
        FilingTextRow row = null
    ) =>
        new()
        {
            Kind = kind,
            Exhibit = table.Exhibit,
            Table = table.Position,
            TableHeading = table.Above.LastOrDefault()?.Cells[0],
            Row = row == null ? null : row.Label ?? string.Join(" | ", row.Cells),
        };

    /// <summary>What a table is recognised by: its row labels and its figures, however often each occurs.</summary>
    private sealed class TableProfile
    {
        private readonly Dictionary<string, int> _labels;
        private readonly Dictionary<string, int> _figures;
        private readonly int _labelCount;
        private readonly int _figureCount;

        public TableProfile(FilingTextTable table)
        {
            _labels = Count(table.Rows.Select(row => row.LabelKey).Where(label => label != ""));
            _figures = Count(
                table.Rows.SelectMany(row => row.Figures).Select(figure => figure.Digits)
            );
            _labelCount = _labels.Values.Sum();
            _figureCount = _figures.Values.Sum();
            Weight = 1 + Math.Log(1 + _figureCount);
        }

        public double Weight { get; }

        public double Likeness(TableProfile other) =>
            (
                2 * Overlap(_labels, other._labels, Math.Max(_labelCount, other._labelCount))
                + Overlap(_figures, other._figures, Math.Max(_figureCount, other._figureCount))
            ) / 3;

        private static Dictionary<string, int> Count(IEnumerable<string> items) =>
            items.GroupBy(item => item).ToDictionary(group => group.Key, group => group.Count());

        private static double Overlap(
            Dictionary<string, int> left,
            Dictionary<string, int> right,
            int total
        ) =>
            total == 0
                ? 0
                : left.Sum(item => Math.Min(item.Value, right.GetValueOrDefault(item.Key)))
                    / (double)total;
    }
}
