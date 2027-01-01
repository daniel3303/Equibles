using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Equibles.Sec.FinancialFacts.BusinessLogic.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>
/// Reads the unit each tagged money figure is printed in: the statement in its table's heading, caption or column
/// headers. Reports made from a print layout hold no tables, only texts in reading order, so a statement governs the
/// figures after it until the next one or until text that belongs to another table.
/// </summary>
/// <remarks>
/// Such layouts also cut text anywhere, "(In migliaia di Eur" and "o)" or one element per word, so a space is one mark that
/// a word may hold at any place. A true word still begins and ends at one, which keeps "premio" and "in Europa" out of the
/// units. Whatever makes a statement uncertain leaves the figures without a unit: two units in one heading, another
/// currency than the figure's, whole units beside a stray word for thousands.
/// </remarks>
internal sealed class PrintedMoneyUnitReader
{
    // Column headers with years, notes and related parties put up to 270 letters between a statement and the first figure,
    // and a legend of the equity columns 440.
    private const int MaxLetters = 600;

    // An untagged table lies between a statement and the figure when more amounts than this do; a heading holds note
    // numbers and dates.
    private const int MaxAmounts = 3;

    // Untagged rows of the figure's own table.
    private const int MaxRowAmounts = 40;

    private const int MaxText = 12000;
    private const int PerShareReach = 160;
    private const int SplitReach = 40;

    // A pattern this slow has met a text it backtracks on without end; the report is then not judged.
    internal static readonly TimeSpan PatternTimeout = TimeSpan.FromSeconds(2);

    // Stands where a space, a line or a new element did.
    private const char Mark = '\u0001';
    private const string Gap = "\u0001?";
    private const string WordStart = @"(?:(?<!\p{L})|(?=\P{L}))";
    private const string WordEnd = @"(?:(?!\p{L})|(?<=\P{L}))";

    // "8 million euro" is an amount, "2025 Mio. €" a column.
    private const string NoAmountBefore =
        @"(?:(?<![\d.,]\u0001?)|(?<=(?<!\d)(?:19|20)\d\d\u0001?))";

    private static readonly string[] Dollars =
    [
        "USD",
        "AUD",
        "CAD",
        "HKD",
        "NZD",
        "SGD",
        "TWD",
        "BMD",
    ];

    internal static bool IsDollar(string currency) => Dollars.Contains(currency);

    private static readonly string[] Crowns = ["DKK", "SEK", "NOK", "ISK"];

    // Codes a second, untagged currency is headed with. Its statement ends the one before it.
    private static readonly string[] OtherCodes =
    [
        "EUR",
        "GBP",
        "PLN",
        "CHF",
        "CZK",
        "HUF",
        "RON",
        "JPY",
        "CNY",
        "INR",
        "ZAR",
        "TRY",
    ];

    // A currency's own signs and words; a report also writes the code its tags use.
    private static readonly (string[] Words, string[] Codes)[] Currencies =
    [
        (["€", "euro", "euros", "euro's", "euroa", "eurot"], ["EUR"]),
        (["£", "poundssterling", "poundsterling", "sterling"], ["GBP"]),
        (
            ["$", "us$", "a$", "c$", "hk$", "nz$", "s$", "dollars", "usdollars", "u.s.dollars"],
            Dollars
        ),
        (
            [
                "kr",
                "kr.",
                "kroner",
                "kronor",
                "kronur",
                "danishkroner",
                "danskekroner",
                "swedishkronor",
                "swedishkrona",
                "svenskakronor",
                "norwegiankroner",
                "norskekroner",
            ],
            Crowns
        ),
        (["zł", "złotych", "złote", "zlotych"], ["PLN"]),
        (["swissfrancs", "francssuisses", "schweizerfranken"], ["CHF"]),
    ];

    private static readonly string Thousand = Words(words => words.Thousand);
    private static readonly string Million = Words(words => words.Million);
    private static readonly string Billion = Words(words => words.Billion);
    private static readonly string In = Words(words => words.In);
    private static readonly string Of = Words(words => words.Of);
    private static readonly string Whole = Words(words => words.Whole);
    private static readonly string OneThousand = AnyOf("1000", "1.000", "1,000");
    private static readonly string OneMillion = AnyOf("1.000.000", "1,000,000");

    // The billion words come first: "miles de millones" also holds a word for thousands and one for millions.
    private static readonly string Scale =
        $"(?:(?<billion>{Billion})|(?<million>{Million}|{OneMillion})|(?<thousand>{Thousand}|{OneThousand}))";

    private static readonly Regex ScaleWord = Pattern(
        $"{WordStart}(?:{Billion}|{Million}|{Thousand}){WordEnd}"
    );
    private static readonly Regex LeadingScale = Pattern(
        $@"^{Gap}\)?{Gap}(?:{Billion}|{Million}|{Thousand}){WordEnd}"
    );
    private static readonly Regex PerShare = Pattern(
        $"{WordStart}(?:{Words(words => words.PerShare)})"
    );
    private static readonly Regex Amount = Pattern(@"\d[.,]\d");
    private static readonly Regex Date = Pattern(@"\d{1,2}[./-]\d{1,2}[./-]\d{2,4}");

    // "loans in EUR and GBP", "a profit in euro 5.2": a heading ends after its unit, or a date or a capital follows.
    private static readonly Regex Continues = Pattern(
        @"\G\u0001?(?:\p{Ll}|(?!(?:19|20)\d\d|\d{1,2}\u0001?[./-]\u0001?(?:\d{1,2}[./-]|\p{L}))\d)",
        RegexOptions.None
    );

    // They hold the report's own currencies, so each reader has its own.
    private readonly Regex[] _scaled;
    private readonly Regex[] _whole;
    private readonly StringBuilder _text = new();
    private readonly List<PrintedMoneyFigure> _figures = [];
    private Heading _current;
    private int _statements;
    private bool _isCut;
    private bool _awaitsScale;

    private PrintedMoneyUnitReader(IEnumerable<string> reportCurrencies)
    {
        var codes = reportCurrencies
            .Concat(OtherCodes)
            .Concat(Dollars)
            .Concat(Crowns)
            .Distinct()
            .ToArray();
        // A code is written in capitals: "in try" names no lira.
        var currency =
            $"(?<currency>(?-i:(?<code>{AnyOf(codes)}))|{AnyOf([.. Currencies.SelectMany(c => c.Words)])})";
        _scaled =
        [
            // "in migliaia di euro", "Mio. €", "tys. zł", "1.000 kr."
            UnitPattern($@"{NoAmountBefore}{Scale}{Gap}\.?{Gap}(?:(?:{Of}){Gap})?{currency}"),
            // "DKK million", "£’000", "EUR in thousands", "Euro/000", "€m"
            UnitPattern(
                $@"{currency}{Gap}(?:(?:{In}){Gap})?/?{Gap}(?:(?<thousand>['’‘´`]?{Gap}000{Gap}['’]?s?)|{Scale}|(?<million>mn?)|(?<thousand>[kt]))(?![.,]?\d)"
            ),
            // "TEUR", "k€", "mDKK", "t.kr."
            UnitPattern(
                $@"(?:(?<thousand>[kt])|(?<million>mn?)|(?<billion>md|bn)){Gap}\.?{Gap}{currency}"
            ),
            // "(in thousands)", "Amounts in millions": the currency may be named elsewhere.
            UnitPattern(
                $@"(?:\([\p{{L}}\u0001]{{0,30}}|{AnyOf("amounts", "figures", "expressed")}){WordStart}(?:{In}){Gap}{Scale}{WordEnd}(?!{Gap}(?:{Of}){WordEnd})"
            ),
        ];
        _whole =
        [
            // "in euro", "(EUR)", "unità di euro"
            UnitPattern(
                $@"(?:\({Gap}(?:(?:{In}){Gap})?|(?:{In}){Gap})(?:(?:{Whole}){Gap})?(?:(?:{Of}){Gap})?{currency}"
            ),
            // A header repeated over the columns, "£ £". One sign alone belongs to the number after it.
            UnitPattern($@"{currency}{Gap}\k<currency>"),
        ];
    }

    private static Regex UnitPattern(string pattern) => Pattern(WordStart + pattern + WordEnd);

    /// <summary>
    /// The report's money figures in reading order, each with the unit it stands under. <paramref name="facts"/> holds what
    /// the parser read from each tag; a tag it read nothing from is no figure.
    /// </summary>
    public static List<PrintedMoneyFigure> Read(
        IDocument report,
        IReadOnlyDictionary<IElement, ParsedXbrlFact> facts,
        CancellationToken cancellationToken
    )
    {
        var currencies = facts
            .Values.Select(fact => fact.Unit)
            .Where(PerShareScale.IsMoney)
            .ToHashSet();
        if (currencies.Count == 0)
            return [];
        var reader = new PrintedMoneyUnitReader(currencies);
        reader.Walk(report.DocumentElement, facts, cancellationToken);
        return reader._figures;
    }

    // A loop over child lists: these documents nest deeply, and asking a node for its next sibling searches its parent.
    private void Walk(
        IElement root,
        IReadOnlyDictionary<IElement, ParsedXbrlFact> facts,
        CancellationToken cancellationToken
    )
    {
        var open = new Stack<(INodeList Children, int Next)>();
        open.Push((root.ChildNodes, 0));
        while (open.TryPop(out var level))
        {
            if (level.Next >= level.Children.Length)
                continue;
            open.Push((level.Children, level.Next + 1));
            var node = level.Children[level.Next];
            if (PrintedPerShareUnitReader.IsFact(node))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var figure = (IElement)node;
                Add(figure, facts);
                // One number can carry several tags, one inside the other.
                foreach (
                    var inner in figure
                        .Descendants<IElement>()
                        .Where(PrintedPerShareUnitReader.IsFact)
                )
                    Add(inner, facts);
            }
            else if (node is IText text)
                Add(text.Data);
            else if (node is IElement element && !IsNotShown(element))
                open.Push((element.ChildNodes, 0));
        }
        if (_awaitsScale)
            SettleOwnScale();
    }

    // The text of ix:exclude is left out of a tag that goes around it, but the page prints it.
    private static bool IsNotShown(IElement element) =>
        PrintedPerShareUnitReader.Hidden(element)
        && !PrintedPerShareUnitReader.IsNamed(element, "ix:exclude");

    private void Add(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        var isStart = true;
        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character))
            {
                isStart = true;
                continue;
            }
            if (isStart)
                _text.Append(Mark);
            isStart = false;
            _text.Append(character);
        }
        // "8 million" states its own unit, whatever its table says.
        if (_awaitsScale && _text.Length >= SplitReach)
            SettleOwnScale();
        if (_text.Length > 2 * MaxText)
        {
            _text.Remove(0, _text.Length - MaxText);
            _isCut = true;
        }
    }

    private void SettleOwnScale()
    {
        _awaitsScale = false;
        if (LeadingScale.IsMatch(_text.ToString(0, Math.Min(_text.Length, SplitReach))))
            _figures[^1] = _figures[^1] with { Unit = null };
    }

    private void Add(IElement element, IReadOnlyDictionary<IElement, ParsedXbrlFact> facts)
    {
        // Counts, percentages and per-share figures state other units; the text around them still belongs to the table.
        if (!facts.TryGetValue(element, out var fact) || !PerShareScale.IsMoney(fact.Unit))
            return;
        if (_awaitsScale)
            SettleOwnScale();
        ReadGap();
        _figures.Add(
            new PrintedMoneyFigure(fact, element.TextContent.Trim(), Governing(fact.Unit))
        );
        _awaitsScale = true;
        _text.Clear();
        _isCut = false;
    }

    private PrintedMoneyUnit Governing(string currency) =>
        _current is { Unit: { } unit } && _current.Covers(currency) ? unit : null;

    // The text since the last money figure can open a new table, with its own statement or with none.
    private void ReadGap()
    {
        if (_text.Length == 0)
            return;
        var text = _text.ToString();
        var near = Statements(text).Where(found => IsNear(text, found.End)).ToList();
        // In "goodwill was 8 million euros" the unit after the figure is that figure's, unless nothing else heads the next.
        if (_figures.Count > 0 && LeadingScale.Match(text) is { Success: true } own)
        {
            var others = near.Where(found => found.Start >= own.Length).ToList();
            near = others.Count > 0 ? others : near;
        }
        if (near.Count > 0)
        {
            var scales = near.Select(found => found.Scale).Distinct().ToList();
            var codes = near.SelectMany(found => found.Codes).ToHashSet();
            var unit = scales is [{ } scale]
                ? new PrintedMoneyUnit(++_statements, scale, near[^1].Text)
                : null;
            _current = new Heading(unit, codes);
        }
        else if (_isCut || Letters(text) > MaxLetters || Amounts(text) > MaxRowAmounts)
            _current = null;
    }

    private sealed record Heading(PrintedMoneyUnit Unit, HashSet<string> Codes)
    {
        // A statement without a currency governs every one.
        public bool Covers(string currency) => Codes.Count == 0 || Codes.Contains(currency);
    }

    // A scale of null is a statement whose unit is uncertain.
    private sealed record Found(int Start, int End, int? Scale, string[] Codes, string Text);

    private List<Found> Statements(string text)
    {
        var scaled = _scaled
            .SelectMany(pattern => pattern.Matches(text))
            .Select(match =>
                ToFound(
                    match,
                    match.Groups["thousand"].Success ? 3
                        : match.Groups["million"].Success ? 6
                        : 9
                )
            )
            .ToList();
        var whole = _whole
            .SelectMany(pattern => pattern.Matches(text))
            .Where(match =>
                !scaled.Any(other =>
                    other.Start < match.Index + match.Length && match.Index < other.End
                )
                && !Continues.IsMatch(text, match.Index + match.Length)
                && !IsPerShare(text, match)
            )
            .Select(match =>
                // "in euro" and "thousands" can be two halves of one heading.
                ToFound(match, ScaleWord.IsMatch(After(text, match)) ? null : 0)
            );
        return scaled.Concat(whole).OrderBy(found => found.End).ToList();
    }

    private static bool IsPerShare(string text, Match match) =>
        PerShare.IsMatch(text[Math.Max(0, match.Index - PerShareReach)..match.Index])
        || PerShare.IsMatch(After(text, match));

    private static string After(string text, Match match)
    {
        var end = match.Index + match.Length;
        return text[end..Math.Min(text.Length, end + SplitReach)];
    }

    private static Found ToFound(Match match, int? scale) =>
        new(
            match.Index,
            match.Index + match.Length,
            scale,
            Codes(match),
            match.Value.Replace(Mark, ' ').Trim()
        );

    private static string[] Codes(Match match)
    {
        if (!match.Groups["currency"].Success)
            return [];
        var words = match.Groups["currency"].Value.Replace(Mark.ToString(), "").Replace('’', '\'');
        return match.Groups["code"].Success
            ? [words]
            : Currencies
                .First(currency =>
                    currency.Words.Contains(words, StringComparer.InvariantCultureIgnoreCase)
                )
                .Codes;
    }

    private static bool IsNear(string text, int end) =>
        Letters(text.AsSpan(end)) <= MaxLetters && Amounts(text[end..]) <= MaxAmounts;

    private static int Letters(ReadOnlySpan<char> text)
    {
        var count = 0;
        foreach (var character in text)
            if (char.IsLetter(character))
                count++;
        return count;
    }

    // Print layouts cut numbers too.
    private static int Amounts(string text) =>
        Amount.Count(Date.Replace(text.Replace(Mark.ToString(), ""), " "));

    private static string Words(Func<PrintedUnitWords, string[]> select) =>
        AnyOf([.. PrintedUnitWords.All.SelectMany(select)]);

    // The longest first, each with room for a mark between any two characters.
    private static string AnyOf(params string[] words) =>
        string.Join(
            '|',
            words
                .Distinct()
                .OrderByDescending(word => word.Length)
                .ThenBy(word => word, StringComparer.Ordinal)
                .Select(word =>
                    string.Join(
                        Gap,
                        word.Select(character =>
                            character == '\'' ? "['’]" : Regex.Escape(character.ToString())
                        )
                    )
                )
        );

    private static Regex Pattern(string pattern, RegexOptions options = RegexOptions.IgnoreCase) =>
        new(pattern, options | RegexOptions.CultureInvariant, PatternTimeout);
}
