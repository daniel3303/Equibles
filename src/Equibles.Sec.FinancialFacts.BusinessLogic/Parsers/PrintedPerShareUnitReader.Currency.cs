using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <content>
/// Reads the currency a European report prints a tagged per-share figure in, as the ISO codes the print can mean: a
/// krone sign means any of the krone currencies, a bare dollar sign any dollar. The nearest print wins: right after
/// the figure (0,8 euros por acción), right before it (EUR 0.19), in its own row label, in a per-share heading above,
/// or in a line above that states a table's unit (DKK million). Nothing found, or a print naming several
/// currencies, gives no code. A money heading settles the currency and not the unit, so this looks past the lines that
/// end the search for pence and cents.
/// A report made from a print layout splits words over elements, so the text of one block is joined before it is read
/// and a line is what one block holds. Running text above the figure's own line says nothing about the figure.
/// </content>
internal static partial class PrintedPerShareUnitReader
{
    private const int MaxCurrencyNodes = 6000;
    private const int MaxCurrencyLines = 400;
    private const int MaxHeadingLength = 90;
    private const int MaxLabelLength = 200;

    private static readonly HashSet<string> InlineElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "a",
        "b",
        "em",
        "font",
        "i",
        "s",
        "small",
        "span",
        "strong",
        "sub",
        "sup",
        "u",
    };

    private static readonly string[] Kroner = ["DKK", "ISK", "NOK", "SEK"];
    private static readonly string[] Dollars = ["AUD", "CAD", "HKD", "NZD", "SGD", "USD"];

    // Upper case only: "try", "mad" and "ron" are words.
    private const string Codes =
        "AED|AUD|BGN|BRL|CAD|CHF|CNY|CZK|DKK|EGP|EUR|GBP|HKD|HUF|ILS|INR|ISK|JPY|MAD|NOK|NZD|PLN|RON|RSD|RUB|SEK|SGD|"
        + "TRY|UAH|USD|ZAR|ZMW";

    // Longest reading first: US$ before a bare $, cents of a named currency before bare cents.
    private static readonly Regex CurrencyPrint = new(
        $@"(?<![A-Za-z])[TKMtkm]?(?<code>{Codes})(?:[kKmMtT]|mn|bn|th)?(?![A-Za-z])"
            + @"|(?<usd>(?i:\bUS\s?(?:\$|cents?\b|dollars?\b)|\bU\.S\.\s?(?:\$|cents?\b|dollars?\b)))"
            + @"|(?<aud>\b(?:AU?)\$)|(?<cad>\b(?:CA?)\$)|(?<hkd>\bHK\$)|(?<sgd>\bSG?\$)"
            + @"|(?<eur>€|(?i:\beuro(?:s|cents?|n|a|t|ina)?\b|\bk?eur\b|ευρώ))"
            + @"|(?<gbp>£|(?i:\bpence\b|\bpounds?\b|\bsterling\b))"
            + @"|(?<pln>(?i:\bzł(?:otych|oty|ote)?\b|\bgrosz\p{L}*))"
            + @"|(?<krone>(?i:(?<!\p{L})[tm]?\.?\s?kr(?:onor|oner|ónur)?(?!\p{L})|\böre\b|\børe\b))"
            + @"|(?<dollar>\$|(?i:\bdollars?\b))"
            + @"|(?<cent>¢|(?i:\bcents?\b))",
        RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    private static readonly Regex PerShareMeasure = Pattern(
        @"\b(?:per|pr\.?) (?:\w+ )?(?:shares?|aktie|aksje|azione|acção|ação)\b|\bpor acci[oó]n\b|\bpar (?:\w+ )?action\b"
            + @"|\bje aktie\b|\bper (?:\w+ )?aandeel\b|\bna (?:\w+ )?akcj|osakekohta|/\s?osake\b|\bEPS\b"
    );

    // "DKK million", "US$000", "£m", "TSEK", "kCHF", "Mkr": a table's money unit names the currency of its lines.
    private static readonly Regex MoneyScale = Pattern(
        @"\G\s*[’'`´(]*\s*(?:000|k\b|mn?\b|bn\b|million|thousand)"
    );
    private static readonly Regex PenceMark = Pattern(@"^\)?\s?p\b(?!\.)");
    private static readonly Regex Letters = Pattern(@"\p{L}{2,}");

    public static IReadOnlyCollection<string> ReadCurrency(IElement figure)
    {
        // Several numbers of one row print the unit once, so a closing bracket or note mark may stand between.
        var after = JoinedFollowing(figure);
        if (
            CurrencyPrint.Match(after) is { Success: true } next
            && after[..next.Index].All(c => !char.IsLetterOrDigit(c) && c is not (',' or ';'))
        )
            return Means(next);
        if (PenceMark.IsMatch(after))
            return ["GBP"];

        // The first words above a row of numbers are its label.
        var label = true;
        foreach (var (line, isOwn) in Lines(figure).Take(MaxCurrencyLines))
        {
            var matches = CurrencyPrint.Matches(line);
            if (isOwn)
            {
                if (
                    matches.LastOrDefault() is { } last
                    && line[(last.Index + last.Length)..].All(c => !char.IsLetterOrDigit(c))
                )
                    return Means(last);
                if (line.Length <= MaxLabelLength && matches.Count > 0)
                    return Agreed(matches);
            }
            var isText = Letters.IsMatch(line);
            if (matches.Count > 0 && !isOwn)
            {
                if (label && line.Length <= MaxLabelLength && !UntaggedFigure.IsMatch(line))
                    return Agreed(matches);
                if (
                    line.Length <= MaxHeadingLength
                    && !UntaggedFigure.IsMatch(line)
                    && (PerShareMeasure.IsMatch(line) || StatesUnit(line, matches))
                )
                    return Agreed(matches);
            }
            if (isText)
                label = false;
        }
        return [];
    }

    private static bool StatesUnit(string line, MatchCollection matches) =>
        !Letters.IsMatch(CurrencyPrint.Replace(line, " "))
        || matches.Any(match =>
            MoneyScale.IsMatch(line, match.Index + match.Length)
            || match.Groups["code"] is { Success: true } code && code.Index > match.Index
            || match.Groups["krone"].Success && "tm".Contains(char.ToLowerInvariant(match.Value[0]))
        );

    private static IReadOnlyCollection<string> Agreed(MatchCollection matches)
    {
        var agreed = Means(matches[0]).ToHashSet(StringComparer.Ordinal);
        foreach (var match in matches.Skip(1))
            agreed.IntersectWith(Means(match));
        return agreed;
    }

    private static IReadOnlyCollection<string> Means(Match match) =>
        match.Groups["code"].Success ? [match.Groups["code"].Value]
        : match.Groups["usd"].Success ? ["USD"]
        : match.Groups["aud"].Success ? ["AUD"]
        : match.Groups["cad"].Success ? ["CAD"]
        : match.Groups["hkd"].Success ? ["HKD"]
        : match.Groups["sgd"].Success ? ["SGD"]
        : match.Groups["eur"].Success ? ["EUR"]
        : match.Groups["gbp"].Success ? ["GBP"]
        : match.Groups["pln"].Success ? ["PLN"]
        : match.Groups["krone"].Success ? Kroner
        : match.Groups["dollar"].Success ? Dollars
        : [.. Dollars, "EUR", "ZAR"];

    // The first printed words after the figure, up to the next figure.
    private static string JoinedFollowing(IElement figure)
    {
        var text = new StringBuilder();
        INode node = figure;
        INode block = null;
        for (var visited = 0; visited < MaxCurrencyNodes; visited++)
        {
            while (node.NextSibling == null)
            {
                node = node.Parent;
                if (node == null)
                    return Joined(text);
            }
            node = node.NextSibling;
            while (!IsFact(node) && !IsUnprinted(node) && node.FirstChild != null)
                node = node.FirstChild;
            if (IsFact(node))
                break;
            if (node is not IText { Data: var data })
                continue;
            var own = Block(node);
            if (block != null && own != block)
            {
                if (!string.IsNullOrWhiteSpace(text.ToString()))
                    break;
                text.Append(' ');
            }
            block = own;
            text.Append(data);
        }
        return Joined(text);
    }

    // The printed lines before the figure, nearest first. The first is what stands before it on its own line.
    private static IEnumerable<(string Line, bool IsOwn)> Lines(IElement figure)
    {
        var parts = new List<string>();
        INode node = figure;
        var block = Block(figure);
        var row = figure.Closest("tr");
        var isOwn = true;
        for (var visited = 0; visited < MaxCurrencyNodes; visited++)
        {
            while (node != null && node.PreviousSibling == null)
                node = node.Parent;
            if (node == null)
                break;
            node = node.PreviousSibling;
            while (!IsUnprinted(node) && node.LastChild != null)
                node = node.LastChild;
            if (IsUnprinted(node) || node is not IText { Data: var data })
                continue;
            var own = Block(node);
            if (own != block)
            {
                // The cells of the figure's own row are one line.
                var sameRow = isOwn && row != null && row.Contains(node);
                if (sameRow)
                    parts.Add(" ");
                else
                {
                    if (Joined(parts) is { Length: > 0 } line)
                        yield return (line, isOwn);
                    parts.Clear();
                    isOwn = false;
                }
                block = own;
            }
            parts.Add(data);
        }
        if (Joined(parts) is { Length: > 0 } rest)
            yield return (rest, isOwn);
    }

    private static INode Block(INode node)
    {
        var parent = node.Parent;
        while (
            parent is IElement element
            && (
                InlineElements.Contains(element.LocalName)
                || element.LocalName.StartsWith("ix:", StringComparison.OrdinalIgnoreCase)
            )
        )
            parent = parent.Parent;
        return parent;
    }

    private static string Joined(List<string> parts) =>
        Joined(new StringBuilder().AppendJoin("", parts.AsEnumerable().Reverse()));

    private static string Joined(StringBuilder text) =>
        string.Join(
            ' ',
            text.ToString().Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
        );
}
