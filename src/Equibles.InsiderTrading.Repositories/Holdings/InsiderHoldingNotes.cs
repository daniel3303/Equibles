using System.Globalization;
using System.Text.RegularExpressions;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>Reads who a holding's footnote says holds the shares.</summary>
internal static partial class InsiderHoldingNotes
{
    private const int LongestName = 12;

    // Words after a name that make it part of a longer one ("Jane Doe Roth IRA", "Doe Family
    // Trust") or one of several holders ("Fund II and Fund III").
    private static readonly HashSet<string> ExtendsName =
    [
        .. (
            "TRUST TRUSTS IRA ROTH SEP FAMILY REVOCABLE IRREVOCABLE LIVING FOUNDATION ESTATE AND OR "
            + "CHILDREN 401K LLC LP INC CORP LTD CO GRAT GRANTOR RETIREMENT PROFIT PENSION PLAN "
            + "CHARITABLE JR SR II III IV V VI VII VIII IX X HOLDINGS PARTNERS CAPITAL FUND FUNDS "
            + "INVESTMENTS INVESTMENT MANAGEMENT ASSOCIATES ENTERPRISES VENTURES GROUP AFFILIATES "
            + "TOGETHER GST DYNASTY JOINT TOD"
        ).Split(' '),
    ];

    /// <summary>
    /// The one holder the note proves, or null. The note must name a single subject of the closed
    /// set, leaving <paramref name="reporter"/> aside, and say that subject holds the shares; a
    /// share count or a class it states there must be the row's own. A name registered to several
    /// holders proves none.
    /// </summary>
    public static string Holder(
        string note,
        IReadOnlyList<InsiderHolderDirectory> holders,
        string reporter,
        long filedBalance,
        string designation
    )
    {
        var words = Split(note);
        var mentions = Mentions(words, holders)
            .Where(mention => reporter == null || !mention.Ciks.SetEquals([reporter]))
            .ToList();
        var named = mentions.SelectMany(mention => mention.Ciks).ToHashSet();
        return
            named.Count == 1
            && mentions.Any(mention => HoldsTheShares(words, mention, filedBalance, designation))
            ? named.Single()
            : null;
    }

    /// <summary>Every subject of the closed set the note names, in any role.</summary>
    public static IEnumerable<string> Mentioned(string note, InsiderHolderDirectory holders) =>
        Mentions(Split(note), [holders]).SelectMany(mention => mention.Ciks);

    /// <summary>
    /// The first words of each holder the note states, whoever it is: enough to see two notes name
    /// one vehicle, never enough to prove which.
    /// </summary>
    public static IEnumerable<string> StatedHolders(string note) =>
        HeldByVehicle()
            .Matches(InsiderHolderNames.Normalize(note))
            .Select(match => match.Groups[1].Value)
            .Where(InsiderHolderNames.IsSpecific);

    /// <summary>The full legal names of the entities the note says hold the shares.</summary>
    public static IEnumerable<string> StatedEntities(string note) =>
        HeldByEntity()
            .Matches(InsiderHolderNames.Normalize(note) + " ")
            .Select(match => match.Groups[1].Value)
            .Where(InsiderHolderNames.IsSpecific);

    /// <summary>
    /// How the note words its holder, in no set and proving nothing: two rows of one joint filing
    /// whose notes word it differently are two allocations.
    /// </summary>
    public static IEnumerable<string> HolderWordings(string note)
    {
        var words = InsiderHolderNames.Normalize(note) + " ";
        return HeldByAnyone()
            .Matches(words)
            .Concat(AnyoneHolds().Matches(words))
            .Select(match => match.Groups[1].Value.Trim());
    }

    private static string[] Split(string note) =>
        InsiderHolderNames.Normalize(note).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    // The longest name at each place, so "Fund II LP" is never read as "Fund II".
    private static List<Mention> Mentions(
        string[] words,
        IReadOnlyList<InsiderHolderDirectory> holders
    )
    {
        var mentions = new List<Mention>();
        for (var start = 0; start < words.Length; )
        {
            var length = Math.Min(LongestName, words.Length - start);
            for (; length > 1; length--)
            {
                var name = string.Join(' ', words, start, length);
                var ciks = holders.SelectMany(directory => directory.Find(name)).ToHashSet();
                if (ciks.Count == 0)
                    continue;
                mentions.Add(new Mention(start, start + length, ciks));
                break;
            }
            start += Math.Max(length, 1);
        }
        return mentions;
    }

    private static bool HoldsTheShares(
        string[] words,
        Mention mention,
        long filedBalance,
        string designation
    )
    {
        if (
            mention.End < words.Length
            && (
                ExtendsName.Contains(words[mention.End])
                || words[mention.End].All(char.IsAsciiDigit)
            )
        )
            return false;

        var before = string.Join(' ', words[Math.Max(0, mention.Start - 60)..mention.Start]);
        var after = string.Join(' ', words[mention.End..Math.Min(words.Length, mention.End + 14)]);
        // "May be deemed to be owned by" attributes an interest, not the record holding.
        if (words[Math.Max(0, mention.Start - 9)..mention.Start].Contains("DEEMED"))
            return false;
        string clause;
        bool last;
        if (HeldBy().IsMatch($" {before} "))
            (clause, last) = (before, true);
        else if (Holds().IsMatch($" {after} "))
            (clause, last) = (after, false);
        else
            return false;
        if (ShareCount(clause, last) is { } count && Math.Abs(count - filedBalance) > 1)
            return false;
        var classes = InsiderShareTitles.Designations(clause);
        return classes.Count == 0
            || (designation.Length > 0 && designation.Split(' ').All(classes.Contains));
    }

    private static long? ShareCount(string words, bool last)
    {
        // A number that reads as a year is a date in the sentence, not a count.
        var counts = Count()
            .Matches(words)
            .Concat(SmallCount().Matches(words))
            .OrderBy(match => match.Index)
            .Select(match => long.Parse(match.Value, CultureInfo.InvariantCulture))
            .Where(count => count is < 1900 or > 2100)
            .ToList();
        return counts.Count == 0 ? null : counts[last ? ^1 : 0];
    }

    // Kinship and titles may stand between the verb and the name: "owned by the reporting person's
    // spouse, Jane Doe". Another holder may not.
    private const string HeldByPhrase =
        @"\b(?:HELD|OWNED)(?: (?:DIRECTLY|INDIRECTLY|BENEFICIALLY|OF|RECORD|AND|SOLELY|IN|THE|NAME|FOR|ACCOUNT))*(?: BY| OF)(?: AND THROUGH)?(?: (?:THE|REPORTING|PERSONS?|S|HIS|HER|SPOUSE|WIFE|HUSBAND|MR|MRS|MS|DR|FATHER|MOTHER|SON|DAUGHTER|BROTHER|SISTER))* ";

    [GeneratedRegex(HeldByPhrase + "$")]
    private static partial Regex HeldBy();

    [GeneratedRegex(HeldByPhrase + "((?:[A-Z0-9]+ ){2}[A-Z0-9]+)")]
    private static partial Regex HeldByVehicle();

    [GeneratedRegex(HeldByPhrase + "((?:[A-Z0-9]+ ){0,2}[A-Z0-9]+)")]
    private static partial Regex HeldByAnyone();

    [GeneratedRegex(
        @"((?:[A-Z0-9]+ ){1,3})(?:DIRECTLY |BENEFICIALLY |CURRENTLY )*(?:HOLDS|OWNS|IS THE (?:DIRECT |RECORD |REGISTERED )?(?:HOLDER|OWNER)|IS THE HOLDER OF RECORD)\b"
    )]
    private static partial Regex AnyoneHolds();

    [GeneratedRegex(
        HeldByPhrase
            + "((?:[A-Z0-9]+ ){1,11}?(?:LLC|LP|LLP|LLLP|INC|CORP|LTD|CO|SARL|SA|NV|BV|AG|GMBH|PLC|SCA|TRUST))(?= )"
    )]
    private static partial Regex HeldByEntity();

    [GeneratedRegex(
        @"^ (?:DIRECTLY |BENEFICIALLY |CURRENTLY )*(?:HOLDS|OWNS|HELD|OWNED|IS THE (?:DIRECT |RECORD |REGISTERED )?(?:HOLDER|OWNER)|IS THE HOLDER OF RECORD)\b"
    )]
    private static partial Regex Holds();

    // Fewer than four digits are a count only where the words name the shares counted, so a date's
    // day or a rule's number is none; nor is a par value.
    [GeneratedRegex(
        @"(?<![A-Z0-9])(?<!VALUE )[1-9][0-9]{0,2}(?= (?:[A-Z][A-Z0-9]* ){0,5}?(?:SHARES|UNITS|STOCK)\b)"
    )]
    private static partial Regex SmallCount();

    [GeneratedRegex("(?<![A-Z0-9])[0-9]{4,12}(?![A-Z0-9])(?! (?:TRUST|PLAN))")]
    private static partial Regex Count();

    private sealed record Mention(int Start, int End, HashSet<string> Ciks);
}
