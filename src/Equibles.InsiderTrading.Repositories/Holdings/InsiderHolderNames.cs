using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Reads the names filings give record holders. Two names are one only when they are the same legal
/// designation: case, punctuation, accents and the spelling of the legal form aside, every word must
/// agree, so "Fund II" never meets "Fund III" or "Fund II-A".
/// </summary>
public static partial class InsiderHolderNames
{
    private static readonly (string[] Spelled, string Short)[] LegalForms =
    [
        (["LIMITED", "LIABILITY", "COMPANY"], "LLC"),
        (["LIMITED", "PARTNERSHIP"], "LP"),
        (["INCORPORATED"], "INC"),
        (["CORPORATION"], "CORP"),
        (["COMPANY"], "CO"),
        (["LIMITED"], "LTD"),
    ];

    // Words that describe a kind of holder. A vehicle made of these alone ("By Family Trust") is a
    // different one for each insider who writes it.
    private static readonly HashSet<string> GenericWords =
    [
        .. (
            "HOLDING HOLDINGS KSOP RABBI CONTRIBUTORY CLOSELY PRIVATE LEGACY HERITAGE A AN AND AS BY FOR OF IN THE TO WITH OR HIS HER THEIR ITS HIM SELF MY "
            + "TRUST TRUSTS TTEE TRUSTEE TRUSTEES COTRUSTEE CO FAMILY SPOUSE SPOUSES SPOUSAL WIFE "
            + "WIFES HUSBAND CHILD CHILDREN CHILDRENS SON SONS DAUGHTER DAUGHTERS MINOR MINORS PARENT "
            + "PARENTS MOTHER FATHER BROTHER SISTER SIBLING HOUSEHOLD MEMBER MEMBERS IMMEDIATE "
            + "GRANDCHILD GRANDCHILDREN GRANDSON GRANDDAUGHTER IRA IRAS ROTH SEP KEOGH 401K PLAN PLANS "
            + "ESOP ESPP ESPPS SAVINGS RETIREMENT PENSION PROFIT SHARING EMPLOYEE EMPLOYEES STOCK "
            + "OWNERSHIP PURCHASE DEFERRED COMPENSATION ACCOUNT ACCOUNTS BROKERAGE LLC LP LLP INC CORP "
            + "LTD PARTNERSHIP COMPANY ENTITY ENTITIES AFFILIATE AFFILIATES FUND FUNDS FOUNDATION "
            + "CHARITABLE CORPORATION LIMITED REVOCABLE IRREVOCABLE LIVING GRANTOR RETAINED ANNUITY "
            + "GRAT GRATS GST CRT CRUT GRUT ESTATE MARITAL DYNASTY GIFT TESTAMENTARY EXEMPT BENEFIT "
            + "OWNED HELD CUSTODIAN CUSTODIAL UTMA UGMA UNDER JOINT JOINTLY TENANTS TENANCY COMMON "
            + "COMMUNITY PROPERTY REPORTING PERSON PERSONS OWNER CONTROLLED MANAGED INDIRECT INDIRECTLY "
            + "DIRECT DIRECTLY SHARES SHARE THROUGH VIA SEE NOTE FAMILIES DATED DTD FBO UA UTA "
            + "INDIVIDUAL PERSONAL BENEFICIARY BENEFICIAL OTHER VARIOUS INVESTMENT INVESTMENTS II III IV"
        ).Split(' '),
    ];

    /// <summary>Upper-case words with accents, punctuation and thousands separators removed.</summary>
    public static string Words(string text)
    {
        var folded = string.Concat(
            (text ?? "")
                .ToUpperInvariant()
                .Normalize(NormalizationForm.FormD)
                .Where(letter =>
                    CharUnicodeInfo.GetUnicodeCategory(letter) != UnicodeCategory.NonSpacingMark
                )
        );
        var joined = ThousandsSeparator().Replace(WordInnerMark().Replace(folded, ""), "");
        return string.Join(
            ' ',
            NotWord().Replace(joined, " ").Split(' ', StringSplitOptions.RemoveEmptyEntries)
        );
    }

    /// <summary>A name or note as comparable words: legal forms shortened, a leading "the" dropped.</summary>
    public static string Normalize(string name)
    {
        var words = string.Join(
            ' ',
            ShortenLegalForms(SplitWords(StateSuffix().Replace((name ?? "").Trim(), "")))
                .Select(word => word.Word)
        );
        return words.StartsWith("THE ", StringComparison.Ordinal) ? words[4..] : words;
    }

    internal static string[] SplitWords(string text) =>
        Words(text).Replace("&", " AND ").Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The words with each legal form shortened, and where each stood before.</summary>
    internal static IEnumerable<(string Word, int Start)> ShortenLegalForms(string[] words)
    {
        for (var start = 0; start < words.Length; )
        {
            var form = LegalForms.FirstOrDefault(legal =>
                words.AsSpan(start).StartsWith(legal.Spelled)
            );
            yield return (form.Short ?? words[start], start);
            start += form.Spelled?.Length ?? 1;
        }
    }

    /// <summary>
    /// The ways filings write a registered name. EDGAR registers a person last name first, while
    /// filers write the last name last.
    /// </summary>
    public static IEnumerable<string> Forms(string registeredName)
    {
        var name = Normalize(registeredName);
        if (name.Length == 0)
            yield break;
        yield return name;
        var words = name.Split(' ');
        if (words.Length is >= 2 and <= 4 && !Entity().IsMatch(name))
            yield return string.Join(' ', words[1..].Append(words[0]));
    }

    /// <summary>
    /// The holder a nature of ownership names: "Held by Fund II, L.P. (1)" is "FUND II LP". In "held
    /// through X by Y" X holds the shares and Y an interest in X.
    /// </summary>
    public static string Vehicle(string natureOfOwnership)
    {
        var words = Normalize(FootnoteMark().Replace(natureOfOwnership ?? "", "")) + " ";
        var leading = Leading().Match(words);
        var vehicle = leading.Success ? words[leading.Length..].Trim() : words.Trim();
        return leading.Success && EndsInThrough().IsMatch(leading.Value)
            ? vehicle.Split(" BY ")[0]
            : vehicle;
    }

    /// <summary>
    /// <see cref="Vehicle"/> without references to footnotes: the one spelling of a holder that matching
    /// an amendment to its original and reading their positions both compare. Empty for a direct row's
    /// missing nature and for one that only points at the footnotes, which can mean several holders.
    /// </summary>
    public static string Holder(string natureOfOwnership)
    {
        var words = NoteReference().Replace(Vehicle(natureOfOwnership), " ");
        var holder = string.Join(' ', words.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return PointsAtNotes(holder) ? "" : holder;
    }

    /// <summary>
    /// The footnote numbers a nature of ownership carries in its text, as "By Trust (2)" does. They
    /// tell holders apart inside one filing and mean nothing in another.
    /// </summary>
    public static string NoteMarks(string natureOfOwnership) =>
        string.Join(
            ',',
            FootnoteMark()
                .Matches(natureOfOwnership ?? "")
                .Select(mark => mark.Value)
                .Concat(
                    NoteReference()
                        .Matches(Words(FootnoteMark().Replace(natureOfOwnership ?? "", " ")))
                        .Select(mark => mark.Value)
                )
                .SelectMany(mark => NoteNumber().Matches(mark))
                .Select(number => number.Value)
        );

    /// <summary>Whether a nature of ownership only points at the footnotes.</summary>
    public static bool PointsAtNotes(string vehicle) => NotePointer().IsMatch(vehicle);

    /// <summary>Whether a vehicle or name can identify one holder, not just a kind of holder.</summary>
    public static bool IsSpecific(string vehicle) =>
        !PointsAtNotes(vehicle)
        && vehicle
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(word =>
                word.Length > 1 && !word.All(char.IsAsciiDigit) && !GenericWords.Contains(word)
            );

    /// <summary>Whether the word describes a kind of holder rather than one holder.</summary>
    internal static bool IsGeneric(string word) => GenericWords.Contains(word);

    /// <summary>Whether a registered name is an entity's rather than a person's.</summary>
    public static bool IsEntity(string normalizedName) => Entity().IsMatch(normalizedName);

    /// <summary>Whether a vehicle is a family member's or a retirement account.</summary>
    public static bool IsPersonal(string vehicle) => Personal().IsMatch(vehicle);

    /// <summary>Whether the name carries a legal form, so it is an entity's full designation.</summary>
    public static bool HasLegalForm(string name) => LegalForm().IsMatch(name);

    [GeneratedRegex("[.'’]")]
    private static partial Regex WordInnerMark();

    [GeneratedRegex("(?<=[0-9]),(?=[0-9]{3}\\b)")]
    private static partial Regex ThousandsSeparator();

    [GeneratedRegex("[^A-Z0-9&]+")]
    private static partial Regex NotWord();

    // EDGAR's state of incorporation after a name, as in "ACME CORP /DE/".
    [GeneratedRegex("/[A-Za-z]{2,3}/?$")]
    private static partial Regex StateSuffix();

    [GeneratedRegex(
        @"[(\[]\s*(F|FN|NOTE|FOOTNOTE|SEE[^)]*?)?\s*[0-9, ]+\s*[)\]]",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex FootnoteMark();

    [GeneratedRegex(
        "^((SHARES|STOCK|SECURITIES|COMMON|ARE|IS|HELD|OWNED|OWNERSHIP|DIRECTLY|INDIRECTLY|INDIRECT|BENEFICIALLY|OF RECORD) )*(BY|THROUGH|VIA)( AND THROUGH)?( THE)? "
    )]
    private static partial Regex Leading();

    [GeneratedRegex("(THROUGH|VIA)( THE)? $")]
    private static partial Regex EndsInThrough();

    [GeneratedRegex(
        @"\b(SPOUSES?|WIFE|WIFES|HUSBAND|CHILD|CHILDREN|CHILDRENS|SONS?|DAUGHTERS?|IRAS?|401K|PARENTS?|MOTHER|FATHER)\b"
    )]
    private static partial Regex Personal();

    [GeneratedRegex(@"\b(SEE )?(FOOT ?NOTES?|NOTES?)( (AND )?F?[0-9]{1,2})*\b")]
    private static partial Regex NoteReference();

    [GeneratedRegex("[0-9]+")]
    private static partial Regex NoteNumber();

    [GeneratedRegex(@"\b(FOOT ?NOTES?|NOTES?|FN|FNS|EXPLANATION|REMARKS?)\b")]
    private static partial Regex NotePointer();

    [GeneratedRegex(
        @"\b(LLC|LP|LLP|LLLP|INC|CORP|LTD|FUND|FUNDS|PARTNERS|HOLDINGS?|TRUST|CO|CAPITAL|MANAGEMENT|INVESTMENTS?|INVESTORS|VENTURES?|GROUP|PARTNERSHIP|SARL|SA|NV|BV|AG|GMBH|PLC|FOUNDATION|ESTATE|ASSOCIATES|ADVISORS?|ADVISERS?|EQUITY|GP|MASTER|BANK|ENTERPRISES?|FAMILY|II|III|IV|PLAN|AGGREGATOR|SCA|SPA)\b"
    )]
    private static partial Regex Entity();

    [GeneratedRegex(
        @"\b(LLC|LP|LLP|LLLP|INC|CORP|LTD|CO|SARL|SA|NV|BV|AG|GMBH|PLC|SCA|TRUST|FUND|HOLDINGS?|II|III|IV|V)\b"
    )]
    private static partial Regex LegalForm();
}
