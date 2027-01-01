using System.Text.RegularExpressions;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// A stretch of a footnote as comparable words that still knows where the filer's punctuation and
/// small letters stood, so a name is never read out of the middle of a longer one.
/// </summary>
internal sealed partial class InsiderNoteText
{
    /// <summary>The most words a name is looked up with.</summary>
    public const int LongestName = 12;

    // Words a name may follow with nothing between. Any other word makes it the end of a longer name:
    // "SR One Capital Management", "Luther King Capital Management".
    private static readonly HashSet<string> BeforeName =
    [
        .. (
            "THE A AN OF BY TO FOR FROM WITH WITHIN THROUGH VIA IN ON AT AS AND OR NOR THAT WHICH WHO "
            + "WHOM WHOSE IS ARE WAS WERE BE IF WHEN WHERE WHILE BECAUSE SINCE EACH BOTH EITHER ONLY "
            + "SOLELY ALSO THEN THAN NOT BETWEEN AMONG UNDER OVER AGAINST ABOUT CONCERNING REGARDING "
            + "INCLUDING INCLUDES EXCLUDING EXCEPT UNLESS UNTIL UPON AFTER BEFORE DURING PER HAS HAVE HAD "
            + "MAY MR MRS MS DR HELD OWNED HOLDS OWNS MANAGED ADVISED CONTROLLED CONTROL CONTROLS "
            + "BENEFICIALLY DIRECTLY INDIRECTLY PERSON PERSONS OWNER OWNERS HOLDER HOLDERS MEMBER MEMBERS "
            + "PARTNER PARTNERS MANAGER MANAGERS ADVISER ADVISERS ADVISOR ADVISORS TRUSTEE TRUSTEES TTEE "
            + "FBO SUBSIDIARY PARENT AFFILIATE AFFILIATES ENTITY ENTITIES FUND FUNDS ACCOUNT ACCOUNTS "
            + "SPOUSE WIFE HUSBAND SON DAUGHTER FATHER MOTHER BROTHER SISTER CHILD CHILDREN DIRECTOR "
            + "OFFICER PRESIDENT EMPLOYER VEHICLE SHARES STOCK SECURITIES DESIGNATED WHEREIN WHEREBY "
            + "GRANTED CERTAIN CURRENTLY HEREBY RESPECTIVELY I II III IV V VI"
        ).Split(' '),
    ];

    // Words after a name that make it part of a longer one ("Jane Doe Roth IRA", "Doe Family Trust").
    private static readonly HashSet<string> NameParts =
    [
        .. (
            "TRUST TRUSTS IRA ROTH SEP FAMILY REVOCABLE IRREVOCABLE LIVING FOUNDATION ESTATE CHILDREN "
            + "401K LLC LP LLP INC CORP LTD CO GRAT GRANTOR RETIREMENT PROFIT PENSION PLAN CHARITABLE JR "
            + "SR II III IV V VI VII VIII IX X HOLDINGS PARTNERS CAPITAL FUND FUNDS INVESTMENTS "
            + "INVESTMENT MANAGEMENT ASSOCIATES ENTERPRISES VENTURES GROUP AFFILIATES GST DYNASTY JOINT "
            + "TOD"
        ).Split(' '),
    ];

    // Words that may follow a short name a note gives someone ("Sarissa Capital is"); before any
    // other, those words begin a longer name ("Sarissa Capital Offshore Master Fund").
    private static readonly HashSet<string> AfterAlias =
    [
        .. (
            "IS ARE WAS WERE HAS HAVE HAD HOLDS OWNS SERVES SERVED SERVING ACTS ACTING AS MAY CAN WILL "
            + "SHALL AND OR NOR TO OF ON IN WITH FOR WHICH WHO WHOSE THAT THE A AN S BY DISCLAIMS DISCLAIM "
            + "EXERCISES POSSESSES RETAINS MANAGES ADVISES PROVIDES PURSUANT ALSO BUT FROM AT OVER UNDER "
            + "THROUGH RESPECTIVELY"
        ).Split(' '),
    ];

    private readonly HashSet<int> _afterPunctuation = [];
    private readonly HashSet<int> _inSmallLetters = [];
    private readonly List<string> _words = [];

    public InsiderNoteText(string text)
    {
        foreach (var words in Punctuation().Split(text).Select(Read))
        {
            // A leading "the" is dropped as it is from a registered name.
            if (_words.Count == 0 && words is [("THE", _), ..])
                words.RemoveAt(0);
            if (words.Count == 0)
                continue;
            _afterPunctuation.Add(_words.Count);
            foreach (var (word, small) in words)
            {
                if (small)
                    _inSmallLetters.Add(_words.Count);
                _words.Add(word);
            }
        }
    }

    public IReadOnlyList<string> Words => _words;

    /// <summary>The note without the short names it gives in brackets.</summary>
    /// <remarks>
    /// <c>Cerberus Capital Management, L.P. ("CCM" and, with its affiliates, "Cerberus") holds</c>
    /// must read as the name followed by its verb.
    /// </remarks>
    public static string WithoutAliases(string note) =>
        QuotedAlias().Replace((note ?? "").Replace("\"\"", "\""), " ");

    /// <summary>The words between two marks of punctuation.</summary>
    public IEnumerable<string> Stretches() =>
        Ranges().Select(range => Join(range.Start, range.Length));

    public IEnumerable<(int Start, int Length)> Ranges()
    {
        var starts = _afterPunctuation.Order().Append(_words.Count).ToList();
        return starts.Zip(starts.Skip(1), (from, to) => (from, to - from));
    }

    public override string ToString() => Join(0, _words.Count);

    public string Join(int start, int length) => string.Join(' ', _words.GetRange(start, length));

    /// <summary>Whether the filer wrote this word in small letters.</summary>
    public bool IsSmall(int word) => _inSmallLetters.Contains(word);

    /// <summary>Whether punctuation stands before this word.</summary>
    public bool IsAfterPunctuation(int word) => _afterPunctuation.Contains(word);

    /// <summary>Whether a name can begin at this word, not being the end of a longer one.</summary>
    public bool StartsName(int start) =>
        start == 0
        || _afterPunctuation.Contains(start)
        || _inSmallLetters.Contains(start - 1)
        || BeforeName.Contains(_words[start - 1])
        // "On June 3, 2026 Fund II", but not "the Halligan 2026 New Hampshire Trust".
        || (IsNumber(_words[start - 1]) && StartsName(start - 1));

    /// <summary>Whether a name that stops before this word is whole.</summary>
    public bool EndsName(int end) =>
        end >= _words.Count || _afterPunctuation.Contains(end) || !ExtendsName(_words[end]);

    /// <summary>Whether this word right after a name makes it part of a longer one.</summary>
    public static bool ExtendsName(string next) => NameParts.Contains(next) || IsNumber(next);

    /// <summary>Whether a short name that stops before this word stands for itself.</summary>
    public bool EndsAlias(int end) =>
        end >= _words.Count
        || _afterPunctuation.Contains(end)
        || _inSmallLetters.Contains(end)
        || AfterAlias.Contains(_words[end]);

    /// <summary>Whether the words of a longer text that follow a name leave it whole.</summary>
    public static bool LeavesNameWhole(string next) => AfterAlias.Contains(next);

    // The words of one stretch, each with whether the filer wrote it in small letters.
    private static List<(string Word, bool Small)> Read(string stretch)
    {
        var written = stretch
            .Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(word =>
                InsiderHolderNames
                    .SplitWords(word)
                    .Select(part => (Word: part, Small: IsInSmallLetters(word)))
            )
            .ToList();
        return InsiderHolderNames
            .ShortenLegalForms([.. written.Select(word => word.Word)])
            .Select(word => (word.Word, written[word.Start].Small))
            .ToList();
    }

    private static bool IsNumber(string word) => word.All(char.IsAsciiDigit);

    private static bool IsInSmallLetters(string word) =>
        char.IsAsciiLetterLower(word[0]) && !word.Any(char.IsAsciiLetterUpper);

    // A comma before a legal form is inside the name, and so is an abbreviation's stop: "Fund II, L.P.
    // is".
    [GeneratedRegex(
        """[;:()\[\]"“”]|,(?!\d{3}\b)(?!\s*(?:L\.?L\.?[CP]|L\.?P|Inc|Ltd|Limited|Corp|Corporation|Co|PLC|S\.?A|N\.?V|B\.?V|AG|GmbH)\b)|(?<!\b[A-Z])\.(?=\s|$)|\|\|"""
    )]
    private static partial Regex Punctuation();

    [GeneratedRegex("""\s*\((?=[^()]*["“”])[^()]*\)""")]
    private static partial Regex QuotedAlias();
}
