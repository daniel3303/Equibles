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
/// line in another unit), running text, a line naming another per-share measure (a dividend, net assets), and a minor
/// unit on a line that says more than the names of the figure's own line do (Remuneration in cents).
/// </remarks>
internal static partial class PrintedPerShareUnitReader
{
    private const int MaxTexts = 40;
    private const int MaxNodes = 2000;
    private const int MaxLineLength = 160;
    private const int MaxLineWords = 20;

    private const string FactName = "ix:nonfraction";
    private static readonly string[] Unprinted = ["style", "script", "title"];

    private const string Minor = "(?<unit>(?:US )?(?:pence|cents?))";
    private const string Main =
        @"(?<unit>US\$|£|€|\$|euros?\b|pounds?\b|dollars?\b|CURRENCY\b)";

    // A lone letter that opens a line is a list or footnote mark, "(p) Prior year", unless it is the whole line. The
    // letter c is never read: it marks more lists than cents.
    private static readonly Regex MinorSuffix = Pattern(
        $@"^\)?\s*(?:(?:{Minor}|(?<unit>¢))(?![\w.])|(?<unit>p)\s*\)?$)"
    );
    private static readonly Regex MinorInLine = Pattern(
        $@"\(\s*(?:expressed )?(?:in |as )?(?:{Minor}|(?<unit>¢)|(?:(?<!^\W*)|(?=p\s*\)$))(?<unit>p))(?: per (?:ordinary )?share)?\s*\)"
            + $@"|\b{Minor} per (?:\w+ )?share|\b(?:in|as) {Minor}\b"
    );

    // "Basic earnings per share, pence"; never the end of "in per cent".
    private static readonly Regex MinorAtEnd = Pattern($@"(?<!per )\b{Minor}\W*$");
    private static readonly Regex PerShareLine = Pattern(@"\bper (?:\w+ )?share|\bEPS\b");
    private static readonly Regex Dividend = Pattern("dividend");
    private static readonly Regex OtherMeasure = Pattern("dividend|asset|book value|cash flow");
    private static readonly Regex UntaggedFigure = Pattern(@"\d[.,]\d");
    private static readonly Regex Word = Pattern(@"\p{L}+");
    private static readonly Regex NameWord = new("[A-Z][a-z]*", RegexOptions.Compiled);

    public static PrintedPerShareUnit Read(IElement figure, string concept, string unit)
    {
        // Extraction has always preferred the main unit. The observation keeps both witnesses.
        var evidence = Find(figure, concept, unit, visibleOnly: false);
        return evidence.Main != null ? PrintedPerShareUnit.Main
            : evidence.Minor != null ? PrintedPerShareUnit.Minor
            : PrintedPerShareUnit.None;
    }

    private readonly record struct Witness(string Text, bool Mismatch);

    internal static (string Main, string Minor, bool Mismatch) Find(
        IElement figure,
        string concept,
        string unit,
        bool visibleOnly
    )
    {
        var currency = Regex.Escape(unit.Split('/')[0]);
        string With(string pattern) => pattern.Replace("CURRENCY", currency);
        const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        Match Search(string text, string pattern) =>
            visibleOnly
                ? Regex.Match(text, With(pattern), Options, PrintedMoneyUnitReader.PatternTimeout)
                : Regex.Match(text, With(pattern), Options);

        void Keep(
            Dictionary<PrintedPerShareUnit, Witness> units,
            PrintedPerShareUnit kind,
            string text,
            Match match
        )
        {
            if (!match.Success)
                return;
            var mismatch = visibleOnly && !MatchesCurrency(text, match.Groups["unit"], currency);
            if (mismatch || !units.ContainsKey(kind))
                units[kind] = new Witness(text, mismatch);
        }

        // Whether the line says nothing beside its unit but words of the names the tagged line goes by.
        bool IsOwnLabel(string text)
        {
            var names = PerShareScale.EarningsLines.Contains(concept)
                ? PerShareScale.EarningsLines
                : [concept];
            var words = names
                .SelectMany(name => NameWord.Matches(name))
                .Select(word => word.Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Word.Matches(MinorInLine.Replace(text, " "))
                .All(word => words.Contains(word.Value));
        }

        var found = new Dictionary<PrintedPerShareUnit, Witness>();
        if (
            Following(figure, visibleOnly) is { } after
            && (!visibleOnly || after.Length <= MaxLineLength)
        )
        {
            Keep(found, PrintedPerShareUnit.Minor, after, MinorSuffix.Match(after));
            Keep(found, PrintedPerShareUnit.Main, after, Search(after, $@"^\)?\s*{Main}"));
        }

        var isDividend = concept.StartsWith("Dividend", StringComparison.Ordinal);
        var ownRow = true;
        var above = new Dictionary<PrintedPerShareUnit, Witness>();
        var first = true;
        foreach (var (text, fact) in Preceding(figure, visibleOnly).Take(MaxTexts))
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
            if (visibleOnly && text.Length > MaxLineLength)
                break;
            if (first)
                Keep(found, PrintedPerShareUnit.Main, text, Search(text, $@"{Main}\s*\(?$"));
            first = false;
            if (
                text.Length > MaxLineLength
                || text.Split(' ').Length > MaxLineWords
                || UntaggedFigure.IsMatch(text)
                || Search(
                    text,
                    $@"{Main}\s*[’'`´]?\s*(?:000|k\b|mn?\b|bn\b|million|thousand)|[’'`´]000|\bin (?:thousand|million)"
                ).Success
            )
                break;
            var namesMeasure = PerShareLine.IsMatch(text);
            if (
                isDividend
                    ? namesMeasure && !Dividend.IsMatch(text)
                    : Dividend.IsMatch(text) || namesMeasure && OtherMeasure.IsMatch(text)
            )
                break;
            var units = ownRow ? found : above;
            var minor = MinorInLine.Match(text);
            if (!minor.Success && namesMeasure)
                minor = MinorAtEnd.Match(text);
            if (minor.Success)
            {
                if (!namesMeasure && !(isDividend && Dividend.IsMatch(text)) && !IsOwnLabel(text))
                    break;
                Keep(units, PrintedPerShareUnit.Minor, text, minor);
            }
            var main = Search(
                text,
                $@"\(\s*(?:in )?{Main}(?:\s*(?:/|per)\s*(?:ordinary )?share)?\s*\)|\bin {Main}"
                    + $@"|{Main}\s*(?:/|per)\s*(?:\w+ )?share|^\W*(?<unit>(?:US)?[£€$])\W*$"
            );
            Keep(units, PrintedPerShareUnit.Main, text, main);
            if (!namesMeasure)
                continue;
            foreach (var (kind, witness) in above)
                if (witness.Mismatch || !found.ContainsKey(kind))
                    found[kind] = witness;
            break;
        }
        // The Polish proof already requires a recognised currency, heading and row.
        if (found.Count == 0 && PolishCentsRow(figure, concept, unit))
            return (null, figure.Closest("tr").Children[0].TextContent.Trim(), false);
        var mainUnit = found.GetValueOrDefault(PrintedPerShareUnit.Main);
        var minorUnit = found.GetValueOrDefault(PrintedPerShareUnit.Minor);
        return (mainUnit.Text, minorUnit.Text, mainUnit.Mismatch || minorUnit.Mismatch);
    }

    // Only the matched unit, never a substring elsewhere in the label, can settle the filed scale.
    private static bool MatchesCurrency(string text, Group unit, string currency)
    {
        if (!unit.Success)
            return false;
        var token = unit.Value.ToUpperInvariant();
        var prefix = text.AsSpan(0, unit.Index);
        // A preceding line can end in "US dollars" even though only "dollars" matched.
        if (
            prefix.EndsWith("US ", StringComparison.OrdinalIgnoreCase)
            && (prefix.Length == 3 || !char.IsLetterOrDigit(prefix[^4]))
        )
            return currency == "USD" && token is "DOLLAR" or "DOLLARS" or "$" or "¢";
        if (prefix.Length > 0 && char.IsLetter(prefix[^1]))
            return false;
        return token switch
        {
            "£" or "POUND" or "POUNDS" or "P" or "PENCE" => currency == "GBP",
            "€" or "EURO" or "EUROS" => currency == "EUR",
            "US$" or "US CENT" or "US CENTS" => currency == "USD",
            "$" or "DOLLAR" or "DOLLARS" => PrintedMoneyUnitReader.IsDollar(currency),
            "CENT" or "CENTS" or "¢" =>
                currency == "EUR" || PrintedMoneyUnitReader.IsDollar(currency),
            _ => token == currency,
        };
    }

    private const string PolishPerShare = "na 1 akcję";
    private const string PolishCents = @" \(w centach " + PolishPerShare + @"\)";
    private const string PolishResult = "(?:a strata|y zysk) " + PolishPerShare;
    private static readonly Regex PolishBasic = Pattern(
        "^Podstawow" + PolishResult + PolishCents + "$"
    );
    private static readonly Regex PolishDiluted = Pattern(
        "^Rozwodnion" + PolishResult + PolishCents + "$"
    );
    private static readonly Regex PolishAmount = Pattern(@"^[+-]?[0-9]+(?:[,.][0-9]+)?$");
    private static readonly Regex HiddenStyle = Pattern(
        @"(?:display\s*:\s*none|visibility\s*:\s*(?:hidden|collapse))\b"
    );

    // A Polish label proves only its own row. Check every column, even after the figure, so a
    // conflicting unit or an untagged adjusted figure cannot supply evidence for either year.
    private static bool PolishCentsRow(IElement figure, string concept, string unit)
    {
        if (
            unit is not ("AUD/shares" or "EUR/shares" or "USD/shares")
            || concept is not ("BasicEarningsLossPerShare" or "DilutedEarningsLossPerShare")
            || !Polish(figure)
            || figure.Closest("tr") is not { } row
            || row.Children.Length < 2
        )
            return false;

        for (var parent = row; parent != null; parent = parent.ParentElement)
            if (Hidden(parent))
                return false;
        var visited = 0;
        foreach (var node in row.Descendants<INode>())
            if (
                ++visited > MaxNodes
                || node is IElement element && (Hidden(element) || IsNamed(element, "tr"))
            )
                return false;

        var label = row.Children[0];
        var words = label.Descendants<IText>().Where(text => Line(text) != null).Take(2).ToList();
        var pattern = concept == "BasicEarningsLossPerShare" ? PolishBasic : PolishDiluted;
        if (
            words.Count != 1
            || !Polish(words[0].ParentElement)
            || !pattern.IsMatch(Line(words[0]))
            || label.Descendants<IElement>().Any(IsFact)
        )
            return false;

        var found = false;
        foreach (var cell in row.Children.Skip(1))
        {
            var facts = cell.Descendants<IElement>().Where(IsFact).Take(2).ToList();
            var text = cell.TextContent.Trim();
            // The one optional note column is blank or a whole note reference.
            if (cell == row.Children[1] && facts.Count == 0 && text.All(char.IsAsciiDigit))
                continue;
            if (facts.Count != 1)
                return false;
            var fact = facts[0];
            var value = fact.TextContent.Trim();
            if (
                fact.GetAttribute("name") != figure.GetAttribute("name")
                || fact.GetAttribute("unitref") != figure.GetAttribute("unitref")
                || fact.GetAttribute("scale") is not (null or "0")
                || !Polish(fact)
                || !PolishAmount.IsMatch(value)
                || text != value && text != $"({value})"
            )
                return false;
            found |= fact == figure;
        }
        return found;
    }

    private static bool Polish(IElement element)
    {
        for (; element != null; element = element.ParentElement)
            if (element.GetAttribute("xml:lang") is { } language)
                return language.Equals("pl", StringComparison.OrdinalIgnoreCase)
                    || language.Equals("pl-PL", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    internal static bool Hidden(IElement element) =>
        IsUnprinted(element)
        || IsNamed(element, "ix:hidden")
        || IsNamed(element, "ix:exclude")
        || element.HasAttribute("hidden")
        || string.Equals(
            element.GetAttribute("aria-hidden"),
            "true",
            StringComparison.OrdinalIgnoreCase
        )
        || element.GetAttribute("style") is { } style && HiddenStyle.IsMatch(style);

    private static Regex Pattern(string pattern) =>
        new(
            pattern,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
        );

    // The printed text right after the figure, before any other figure.
    private static string Following(IElement figure, bool visibleOnly)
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
                    return visibleOnly && !Visible(text.ParentElement) ? null : line;
                if (node.FirstChild == null)
                    break;
                node = node.FirstChild;
            }
            if (IsFact(node))
                return null;
        }
        return null;
    }

    private static IEnumerable<(string Text, IElement Fact)> Preceding(
        IElement figure,
        bool visibleOnly
    )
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
            {
                if (visibleOnly && !Visible(text.ParentElement))
                    yield break;
                yield return (line, null);
            }
        }
    }

    internal static bool Visible(IElement element)
    {
        for (; element != null; element = element.ParentElement)
            if (Hidden(element))
                return false;
        return true;
    }

    internal static bool IsFact(INode node) => IsNamed(node, FactName);

    private static bool IsUnprinted(INode node) =>
        IsNamed(node, "ix:header") || Unprinted.Any(name => IsNamed(node, name));

    internal static bool IsNamed(INode node, string name) =>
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
