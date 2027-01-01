using System.Net;
using System.Text.RegularExpressions;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Reads the exact name of the one vehicle a footnote's words begin with. The name keeps every word
/// that tells two vehicles apart (a number, a date, a beneficiary); words that describe a vehicle
/// without naming it, name several, or end where the sentence leaves the name unclear give none.
/// </summary>
internal static partial class InsiderVehicleNames
{
    /// <summary>Two notes of one filing give the short name to different vehicles.</summary>
    public const string Competing = null;

    /// <summary>The filing defines the short name, but not for one vehicle it names in full.</summary>
    public const string Unclear = "";

    private const int LongestName = 18;

    private const RegexOptions AnyCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly HashSet<string> LegalForms = Set(
        "LLC LP LLP LLLP INC CORP LTD CO SARL SA NV BV AG GMBH PLC SCA PTE"
    );

    // Words that begin a clause, never a name.
    private static readonly HashSet<string> Clauses = Set(
        "AGREEMENT PURSUANT INCLUDES INCLUDE REPRESENTS SHARES SECURITIES TRANSACTION TRANSACTIONS "
            + "REPORTED FILING JANUARY FEBRUARY MARCH APRIL JUNE JULY AUGUST SEPTEMBER OCTOBER "
            + "NOVEMBER DECEMBER"
    );

    private static readonly HashSet<string> Documents = Set("AGREEMENT SHARES SECURITIES");

    private static readonly HashSet<string> Roles = Set(
        "SPONSOR ISSUER COMPANY ADVISER ADVISOR MANAGER GENERAL PARTNER UNDERSIGNED REGISTRANT "
            + "INVESTOR REPORTING ENTITY PARENT VEHICLE HOLDER OWNER SHAREHOLDER STOCKHOLDER "
            + "PURCHASER SELLER MASTER GP GRAT LAST WILL TRADING INSTITUTIONAL SELF"
    );

    private static readonly HashSet<string> Kin = Set(
        "SPOUSE SPOUSES WIFE WIFES HUSBAND HUSBANDS CHILD CHILDREN CHILDRENS SON SONS DAUGHTER "
            + "DAUGHTERS MOTHER FATHER PARENT PARENTS BROTHER SISTER SIBLING SIBLINGS DESCENDANTS "
            + "GRANDCHILDREN FAMILY HOUSEHOLD"
    );

    // Small words that stand inside a name: "Trust for the benefit of Jane Doe".
    private static readonly HashSet<string> Joins = new(StringComparer.OrdinalIgnoreCase)
    {
        "of",
        "for",
        "and",
        "the",
        "de",
        "f/b/o",
        "fbo",
        "dated",
        "dtd",
        "u/a/d",
        "u/a",
        "u/t/d",
        "benefit",
        "&",
    };

    private static readonly string[] Months =
    [
        "JAN",
        "FEB",
        "MAR",
        "APR",
        "MAY",
        "JUN",
        "JUL",
        "AUG",
        "SEP",
        "OCT",
        "NOV",
        "DEC",
    ];

    private static HashSet<string> Set(string words) => [.. words.Split(' ')];

    /// <summary>The note as the filer wrote it, without the marks its storage added.</summary>
    public static string Plain(string note) =>
        WebUtility.HtmlDecode(note ?? "").Replace("\"\"", "\"");

    /// <summary>
    /// A name as comparable words: legal forms shortened and dates written one way, so "dtd
    /// 10/5/2009" is "dated 10/5/09".
    /// </summary>
    public static string Key(string name)
    {
        var words = string.Join(
            ' ',
            InsiderHolderNames
                .ShortenLegalForms(InsiderHolderNames.SplitWords(name))
                .Select(word => word.Word)
        );
        words = Dated().Replace(words, "DATED");
        words = SpelledDate()
            .Replace(
                words,
                date =>
                    $"{Array.IndexOf(Months, date.Groups[1].Value[..3]) + 1} {date.Groups[2].Value}"
            );
        words = NumberedDate()
            .Replace(
                words,
                date =>
                    $"{int.Parse(date.Groups[1].Value)} {int.Parse(date.Groups[2].Value)} {FullYear(date.Groups[3].Value)}"
            );
        return words.StartsWith("THE ", StringComparison.Ordinal) ? words[4..] : words;
    }

    private static string FullYear(string year) =>
        year.Length == 4 ? year
        : int.Parse(year) > 40 ? "19" + year
        : "20" + year;

    /// <summary>
    /// The exact name <paramref name="text"/> begins with and the words behind it, or null when it
    /// names no vehicle exactly.
    /// </summary>
    public static InsiderVehicleName Read(string text, InsiderVehicleAliases aliases)
    {
        text = LeadingThe().Replace(text.Trim(), "");
        var trustee = Trustee().Match(text);
        // "Jane Doe as trustee of the Doe Trust" is the trust, unless the name ended before.
        if (
            trustee.Success
            && !NameEnd()
                .Matches(text[..trustee.Length])
                .Any(end => end.Index + end.Length < trustee.Length && !AsRole().IsMatch(end.Value))
        )
            text = LeadingThe().Replace(text[trustee.Length..], "");
        text = LeadingThe().Replace(ThroughVehicle().Replace(text, ""), "");
        if (Cut(text) is not var (written, rest))
            return null;
        written = Quotes().Replace(TrailingTrustee().Replace(written, ""), "").Trim(' ', ',');
        var key = Key(written);
        var words = key.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is 0 or > LongestName || NamesSecond(rest))
            return null;
        if (aliases.Here.TryGetValue(key, out var entity))
            return string.IsNullOrEmpty(entity) ? null : new InsiderVehicleName(entity, rest);
        if (aliases.Before.Contains(key))
            return null;
        if (!IsName(written, key, words) || EndsInAbbreviation(written, rest, text))
            return null;
        var alias = Bracket().Match(rest) is { Success: true, Index: 0 } bracket
            ? ShortName().Match(bracket.Groups[1].Value.Trim())
            : Match.Empty;
        return new InsiderVehicleName(
            alias.Success ? Numbered(key, alias.Groups[1].Value) : key,
            rest
        );
    }

    // The distinctive words must be the filer's own capitals, and a comma inside a name stands
    // before a legal form, a date or another qualifier.
    private static bool IsName(string written, string key, string[] words)
    {
        if (
            NotName().IsMatch(written)
            || NamesSeveral(written)
            || written[0] is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            || Clauses.Contains(words[0])
            || words.Any(Documents.Contains)
            || (Kin.Contains(words[^1]) && !InsiderHolderNames.IsEntity(key))
        )
            return false;
        // "H&S", "P&O": one mark, though its letters alone are none.
        if (
            !Ampersand().IsMatch(written)
            && (
                !InsiderHolderNames.IsSpecific(key)
                || words.All(IsKind)
                || !written
                    .Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
                    .Any(IsDistinctive)
            )
        )
            return false;
        return !Alternatives().IsMatch(written)
            && !JoinsEntity(written)
            && written.Split(',').Skip(1).All(IsQualifier);
    }

    private static bool IsKind(string word) =>
        word.Length == 1
        || word.All(char.IsAsciiDigit)
        || InsiderHolderNames.IsGeneric(word)
        || Roles.Contains(word);

    private static bool IsDistinctive(string word)
    {
        if (word[0] is not ((>= 'A' and <= 'Z') or (>= '0' and <= '9')))
            return false;
        var key = Key(word);
        return key.Length > 1 && !InsiderHolderNames.IsGeneric(key) && !Roles.Contains(key);
    }

    private static bool IsQualifier(string part)
    {
        var first = Key(part).Split(' ')[0];
        return first.Length > 0
            && (
                LegalForms.Contains(first)
                || first.All(char.IsAsciiDigit)
                || Qualifier().IsMatch(part)
            );
    }

    // "Acme Fund LP and ...": what stands before the "and" is an entity of its own.
    private static bool JoinsEntity(string written) =>
        And().Match(written) is { Success: true } and
        && InsiderHolderNames.IsEntity(Key(written[..and.Index]));

    private static bool EndsInAbbreviation(string written, string rest, string text)
    {
        if (!NothingMore().IsMatch(rest))
            return false;
        var last = Abbreviation().Match(written).Groups[1].Value;
        return last.Length > 0
            && char.IsUpper(last[0])
            && !last.All(char.IsUpper)
            && !LegalForms.Contains(Key(last))
            && Regex.IsMatch(text, $@"\b{last}\.");
    }

    /// <summary>The name <paramref name="text"/> begins with and what follows, or null.</summary>
    public static (string Name, string After)? Cut(string text)
    {
        for (var start = 0; ; )
        {
            var end = NameEnd().Match(text, start);
            var bracket = Bracket().Match(text, start);
            if (end.Success && (!bracket.Success || end.Index <= bracket.Index))
                return (text[..end.Index].Trim(' ', ','), text[end.Index..]);
            if (!bracket.Success)
                return null;
            var inside = bracket.Groups[1].Value.Trim();
            var after = bracket.Index + bracket.Length;
            if (ShortName().IsMatch(inside) || AsideInBrackets().IsMatch(inside))
                // The name goes on behind its short name: 'Doe Trust ("Trust") dated ...'.
                return Qualifier().IsMatch(text[after..])
                    ? null
                    : (text[..bracket.Index].Trim(' ', ','), text[bracket.Index..]);
            start = after;
        }
    }

    // Several vehicles at once: "the Acme Investment Funds", never "Acme Investors (2020) L.P.".
    private static bool NamesSeveral(string written)
    {
        var head = Beneficiary().Split(written)[0];
        return Plural()
            .Matches(head)
            .Any(plural =>
                char.IsLower(plural.Value[0])
                || head[(plural.Index + plural.Length)..].Trim(' ', '.', ',', '"', '”').Length == 0
            );
    }

    // "Fund I LP and Fund II LP", "Fund I, the Fund II and the Fund III", "Adviser LP or by the
    // funds it manages": the shares are not the first one's alone.
    private static bool NamesSecond(string rest)
    {
        if (SecondGroup().IsMatch(rest))
            return true;
        var second = SecondHolder().Match(rest);
        if (!second.Success)
            return false;
        var name = second.Groups[1].Value;
        var key = Key(Cut(name + " is") is var (written, _) ? written : name);
        return InsiderHolderNames.IsEntity(key) && !NoHolder().IsMatch(key);
    }

    // Trusts of one name told apart by their short names: 'Doe Revocable Trust ("Trust 2")'.
    private static string Numbered(string key, string alias)
    {
        var words = key.Split(' ');
        var numbers = Key(alias)
            .Split(' ')
            .Where(word =>
                word.Length is 1 or 2 && word.All(char.IsAsciiDigit) && !words.Contains(word)
            )
            .ToList();
        return numbers.Count == 0 ? key : $"{key} NO {string.Join(' ', numbers)}";
    }

    /// <summary>
    /// The short names the notes of one filing define, each with the one vehicle it stands for,
    /// <see cref="Unclear"/> or <see cref="Competing"/>.
    /// </summary>
    public static Dictionary<string, string> Definitions(IEnumerable<string> notes)
    {
        var defined = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var note in notes.Select(Plain).Distinct())
        {
            foreach (Match bracket in Bracket().Matches(note))
            {
                var inside = bracket.Groups[1].Value;
                var match = ShortName().Match(inside.Trim());
                if (!match.Success)
                {
                    // Given to a group, or reworded: '(together, the "Funds")'.
                    foreach (Match quoted in Quoted().Matches(inside))
                    {
                        var several = Key(quoted.Groups[1].Value);
                        defined[several] = defined.ContainsKey(several) ? Competing : Unclear;
                    }
                    continue;
                }
                var written = match.Groups[1].Value;
                var alias = Key(written);
                if (alias.Length == 0)
                    continue;
                var entity = EntityBefore(note[..bracket.Index], alias);
                entity = entity == null ? Unclear : Numbered(entity, written);
                defined[alias] =
                    Plural().IsMatch(written)
                    || (defined.TryGetValue(alias, out var earlier) && earlier != entity)
                        ? Competing
                        : entity;
            }
        }
        return defined;
    }

    // The exact name that ends right before a bracket, read backwards over capitals.
    private static string EntityBefore(string text, string alias)
    {
        var words = Spaces().Split(Description().Replace(text.TrimEnd(), "").TrimEnd(' ', ','));
        var start = words.Length;
        while (start > 0 && (IsSpace(words[start - 1]) || StandsInName(words[start - 1])))
            start--;
        while (start < words.Length && (IsSpace(words[start]) || Joins.Contains(words[start])))
            start++;
        var before = string.Concat(words[..start]);
        // Only the part behind the last comma that is no legal form's.
        var parts = string.Concat(words[start..]).Trim().Split(',');
        var first = parts.Length - 1;
        while (first > 0 && (Key(parts[first]).Length == 0 || IsQualifier(parts[first])))
            first--;
        var written = LeadingClause().Replace(string.Join(',', parts[first..]).Trim(), "");
        var key = Key(written);
        var keyWords = key.Split(' ');
        if (
            key.Length == 0
            || JoinsEntity(written)
            || Clauses.Contains(keyWords[0])
            || keyWords.Any(Documents.Contains)
        )
            return null;
        // '"the general partner of X" ("GP")' names X only for a short name made of X's own words.
        var aliasWords = alias.Split(' ');
        if (
            RoleOf().IsMatch(before)
            && !(
                aliasWords.Length > 1 && keyWords.Take(aliasWords.Length).SequenceEqual(aliasWords)
            )
        )
            return null;
        return InsiderHolderNames.IsSpecific(key) && !Plural().IsMatch(written) ? key : null;
    }

    private static bool IsSpace(string word) => string.IsNullOrWhiteSpace(word);

    private static bool StandsInName(string word) =>
        !QuoteOrBracket().IsMatch(word)
        && (Capital().IsMatch(word) || Joins.Contains(word) || ShortForm().IsMatch(word));

    /// <summary>Whether the words begin with this name, its legal form left out by either.</summary>
    private static bool BeginsWith(string text, string vehicle)
    {
        var name = Base(vehicle).Split(' ');
        if (Key(Head(text)).Split(' ').Take(name.Length).SequenceEqual(name))
            return true;
        if (Cut(text) is not var (written, _))
            return false;
        var words = Key(written).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && WithoutForm(words).SequenceEqual(WithoutForm(name));
    }

    /// <summary>
    /// Whether the words begin with this name and no second holder behind it. A list that gives the
    /// next one a count of its own ("... and (ii) 12,000 shares held by") names each alone.
    /// </summary>
    public static bool NamesAlone(string text, string vehicle) =>
        BeginsWith(text, vehicle)
        && (Cut(text) is not var (_, rest) || NextCount().IsMatch(rest) || !NamesSecond(rest));

    /// <summary>Whether the words begin with exactly this name.</summary>
    public static bool BeginsWithExactly(string text, string vehicle)
    {
        var name = Base(vehicle).Split(' ');
        return Key(Head(text)).Split(' ').Take(name.Length).SequenceEqual(name);
    }

    /// <summary>Whether two names are one, a legal form left out by either aside.</summary>
    public static bool Alike(string left, string right)
    {
        var (shorter, longer) = left.Length <= right.Length ? (left, right) : (right, left);
        return shorter == longer
            || (
                longer.StartsWith(shorter + " ", StringComparison.Ordinal)
                && longer[(shorter.Length + 1)..].Split(' ').All(LegalForms.Contains)
            );
    }

    /// <summary>The vehicle's name without the beneficiary that tells it apart.</summary>
    public static string Base(string vehicle) => vehicle.Split(" / ")[0];

    // Far more than the longest name takes, and a note can run to thousands of letters.
    private static string Head(string text) => text.Length > 400 ? text[..400] : text;

    private static IEnumerable<string> WithoutForm(string[] words) =>
        words.Length > 2 && LegalForms.Contains(words[^1]) ? words[..^1] : words;

    /// <summary>The share counts the words state, each with where it ends.</summary>
    public static IEnumerable<(Match Written, long Shares)> Counts(string words) =>
        Count()
            .Matches(words)
            .Select(match => (match, Shares: ReadCount(match.Groups[1].Value)))
            .Where(count => !IsYear(count.Shares));

    internal static long ReadCount(string written) => long.Parse(written.Replace(",", ""));

    // A number that reads as a year is a date in the sentence, not a count.
    internal static bool IsYear(long number) => number is >= 1900 and <= 2100;

    internal const string CountPattern = @"(?<![\w$.])(\d{1,3}(?:,\d{3})+|\d{4,12})(?![\w%]|\.\d)";

    [GeneratedRegex(CountPattern)]
    private static partial Regex Count();

    [GeneratedRegex(@"\b(?:DTD|DATE|DATED AS OF|AS OF)\b")]
    private static partial Regex Dated();

    [GeneratedRegex(
        @"\b(JAN(?:UARY)?|FEB(?:RUARY)?|MAR(?:CH)?|APR(?:IL)?|MAY|JUNE?|JULY?|AUG(?:UST)?|SEPT?(?:EMBER)?|OCT(?:OBER)?|NOV(?:EMBER)?|DEC(?:EMBER)?) (\d{1,2} \d{4})\b"
    )]
    private static partial Regex SpelledDate();

    [GeneratedRegex(@"\b(0?[1-9]|1[0-2]) (0?[1-9]|[12]\d|3[01]) (\d{4}|\d{2})\b(?! \d)")]
    private static partial Regex NumberedDate();

    [GeneratedRegex(@"^(?:the\s+)+", AnyCase)]
    private static partial Regex LeadingThe();

    [GeneratedRegex(
        @"^.{0,80}?(?:\bas|,)\s+(?:the\s+)?(?:sole\s+|a\s+)?(?:co-?\s*)?trustees?\s+(?:of|for|under)\s+",
        AnyCase | RegexOptions.Singleline
    )]
    private static partial Regex Trustee();

    [GeneratedRegex(@"^,?\s+as\b")]
    private static partial Regex AsRole();

    [GeneratedRegex(
        @"^(?:(?:Mr|Ms|Mrs|Dr)\.|the\s+reporting\s+person|reporting\s+person)[^,;]{0,40}?\s+through\s+",
        AnyCase
    )]
    private static partial Regex ThroughVehicle();

    [GeneratedRegex(@",\s+[A-Z][^,\d]*,\s+(?:as\s+)?(?:co-?)?trustees?\s*\.?\s*$", AnyCase)]
    private static partial Regex TrailingTrustee();

    [GeneratedRegex("^[\"“”]+|[\"“”]+$")]
    private static partial Regex Quotes();

    private const string MonthNames =
        "(?:January|February|March|April|May|June|July|August|September|October|November|December)";

    // Where a name ends: a stop, a clause about the vehicle or the shares, or the next subject. A
    // full stop ends it only behind a whole word, and "on" a date only where it is no trust's.
    [GeneratedRegex(
        """
            (?:
              \s*[;:]|\s*\.?\s*$|(?<=(?-i:[A-Z]{2}|&[A-Z]|[a-z0-9]{2}))\.\s+(?=(?-i:[A-Z])|the\s+reporting\b)
             |\s*,?\s+(?:and\s+)?(?:of|for|over|as\ to|in|to|with\ respect\ to)\s+(?:which|whom)\b
             |\s*,?\s+(?:which|who|whose|whom|where|that)\b
             |\s*,\s+(?:an?|the|each|both|its|his|her|their|but|with\ respect|as\ to|is|are|was|were|has|have|(?-i:may)|can|and\ (?:the\ )?(?:reporting|(?-i:may)|is|has|as\ such|therefore|accordingly|disclaims?|mr|ms|mrs|dr|he|she)|as\ (?:such|the\ result|a\ result))\b
             |\s+(?:is|are|was|were|has|have|had|(?-i:may)|can|could|would|should|must|will|shall|disclaims?|serves?|acts?|wholly)\b
             |\s+(?:as\ of|pursuant|following|after|immediately|prior\ to|with\ respect|except|by\ virtue|other\ than|as\ a\ result|as\ described|as\ reported|reported|described|at\ the\ time)\b
             |\s+and\s+(?:also\s+)?indirectly\b|\s*,?\s+(?:formerly|f/k/a)\b
             |(?<!restated)(?<!amended)(?<!dated)(?<!created)(?<!established)\s+on\s+
            """
            + MonthNames
            + """
                 |\s+and\s+(?:(?:is|are|(?-i:may)|has|have|as\ such|therefore|accordingly|disclaims?)\b|(?:the\ )?reporting\s+persons?\s+(?:is|are|(?-i:may)|has|have|disclaims?|serves?)\b)
                )
                """,
        AnyCase | RegexOptions.IgnorePatternWhitespace
    )]
    private static partial Regex NameEnd();

    [GeneratedRegex(@"\s*\(([^()]*)\)")]
    private static partial Regex Bracket();

    [GeneratedRegex(
        """^\s*(?:the\s+|hereinafter,?\s+|hereafter,?\s+|referred to as\s+)?["“”]+\s*(?:the\s+)?([^"“”]{1,60}?)["“”]*\s*$""",
        AnyCase
    )]
    private static partial Regex ShortName();

    [GeneratedRegex(
        """["“”]|^(?:formerly|f/k/a|the|an?|each|collectively|together|\d{1,2}\b|[ivx]{1,4}\b)"""
    )]
    private static partial Regex AsideInBrackets();

    [GeneratedRegex("""["“”]+([^"“”]{1,60}?)["“”]+""")]
    private static partial Regex Quoted();

    [GeneratedRegex(
        @"^\s*,?\s*(?:\(?\s*(?:as\s+(?:further\s+)?(?:amended|restated)|dated|dtd|date|created|established|u/|uta|utd|ua\b|under\b|f/b/o|fbo|for\s+the\s+benefit|no\.|number|series|class|account|acct|ii|iii|iv|v\b|\d)|\#)",
        AnyCase
    )]
    private static partial Regex Qualifier();

    [GeneratedRegex(
        "^(?:an?|certain|various|several|one|two|three|four|five|his|her|their|its|such|each|both|these|those|other|my|all|any|either|another|some|multiple|separate|this|that|it|them|him|itself|members?|trusts|entities|funds|affiliates?|reporting|undersigned|issuer|company|spouse|wife|husband|immediate|minor|custodial|custodian|subsidiaries|persons?|mr|ms|mrs|dr)\\b",
        AnyCase
    )]
    private static partial Regex NotName();

    [GeneratedRegex(
        @"\b(?:trusts|funds|entities|partnerships|accounts|persons|vehicles|clients|affiliates|subsidiaries|GRATs|LLCs|parties|holders|companies|individuals|members|investors|foundations|estates|plans|corporations)\b",
        AnyCase
    )]
    private static partial Regex Plural();

    [GeneratedRegex(
        @"\s*,?\s+(?:for\s+(?:the\s+)?(?:benefit|account)|f/b/o|fbo|u/|dated|dtd|under)\b",
        AnyCase
    )]
    private static partial Regex Beneficiary();

    [GeneratedRegex(@"^\s*(?:\([^()]*\))?\s*,?\s*and\s+(?:\([a-z0-9]+\)\s*)?\d{1,3}(?:,\d{3})+\b")]
    private static partial Regex NextCount();

    private const string AndThen =
        @"^\s*(?:\([^()]*\))?\s*(?:,|,?\s*(?:&|(?:and/or|and|or|as\s+well\s+as|together\s+with|along\s+with|plus)\b))\s+(?:(?:by|in|through|directly|indirectly|held|owned)\s+)*";

    [GeneratedRegex(AndThen + @"(?:the\s+)?(?-i:(?=[A-Z0-9(]))([^.;]{2,90})", AnyCase)]
    private static partial Regex SecondHolder();

    [GeneratedRegex(
        AndThen
            + @"(?:(?:the|its|their|his|her|one\s+or\s+more|certain|various|several|other|related|private|investment|affiliated|managed)\s+)*(?:funds|vehicles|entities|accounts|affiliates|trusts|partnerships|subsidiaries)\b",
        AnyCase
    )]
    private static partial Regex SecondGroup();

    // A person, or what the first one is: "X GP LLC, the General Partner of X LP".
    [GeneratedRegex(
        @"^(?:(?:SOLE|MANAGING|ULTIMATE|INVESTMENT|CO) )*(?:REPORTING|MR|MS|MRS|DR|ISSUER|COMPANY|SPONSOR|PARENT|GENERAL PARTNER|PARTNER|MEMBER|MANAGERS?|ADVIS[EO]R|TRUSTEE|DIRECTOR|OWNER|HOLDER|BENEFICIARY)\b"
    )]
    private static partial Regex NoHolder();

    [GeneratedRegex(@"\b[A-Z0-9]+&[A-Z0-9]+\b")]
    private static partial Regex Ampersand();

    [GeneratedRegex(
        @"\band/or\b|\bor\b|\brespectively\b|\b(?:as\s+well\s+as|together\s+with|along\s+with)\b",
        AnyCase
    )]
    private static partial Regex Alternatives();

    [GeneratedRegex(@"\band\b", AnyCase)]
    private static partial Regex And();

    [GeneratedRegex(@"^\s*\.?\s*$")]
    private static partial Regex NothingMore();

    [GeneratedRegex(@"(?:^|\s)([A-Za-z]{1,4})\.?\s*$")]
    private static partial Regex Abbreviation();

    [GeneratedRegex(
        @"\s*,?\s+an?\s+(?:[A-Z][a-z]+\s+(?:Islands\s+)?)?(?:exempted\s+)?(?:limited liability company|limited liability limited partnership|limited partnership|general partnership|partnership|corporation|company|trust|exempted company|statutory trust|limited company)\s*$",
        AnyCase
    )]
    private static partial Regex Description();

    [GeneratedRegex(
        @"\b(?:partner|manager|member|advis[eo]r|trustee|subsidiary|parent|affiliate|shareholder|owner|director|officer|president|beneficiary|sponsor|holder)\s+(?:of|to|for)\s*(?:the\s+|each\s+of\s+)?$",
        AnyCase
    )]
    private static partial Regex RoleOf();

    [GeneratedRegex(
        @"^(?:(?:Shares|Securities|Represents|Reflects|Consists|By|Held|Owned|On|The|Following|Includes|Each|All|These|Such)\s+)+"
    )]
    private static partial Regex LeadingClause();

    [GeneratedRegex(@"(\s+)")]
    private static partial Regex Spaces();

    [GeneratedRegex("""["“”()]""")]
    private static partial Regex QuoteOrBracket();

    [GeneratedRegex(@"^[A-Z0-9#&](?:.*[^.;:])?$", RegexOptions.Singleline)]
    private static partial Regex Capital();

    [GeneratedRegex(
        @"^(?:(?:[A-Za-z]\.)*[A-Z]\.|Inc\.|Ltd\.|Corp\.|Co\.|No\.|Jr\.|Sr\.|Dr\.|St\.),?$"
    )]
    private static partial Regex ShortForm();
}

/// <summary>An exact vehicle name and the words behind it.</summary>
internal sealed record InsiderVehicleName(string Key, string Rest);

/// <summary>
/// The short names a filing's notes define, and those the same person's earlier filings defined: a
/// short name another filing defines names nothing here.
/// </summary>
internal sealed record InsiderVehicleAliases(
    IReadOnlyDictionary<string, string> Here,
    IReadOnlySet<string> Before
)
{
    public static readonly InsiderVehicleAliases None = new(
        new Dictionary<string, string>(),
        new HashSet<string>()
    );
}
