using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>
/// Reads the unit a page prints a tagged per-share figure in: on the number (84.5p), in the figure's own row label
/// (Basic (p)), or in the nearest line above that names a per-share measure (Loss per share (cents)). Reports made from
/// a print layout position every text on its own, so "above" is the order of the file, which is the reading order in
/// the reports this was built on.
/// </summary>
/// <remarks>
/// Whatever could bind a unit to the wrong figure ends the search, and the figure then has no printed unit: a figure
/// that is not per share, a heading in thousands or millions, a figure the report prints without tagging (an adjusted
/// line in another unit), running text, and a line naming another per-share measure (a dividend, net assets).
/// </remarks>
internal static class PrintedPerShareUnitReader
{
    private const int MaxTexts = 40;
    private const int MaxNodes = 2000;
    private const int MaxLineLength = 160;
    private const int MaxLineWords = 20;

    private const string FactName = "ix:nonfraction";
    private static readonly string[] Unprinted = ["style", "script", "title"];

    private const string Minor = "(?:US )?(?:pence|cents?)";
    private const string Letter = "p|c|¢";
    private const string Main = @"(?:US\$|£|€|\$|euros?\b|pounds?\b|dollars?\b|CURRENCY\b)";

    private static readonly Regex MinorSuffix = Pattern($@"^\)?\s*(?:{Minor}|{Letter})(?![\w.])");
    private static readonly Regex MinorInLine = Pattern(
        $@"\(\s*(?:expressed )?(?:in |as )?(?:{Minor}|{Letter})(?: per (?:ordinary )?share)?\s*\)"
            + $@"|\b{Minor} per (?:\w+ )?share|\b(?:in|as) {Minor}\b"
    );

    // "Basic earnings per share, pence"; never the end of "in per cent".
    private static readonly Regex MinorAtEnd = Pattern($@"(?<!per )\b{Minor}\W*$");
    private static readonly Regex PerShareLine = Pattern(@"\bper (?:\w+ )?share|\bEPS\b");
    private static readonly Regex Dividend = Pattern("dividend");
    private static readonly Regex OtherMeasure = Pattern("dividend|asset|book value|cash flow");
    private static readonly Regex UntaggedFigure = Pattern(@"\d[.,]\d");

    public static PrintedPerShareUnit Read(IElement figure, string concept, string unit)
    {
        var currency = Regex.Escape(unit.Split('/')[0]);
        string With(string pattern) => pattern.Replace("CURRENCY", currency);
        bool Matches(string text, string pattern) =>
            Regex.IsMatch(
                text,
                With(pattern),
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
            );

        var found = new HashSet<PrintedPerShareUnit>();
        if (Following(figure) is { } after && MinorSuffix.IsMatch(after))
            found.Add(PrintedPerShareUnit.Minor);

        var ownRow = true;
        var above = new HashSet<PrintedPerShareUnit>();
        var first = true;
        foreach (var (text, fact) in Preceding(figure).Take(MaxTexts))
        {
            if (fact != null)
            {
                var name = fact.GetAttribute("name") ?? string.Empty;
                if (!name.Contains("PerShare", StringComparison.Ordinal))
                    break;
                // The numbers of one row share its label.
                if (name[(name.IndexOf(':') + 1)..] != concept)
                    ownRow = false;
                first = false;
                continue;
            }
            if (first && Matches(text, $@"{Main}\s*\(?$"))
                found.Add(PrintedPerShareUnit.Main);
            first = false;
            if (
                text.Length > MaxLineLength
                || text.Split(' ').Length > MaxLineWords
                || UntaggedFigure.IsMatch(text)
                || Matches(
                    text,
                    $@"{Main}\s*[’'`´]?\s*(?:000|k\b|mn?\b|bn\b|million|thousand)|[’'`´]000|\bin (?:thousand|million)"
                )
            )
                break;
            var namesMeasure = PerShareLine.IsMatch(text);
            if (
                namesMeasure
                && (
                    concept.StartsWith("Dividend", StringComparison.Ordinal)
                        ? !Dividend.IsMatch(text)
                        : OtherMeasure.IsMatch(text)
                )
            )
                break;
            var units = ownRow ? found : above;
            if (MinorInLine.IsMatch(text) || namesMeasure && MinorAtEnd.IsMatch(text))
                units.Add(PrintedPerShareUnit.Minor);
            if (
                Matches(
                    text,
                    $@"\(\s*(?:in )?{Main}(?:\s*(?:/|per)\s*(?:ordinary )?share)?\s*\)|\bin {Main}"
                        + $@"|{Main}\s*(?:/|per)\s*(?:\w+ )?share|^\W*(?:US)?[£€$]\W*$"
                )
            )
                units.Add(PrintedPerShareUnit.Main);
            if (!namesMeasure)
                continue;
            found.UnionWith(above);
            break;
        }
        return found.Contains(PrintedPerShareUnit.Main) ? PrintedPerShareUnit.Main
            : found.Count > 0 ? PrintedPerShareUnit.Minor
            : PrintedPerShareUnit.None;
    }

    private static Regex Pattern(string pattern) =>
        new(
            pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
        );

    // The printed text right after the figure, before any other figure.
    private static string Following(IElement figure)
    {
        INode node = figure;
        for (var visited = 0; visited < MaxNodes; visited++)
        {
            while (node.NextSibling == null)
            {
                node = node.Parent;
                if (node == null)
                    return null;
            }
            node = node.NextSibling;
            while (!IsFact(node) && !IsUnprinted(node))
            {
                if (node is IText text && Line(text) is { } line)
                    return line;
                if (node.FirstChild == null)
                    break;
                node = node.FirstChild;
            }
            if (IsFact(node))
                return null;
        }
        return null;
    }

    private static IEnumerable<(string Text, IElement Fact)> Preceding(IElement figure)
    {
        INode node = figure;
        for (var visited = 0; visited < MaxNodes; visited++)
        {
            while (node.PreviousSibling == null)
            {
                node = node.Parent;
                if (node == null)
                    yield break;
            }
            node = node.PreviousSibling;
            while (!IsFact(node) && !IsUnprinted(node) && node.LastChild != null)
                node = node.LastChild;
            if (IsFact(node))
                yield return (null, (IElement)node);
            else if (node is IText text && !IsUnprinted(node.Parent) && Line(text) is { } line)
                yield return (line, null);
        }
    }

    private static bool IsFact(INode node) => IsNamed(node, FactName);

    private static bool IsUnprinted(INode node) =>
        IsNamed(node, "ix:header") || Unprinted.Any(name => IsNamed(node, name));

    private static bool IsNamed(INode node, string name) =>
        node is IElement element
        && string.Equals(element.LocalName, name, StringComparison.OrdinalIgnoreCase);

    private static string Line(IText text) =>
        string.IsNullOrWhiteSpace(text.Data)
            ? null
            : string.Join(
                ' ',
                text.Data.Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
            );
}
