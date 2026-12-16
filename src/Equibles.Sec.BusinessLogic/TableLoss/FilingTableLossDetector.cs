using System.Text;
using System.Text.RegularExpressions;
using Equibles.Core.AutoWiring;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>
/// Finds the table figures, rows, columns and headings a filing's stored text lost against its retained as-filed
/// page. The page is read through today's converter; the stored text may come from any earlier one, so spacing,
/// escapes, joined or split currency cells and lost line breaks are never a difference.
/// </summary>
[Service]
public class FilingTableLossDetector
{
    /// <summary>Bump after a change that can alter an outcome, so recorded filings are compared again.</summary>
    public const int Version = 1;

    // Below this share of common row labels and figures two tables are different tables.
    private const double SameTable = 0.35;

    private static readonly Regex ScaleWord = new(
        @"\b(thousand|million|billion)s\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private static readonly Regex Amount = new(
        @"^[^\p{L}]*([$€£¥][^\p{L}]*\d|\d[^\p{L}]*%|\d,\d{3}|^\W*\d+\.\d+\W*$)[^\p{L}]*$",
        RegexOptions.Compiled
    );

    private readonly ISecDocumentHtmlNormalizer _normalizer;
    private readonly ISecDocumentHtmlToMarkdownConverter _converter;

    public FilingTableLossDetector(
        ISecDocumentHtmlNormalizer normalizer,
        ISecDocumentHtmlToMarkdownConverter converter
    )
    {
        _normalizer = normalizer;
        _converter = converter;
    }

    public FilingTableLossReport Compare(string storedText, string originalHtml)
    {
        var original = new List<FilingTextTable>();
        var layouts = new List<FilingTextTable>();
        var originalKey = new StringBuilder();
        foreach (var (exhibit, html) in FilingOriginalSections.Split(originalHtml))
        {
            var text = _converter.Convert(_normalizer.NormalizeFragment(html));
            foreach (var table in FilingTextTables.Read(text, exhibit))
                (table.Rows.Exists(StatesFigure) ? original : layouts).Add(table);
            originalKey.Append(DocumentKey(text));
        }
        return Compare(
            // Every stored table, as one that lost all its figures is still known by its labels.
            FilingTextTables.Read(storedText),
            DocumentKey(storedText),
            original,
            layouts,
            originalKey.ToString()
        );
    }

    private static string DocumentKey(string text) =>
        FilingTextTables.Key(FilingTextTables.Plain(text));

    private static FilingTableLossReport Compare(
        List<FilingTextTable> stored,
        string storedKey,
        List<FilingTextTable> original,
        List<FilingTextTable> layouts,
        string originalKey
    )
    {
        var storedProfiles = stored.Select(table => new TableProfile(table)).ToList();
        var originalProfiles = original.Select(table => new TableProfile(table)).ToList();
        var partners = OrderedMatch.Pair(
            original.Count,
            stored.Count,
            (left, right) =>
            {
                var likeness = originalProfiles[left].Likeness(storedProfiles[right]);
                return likeness < SameTable ? 0 : likeness * originalProfiles[left].Weight;
            }
        );

        var findings = new List<FilingTableLossFinding>();
        for (var i = 0; i < original.Count; i++)
        {
            findings.AddRange(
                partners[i] >= 0
                    ? CompareTable(original[i], originalKey, stored[partners[i]], storedKey)
                    : CompareUnmatched(original[i], stored, storedKey)
            );
        }

        findings.AddRange(layouts.SelectMany(table => CompareLayout(table, storedKey)));

        var taken = partners.Where(partner => partner >= 0).ToHashSet();
        var storedOnly = Enumerable
            .Range(0, stored.Count)
            .Count(i =>
                !taken.Contains(i)
                && stored[i].Rows.Exists(StatesFigure)
                && !originalProfiles.Any(profile =>
                    profile.Likeness(storedProfiles[i]) >= SameTable
                )
                && !IsWrittenIn(stored[i], originalKey)
            );

        return new FilingTableLossReport
        {
            Outcome = Outcome(findings, storedOnly),
            Tables = original.Count,
            AffectedTables = findings.Select(f => (f.Exhibit, f.Table)).Distinct().Count(),
            LostFigures = findings
                .Where(f => IsLoss(f.Kind) && f.Kind != FilingTableLossKind.HeadingLost)
                .Sum(f => f.Positions.Count),
            LostHeadings = findings.Count(f => f.Kind == FilingTableLossKind.HeadingLost),
            StoredOnlyTables = storedOnly,
            Findings = findings,
        };
    }

    private static FilingTableLossOutcome Outcome(
        List<FilingTableLossFinding> findings,
        int storedOnlyTables
    )
    {
        if (findings.Exists(finding => IsLoss(finding.Kind)))
            return FilingTableLossOutcome.Damaged;
        // An original without a table the text holds is not the whole source, so it proves nothing complete.
        return findings.Count > 0 || storedOnlyTables > 0
            ? FilingTableLossOutcome.Ambiguous
            : FilingTableLossOutcome.Clean;
    }

    private static bool IsLoss(FilingTableLossKind kind) =>
        kind is not (FilingTableLossKind.FiguresMoved or FilingTableLossKind.TableUnmatched);

    private static List<FilingTableLossFinding> CompareTable(
        FilingTextTable original,
        string originalDocumentKey,
        FilingTextTable stored,
        string storedDocumentKey
    )
    {
        var findings = new List<FilingTableLossFinding>();
        var headingRows = HeadingRows(original);
        var storedKey = string.Concat(stored.Rows.Select(row => row.Key));
        var originalHeading = string.Concat(original.Rows.Take(headingRows).Select(row => row.Key));
        // A lost "December 31, 2025" often stands again in a row further down, which heads no column.
        var storedHeading = string.Concat(
            stored.Rows.Take(HeadingRows(stored)).Select(row => row.Key)
        );
        var aboveKey = FilingTextTables.Key(string.Concat(stored.Above));
        var partners = OrderedMatch.Pair(
            original.Rows.Count,
            stored.Rows.Count,
            (left, right) => RowLikeness(original.Rows[left], stored.Rows[right])
        );

        for (var i = 0; i < original.Rows.Count; i++)
        {
            var row = original.Rows[i];
            var partner = partners[i] < 0 ? null : stored.Rows[partners[i]];
            // The same letters and digits in the same order, in one row or across several.
            var sameText =
                partner?.Key == row.Key
                || (
                    partner == null
                    && (i < headingRows ? storedHeading : storedKey).Contains(row.Key)
                );
            if (row.Figures.Count > 0 && !(partner == null && sameText))
            {
                var finding = CompareFigures(
                    original,
                    row,
                    partner,
                    // Above the first labelled amount, yet a row of amounts: one labelled by a date.
                    i < headingRows
                        && !row.Cells.Skip(1).Any(Amount.IsMatch),
                    sameText
                );
                if (finding != null)
                {
                    findings.Add(finding);
                    continue;
                }
            }
            if (sameText || i >= headingRows)
                continue;

            var lost = row
                .Cells.Where(cell => cell.Any(char.IsLetter))
                .Where(cell =>
                {
                    var key = FilingTextTables.Key(cell);
                    return Occurrences(originalHeading, key)
                        > Occurrences(storedHeading, key) + Occurrences(aboveKey, key);
                })
                .ToList();
            if (lost.Count > 0)
                findings.Add(
                    Finding(original, FilingTableLossKind.HeadingLost, row) with
                    {
                        Lost = lost,
                    }
                );
        }

        // A note standing further from the table in the older text is still there for the reader.
        var storedScales = Scales(stored).Select(scale => scale.Word).ToHashSet();
        var lostScales = Scales(original)
            .Where(scale => !storedScales.Contains(scale.Word))
            .Where(scale =>
                Occurrences(originalDocumentKey, scale.Key)
                > Occurrences(storedDocumentKey, scale.Key)
            )
            .Select(scale => scale.Word)
            .Distinct()
            .ToList();
        if (lostScales.Count > 0)
            findings.Add(
                Finding(original, FilingTableLossKind.ScaleLost) with
                {
                    Lost = lostScales,
                }
            );
        return findings;
    }

    private static FilingTableLossFinding CompareFigures(
        FilingTextTable table,
        FilingTextRow row,
        FilingTextRow partner,
        bool isHeading,
        bool sameText
    )
    {
        if (partner == null)
        {
            return Finding(
                table,
                isHeading ? FilingTableLossKind.HeadingLost : FilingTableLossKind.RowLost,
                row
            ) with
            {
                Positions = Enumerable.Range(1, row.Figures.Count).ToList(),
                Lost = row.Figures.Select(figure => figure.ToString()).ToList(),
            };
        }

        var held = OrderedMatch.Pair(
            row.Figures.Count,
            partner.Figures.Count,
            (left, right) =>
                row.Figures[left].Digits != partner.Figures[right].Digits ? 0
                : row.Figures[left].Negative == partner.Figures[right].Negative ? 1
                : 0.9
        );
        var lost = Enumerable.Range(0, held.Length).Where(i => held[i] < 0).ToList();
        if (lost.Count > 0 && !sameText)
        {
            var left = partner.Figures.Select(figure => figure.Digits).ToList();
            var moved = row.Figures.All(figure => left.Remove(figure.Digits));
            return Finding(
                table,
                moved ? FilingTableLossKind.FiguresMoved
                    : isHeading ? FilingTableLossKind.HeadingLost
                    : FilingTableLossKind.FiguresLost,
                row
            ) with
            {
                Positions = lost.Select(i => i + 1).ToList(),
                Lost = lost.Select(i => row.Figures[i].ToString()).ToList(),
            };
        }

        var flipped = Enumerable
            .Range(0, held.Length)
            .Where(i =>
                held[i] >= 0 && row.Figures[i].Negative != partner.Figures[held[i]].Negative
            )
            .ToList();
        if (flipped.Count == 0)
            return null;
        return Finding(table, FilingTableLossKind.SignChanged, row) with
        {
            Positions = flipped.Select(i => i + 1).ToList(),
            Lost = flipped.Select(i => row.Figures[i].ToString()).ToList(),
        };
    }

    private static IEnumerable<FilingTableLossFinding> CompareUnmatched(
        FilingTextTable table,
        List<FilingTextTable> stored,
        string storedKey
    )
    {
        if (IsWrittenIn(table, storedKey))
            yield break;

        var held = stored
            .SelectMany(other => other.Rows)
            .SelectMany(row => row.Figures)
            .Select(figure => figure.Digits)
            .ToHashSet();
        var figures = table.Rows.SelectMany(row => row.Figures).ToList();
        var absent = Enumerable
            .Range(0, figures.Count)
            .Where(i => !held.Contains(figures[i].Digits))
            .ToList();
        yield return Finding(
            table,
            absent.Count == 0 ? FilingTableLossKind.TableUnmatched : FilingTableLossKind.TableLost
        ) with
        {
            Positions = absent.Select(i => i + 1).ToList(),
            Lost = absent.Select(i => figures[i].ToString()).ToList(),
        };
    }

    // A layout table (bullets, an address block) has no columns to match: its lines are there or they are not.
    private static IEnumerable<FilingTableLossFinding> CompareLayout(
        FilingTextTable table,
        string storedKey
    ) =>
        from row in table.Rows
        from cell in row.Cells
        where cell.Any(char.IsLetter) && cell.Any(char.IsDigit)
        where !storedKey.Contains(FilingTextTables.Key(cell))
        let figures = FilingFigure.Read([cell])
        select Finding(table, FilingTableLossKind.RowLost, row) with
        {
            Positions = Enumerable.Range(1, figures.Count).ToList(),
            Lost = figures.Select(figure => figure.ToString()).ToList(),
        };

    // Written as prose, or split among other tables, the rows with figures still read whole.
    private static bool IsWrittenIn(FilingTextTable table, string documentKey) =>
        table.Rows.Where(row => row.Figures.Count > 0).All(row => documentKey.Contains(row.Key));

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
            TableHeading = table.Above.LastOrDefault(),
            Row = row == null ? null : row.Label ?? string.Join(" | ", row.Cells),
        };

    // A label with a figure in a later cell. Layout tables (bullets, page numbers, an address block) have none.
    private static bool StatesFigure(FilingTextRow row) =>
        row.Cells.SkipWhile(cell => cell != row.Label).Skip(1).Any(cell => cell.Any(char.IsDigit));

    private static int HeadingRows(FilingTextTable table)
    {
        var rows = table.Rows.TakeWhile(row => !IsAmountRow(row)).Count();
        return rows == table.Rows.Count ? 1 : rows;
    }

    // A labelled row with an amount of its own; "2026" and "June 30, 2026" head a column.
    private static bool IsAmountRow(FilingTextRow row) =>
        row.LabelKey.Length > 0
        && row.Cells.Skip(1)
            .Any(cell =>
                !cell.Any(char.IsLetter)
                && cell.Any(char.IsDigit)
                && !(cell.Length == 4 && cell[..2] is "19" or "20")
            );

    private static double RowLikeness(FilingTextRow original, FilingTextRow stored)
    {
        if (original.Key.Length == 0 || stored.Key.Length == 0)
            return original.Key == stored.Key ? 0.01 : 0;
        if (original.Key == stored.Key)
            return 4;

        var common = Common(original.Figures, stored.Figures);
        var figures = original.Figures.Count == 0 ? 0 : (double)common / original.Figures.Count;
        if (original.LabelKey.Length > 0 && original.LabelKey == stored.LabelKey)
            return 2 + figures;
        var cells = original
            .Cells.Select(FilingTextTables.Key)
            .Where(key => key.Length > 0)
            .ToList();
        var text = cells.Count(stored.Key.Contains) / (double)Math.Max(cells.Count, 1);
        var likeness = Math.Max(figures, text);
        return likeness >= 0.5 ? likeness : 0;
    }

    private static int Common(IReadOnlyList<FilingFigure> left, IReadOnlyList<FilingFigure> right)
    {
        var remaining = right.Select(figure => figure.Digits).ToList();
        return left.Count(figure => remaining.Remove(figure.Digits));
    }

    private static int Occurrences(string text, string key)
    {
        var count = 0;
        for (
            var at = text.IndexOf(key, StringComparison.Ordinal);
            at >= 0;
            at = text.IndexOf(key, at + key.Length, StringComparison.Ordinal)
        )
            count++;
        return count;
    }

    // Each scale word stated in or just above a table, with the text that states it.
    private static IEnumerable<(string Word, string Key)> Scales(FilingTextTable table) =>
        table
            .Above.Concat(table.Rows.SelectMany(row => row.Cells))
            .SelectMany(text =>
                ScaleWord
                    .Matches(text)
                    .Select(match => (match.Value.ToLowerInvariant(), FilingTextTables.Key(text)))
            );

    /// <summary>What a table is recognised by: its row labels and its figures, however often each occurs.</summary>
    private sealed class TableProfile
    {
        private readonly Dictionary<string, int> _labels;
        private readonly Dictionary<string, int> _figures;

        public TableProfile(FilingTextTable table)
        {
            _labels = Count(
                table.Rows.Select(row => row.LabelKey).Where(label => label.Length > 0)
            );
            _figures = Count(
                table.Rows.SelectMany(row => row.Figures).Select(figure => figure.Digits)
            );
            Weight = 1 + Math.Log(1 + table.FigureCount);
        }

        public double Weight { get; }

        public double Likeness(TableProfile other) =>
            (2 * Overlap(_labels, other._labels) + Overlap(_figures, other._figures)) / 3;

        private static Dictionary<string, int> Count(IEnumerable<string> items) =>
            items.GroupBy(item => item).ToDictionary(group => group.Key, group => group.Count());

        private static double Overlap(Dictionary<string, int> left, Dictionary<string, int> right)
        {
            var total = Math.Max(left.Values.Sum(), right.Values.Sum());
            if (total == 0)
                return 0;
            return left.Sum(item => Math.Min(item.Value, right.GetValueOrDefault(item.Key)))
                / (double)total;
        }
    }
}
