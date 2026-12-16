using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>A number as a filing states it, whatever the cells around it: "$ (8,036" | ")" is -8036.</summary>
internal readonly record struct FilingFigure(string Digits, bool Negative)
{
    public const string Nil = "—";

    // A comma groups only whole threes: the "30,2026" of a heading whose line break was lost is two numbers.
    // A dash after a figure joins a range ("926 - 962") and signs nothing.
    private static readonly Regex Pattern = new(
        @"(?<open>\()?\s?(?<minus>(?<![\d%)]\s?)-)?\s?[$€£¥]?\s?(?<minus>(?<![\d%)]\s?)-)?(?<open>\()?\s?(?<digits>\d{1,3}(?:,\d{3})+(?!\d)(?:\.\d+)?|\d+(?:\.\d+)?|\.\d+)",
        RegexOptions.Compiled
    );

    private static readonly Regex NilCell = new(@"^[$€£¥(]*\s?-+\s?[%)]*$", RegexOptions.Compiled);

    public static List<FilingFigure> Read(IEnumerable<string> cells)
    {
        var figures = new List<FilingFigure>();
        var run = new List<string>();
        foreach (var cell in cells)
        {
            // A dash alone is nil, never the sign of the next cell's amount, and a label's closing dash
            // ("Organic growth - $") is punctuation; only cells of signs and digits read on into each other.
            if (NilCell.IsMatch(cell))
            {
                ReadRun(run, figures);
                figures.Add(new FilingFigure(Nil, false));
            }
            else if (cell.Any(char.IsLetter))
            {
                ReadRun(run, figures);
                run.Add(cell);
                ReadRun(run, figures);
            }
            else
            {
                run.Add(cell);
            }
        }
        ReadRun(run, figures);
        return figures;
    }

    private static void ReadRun(List<string> run, List<FilingFigure> figures)
    {
        foreach (Match match in Pattern.Matches(string.Join(' ', run)))
        {
            figures.Add(
                new FilingFigure(
                    match.Groups["digits"].Value.Replace(",", ""),
                    match.Groups["open"].Success || match.Groups["minus"].Success
                )
            );
        }
        run.Clear();
    }

    public override string ToString() => Negative ? $"-{Digits}" : Digits;
}
