using System.Text.RegularExpressions;
using Equibles.Sec.BusinessLogic;
using Equibles.Sec.BusinessLogic.TableLoss;
using Equibles.Sec.Data.Models;

namespace Equibles.UnitTests.Sec.TableLoss;

/// <summary>
/// Damages the converted text of each recorded filing in one place at a time and expects the detector to notice every
/// time: a blanked cell (figure, label or heading), a dropped row, a sign or a percent sign stripped, a scale note
/// removed. What may pass unnoticed is listed in <see cref="SaysNothing"/>, with the reason.
/// </summary>
public class FilingTableLossMutationTests
{
    private static readonly SecDocumentHtmlNormalizer Normalizer = new();
    private static readonly SecDocumentHtmlToMarkdownConverter Converter = new();

    private static readonly Regex CellBoundary = new(@"(?<!\\)\|");
    private static readonly Regex Separator = new(@"^[|\s:-]+$");
    private static readonly Regex Scale = new(
        @"^\W*(\w+\W+){0,4}in (thousand|million|billion)s",
        RegexOptions.IgnoreCase
    );

    public static TheoryData<string> Fixtures =>
        new(
            Directory
                .GetFiles(Folder, "*.html")
                .Select(Path.GetFileNameWithoutExtension)
                .Order(StringComparer.Ordinal)
        );

    private static string Folder =>
        Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", "TableLoss");

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Compare_AnyOneThingTakenFromAWholeText_IsNotClean(string name)
    {
        var html = File.ReadAllText(Path.Combine(Folder, name + ".html"));
        var whole = Converter.Convert(Normalizer.NormalizeFragment(html));
        var original = new FilingText(whole, "EX-99.1");
        FilingTableLossOutcome Outcome(string stored) =>
            new FilingTextComparison([original], new FilingText(stored)).Report().Outcome;
        Outcome(whole).Should().Be(FilingTableLossOutcome.Clean);

        var mutations = Mutations(whole.Split('\n')).ToList();
        var unnoticed = mutations
            .Where(m => Outcome(m.Text) == FilingTableLossOutcome.Clean)
            .Select(m => m.What)
            .ToList();

        mutations.Should().HaveCountGreaterThan(20);
        unnoticed.Should().BeEmpty();
    }

    private static IEnumerable<(string What, string Text)> Mutations(string[] lines)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!line.StartsWith('|'))
            {
                if (Scale.IsMatch(line))
                    yield return ($"scale note: {line}", With(lines, i, ""));
                continue;
            }
            if (Separator.IsMatch(line))
                continue;

            if (line.Any(char.IsLetterOrDigit))
                yield return ($"row: {line}", With(lines, i, null));
            var cells = CellBoundary.Split(line);
            for (var c = 1; c < cells.Length - 1; c++)
            {
                if (SaysNothing(cells, c))
                    continue;
                yield return ($"cell '{cells[c].Trim()}' of {line}", With(lines, i, cells, c, " "));
                var unsigned = Regex.Replace(cells[c], @"^([\s$*]*)(?:\(|-)([$\d.,]+)\)?", "$1$2");
                if (unsigned != cells[c] && unsigned.Any(char.IsDigit))
                    yield return (
                        $"sign of '{cells[c].Trim()}' of {line}",
                        With(lines, i, cells, c, unsigned)
                    );
                var unitless = Regex.Replace(cells[c], @"(\d\)?)%", "$1");
                if (unitless != cells[c] && !PercentFollows(cells, c))
                    yield return (
                        $"percent sign of '{cells[c].Trim()}' of {line}",
                        With(lines, i, cells, c, unitless)
                    );
            }
        }
    }

    private static bool SaysNothing(string[] cells, int c)
    {
        var cell = cells[c].Trim();
        return
            // Nothing to read: an empty cell, a bullet, a tick box, a currency sign or a nil dash. A blank cell in
            // place of a dash still reads as no amount, and some converters wrote it so.
            !cell.Any(char.IsLetterOrDigit)
            // The word between the two ends of a range that stand in cells of their own.
            || cell == "to"
            // A footnote mark in a cell of its own, which converters raise, join to the label or drop.
            || Regex.IsMatch(cell, @"^\^?\(\w\)\^?$");
    }

    // "8% | 8%" was once written "8 | 8 | %", so a figure right before one with its sign has the sign too.
    private static bool PercentFollows(string[] cells, int c) =>
        cells
            .Skip(c + 1)
            .FirstOrDefault(cell => cell.Any(char.IsLetterOrDigit) || cell.Contains('—'))
            is { } next
        && next.Contains('%');

    private static string With(string[] lines, int i, string[] cells, int c, string cell) =>
        With(lines, i, string.Join('|', cells.Select((other, k) => k == c ? cell : other)));

    private static string With(string[] lines, int i, string line) =>
        string.Join('\n', lines.Select((other, k) => k == i ? line : other).Where(l => l != null));
}
