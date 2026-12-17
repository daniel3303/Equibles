using System.Text;
using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>
/// One table row or prose line, reduced to the words and figures no formatting changes: spacing, escapes, the split
/// of "$ (1,250)" over several cells and the line breaks inside a cell leave no trace.
/// </summary>
internal sealed class FilingTextRow
{
    // Between two cells of a run. It is no white space, so the rules inside one cell stop at it.
    private const char CellEnd = '\u001F';

    // A comma groups only whole threes: the "30,2026" of a heading whose line break was lost is two numbers.
    // A dash after a figure of the same cell joins a range ("926 - 962") and signs nothing; the first dash of a
    // cell signs its figure whatever the cell before it holds.
    private static readonly Regex Token = new(
        @"(?<open>\()?[\s\x1F]?(?<minus>(?<![\d%)]\s?)-)?\s?[$€£¥]?[\s\x1F]?(?<minus>(?<![\d%)]\s?)-)?(?<open>\()?\s?(?<digits>\d{1,3}(?:,\d{3})+(?!\d)(?:\.\d+)?|\d+(?:\.\d+)?|(?<!\p{L})\.\d+)(?<percent>[\s\x1F]?\)?[\s\x1F]?%)?"
            // A capital after a small letter starts a word, as in the "EndedJune" of a lost line break.
            + @"|(?<word>\p{Lu}?\p{Ll}+|\p{Lu}+(?!\p{Ll})|\p{L})",
        RegexOptions.Compiled
    );

    private static readonly Regex NilCell = new(@"^[$€£¥(]*\s?-+\s?[%)]*$", RegexOptions.Compiled);

    // A footnote mark: raised, or in parentheses behind a word.
    private static readonly Regex Note = new(
        @"\^[\s(]*(?:\d{1,2}|[a-z])(?:[\s(),]+(?:\d{1,2}|[a-z]))*[\s)]*\^|(?<=[\p{L}\p{P}®™%]\s?)\((?:\d{1,2}|[a-z])\)",
        RegexOptions.Compiled
    );

    private static readonly Regex NoteNumber = new(@"\d+", RegexOptions.Compiled);

    private static readonly Regex Enumerator = new(@"^\(?\d{1,2}[.)]$", RegexOptions.Compiled);

    /// <summary>A number by itself on a line or in a table of one cell.</summary>
    public static readonly Regex PageNumber = new(@"^\d{1,3}$", RegexOptions.Compiled);

    private static readonly Regex Date = new(
        @"^(19|20)\d\d$|^\d{1,2}/\d{1,2}/\d{2,4}$",
        RegexOptions.Compiled
    );

    // "$1.2 billion to $1.3 billion" is an amount for all its letters; "June 30, 2026" is none.
    private static readonly Regex AmountCell = new(
        @"^[^\p{L}\d]*([$€£¥]\s?[-(]?\s?\d|\d[\d.,]*\s?(%|(thousand|million|billion)s?\b)|\d{1,3}(,\d{3})+(?!\d)|\d*\.\d)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    // Within a sentence too: "a $2.3 million decrease".
    private static readonly Regex Amount = new(
        @"[$€£¥]\s?[-(]?\s?\d|\d\s?(%|(thousand|million|billion)s?\b)|\d,\d{3}(?!\d)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    public FilingTextRow(IReadOnlyList<string> cells)
    {
        Cells = cells.Where(cell => cell.Length > 0).ToList();
        CellColumns = Enumerable.Range(0, cells.Count).Where(i => cells[i].Length > 0).ToList();
        Label = Cells.FirstOrDefault(cell => cell.Any(char.IsLetter));

        var figures = new List<FilingFigure>();
        var words = new List<string>();
        var tokens = new List<string>();
        var notes = new List<string>();
        Read(cells, figures, words, tokens, notes);
        Figures = figures;
        var firstText = Cells.TakeWhile(cell => !ReferenceEquals(cell, Label)).Count();
        LabelColumn =
            Label != null && !figures.Exists(figure => figure.Column < CellColumns[firstText])
                ? CellColumns[firstText]
                : 0;
        Words = words;
        Notes = notes;
        Text = tokens.Count == 0 ? string.Empty : $" {string.Join(' ', tokens)} ";
        CellKeys = Cells.Select(Key).ToList();
        RowKey = string.Concat(CellKeys);
        LabelKey = Label == null ? string.Empty : Key(Note.Replace(Label, " "));

        var values = Cells
            .Where(
                (cell, i) => !ReferenceEquals(cell, Label) && !(i == 0 && Enumerator.IsMatch(cell))
            )
            .ToList();
        StatesAmount =
            values.Exists(AmountCell.IsMatch)
            || (
                Label != null
                && values.Exists(cell =>
                    !cell.Any(char.IsLetter) && cell.Any(char.IsDigit) && !Date.IsMatch(cell)
                )
            );
    }

    /// <summary>The cells that are not empty.</summary>
    public IReadOnlyList<string> Cells { get; }

    /// <summary>Which column each of <see cref="Cells"/> stands in, empty cells counted.</summary>
    public IReadOnlyList<int> CellColumns { get; }

    /// <summary>The column of the row's name; the figures to its right are what the headings are about.</summary>
    public int LabelColumn { get; }

    public IReadOnlyList<FilingFigure> Figures { get; }

    public IReadOnlyList<string> Words { get; }

    /// <summary>Numbers of the footnote marks, which are no figures: converters raise, drop or join them.</summary>
    public IReadOnlyList<string> Notes { get; }

    /// <summary>Words and signed figures in order, each between two spaces, or empty when there are none.</summary>
    public string Text { get; }

    public string Label { get; }

    /// <summary>The letters and digits of each cell, empty for a currency sign by itself.</summary>
    public IReadOnlyList<string> CellKeys { get; }

    /// <summary>The letters and digits of the row: the same for "Costs ofsales" and "Costs of sales".</summary>
    public string RowKey { get; }

    public string LabelKey { get; }

    public bool IsPageNumber => Cells.Count == 1 && PageNumber.IsMatch(Cells[0]);

    /// <summary>Whether a cell besides the label is an amount; "2026" and "June 30, 2026" head a column.</summary>
    public bool StatesAmount { get; }

    /// <summary>Whether the row gives figures of its own, rather than naming periods, columns or a section.</summary>
    public bool IsData => StatesAmount || Cells.Any(GivesAmount);

    /// <summary>Whether a text gives an amount of money, a percentage or a number in thousands.</summary>
    public static bool GivesAmount(string text) => Amount.IsMatch(text);

    /// <summary>Whether a cell is a year or a date in numbers.</summary>
    public static bool IsDate(string cell) => Date.IsMatch(cell);

    /// <summary>Whether the two have the same letters and digits cell by cell.</summary>
    public bool SameCells(FilingTextRow other) =>
        CellKeys.Where(key => key != "").SequenceEqual(other.CellKeys.Where(key => key != ""));

    // A point between two digits is part of the number.
    private static string Key(string text)
    {
        var key = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsLetterOrDigit(text[i]))
                key.Append(char.ToLowerInvariant(text[i]));
            else if (
                text[i] == '.'
                && i + 1 < text.Length
                && char.IsDigit(text[i + 1])
                && (i == 0 || !char.IsLetter(text[i - 1]))
            )
                key.Append('.');
        }
        return key.ToString();
    }

    private static void Read(
        IReadOnlyList<string> cells,
        List<FilingFigure> figures,
        List<string> words,
        List<string> tokens,
        List<string> notes
    )
    {
        var run = new List<(string Text, int Column)>();
        for (var column = 0; column < cells.Count; column++)
        {
            // "1.24 | to | 1.26" is the range "1.24 | 1.26" under a low and a high.
            if (cells[column].Length == 0 || cells[column] == "to")
                continue;
            var cell = Note.Replace(
                cells[column],
                match =>
                {
                    notes.AddRange(NoteNumber.Matches(match.Value).Select(number => number.Value));
                    return " ";
                }
            );
            // A dash alone is nil, never the sign of the next cell's amount, and a label's closing dash
            // ("Organic growth - $") is punctuation; only cells of signs and digits read on into each other.
            if (NilCell.IsMatch(cell))
            {
                ReadRun(run, figures, words, tokens);
                figures.Add(new FilingFigure(FilingFigure.Nil, false, false, column));
            }
            else if (cell.Any(char.IsLetter))
            {
                ReadRun(run, figures, words, tokens);
                run.Add((cell, column));
                ReadRun(run, figures, words, tokens);
            }
            else
            {
                run.Add((cell, column));
            }
        }
        ReadRun(run, figures, words, tokens);
    }

    private static void ReadRun(
        List<(string Text, int Column)> run,
        List<FilingFigure> figures,
        List<string> words,
        List<string> tokens
    )
    {
        var text = string.Join(CellEnd, run.Select(cell => cell.Text));
        foreach (Match match in Token.Matches(text))
        {
            if (match.Groups["word"].Success)
            {
                var word = match.Groups["word"].Value.ToLowerInvariant();
                words.Add(word);
                tokens.Add(word);
                continue;
            }
            var digits = match.Groups["digits"];
            var figure = new FilingFigure(
                digits.Value.Replace(",", ""),
                match.Groups["open"].Success || match.Groups["minus"].Success,
                match.Groups["percent"].Success,
                run[text.AsSpan(0, digits.Index).Count(CellEnd)].Column
            );
            figures.Add(figure);
            tokens.Add(figure.Token);
        }
        run.Clear();
    }
}
