using System.Globalization;
using System.Text.RegularExpressions;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>Reads who a holding's footnote says holds the shares.</summary>
internal static partial class InsiderHoldingNotes
{
    // Words after a name that leave it one of several holders ("Fund II and Fund III"). A legal form
    // or a longer name after it is InsiderNoteText's to see.
    private static readonly HashSet<string> SharesTheHolding = ["AND", "OR", "TOGETHER"];

    // After one of these the name is no subject: "funds managed by Fund Advisers hold the shares".
    private static readonly HashSet<string> MakesObject =
    [
        "BY",
        "OF",
        "WITH",
        "TO",
        "FROM",
        "THROUGH",
        "VIA",
        "FOR",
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
        var text = Read(note);
        var mentions = Mentions(text, holders)
            .Where(mention => reporter == null || !mention.Ciks.SetEquals([reporter]))
            .ToList();
        var named = mentions.SelectMany(mention => mention.Ciks).ToHashSet();
        return
            named.Count == 1
            && mentions.Any(mention => HoldsTheShares(text, mention, filedBalance, designation))
            ? named.Single()
            : null;
    }

    /// <summary>Every subject of the closed set the note names, in any role.</summary>
    public static IEnumerable<string> Mentioned(string note, InsiderHolderDirectory holders) =>
        Mentions(Read(note), [holders]).SelectMany(mention => mention.Ciks);

    /// <summary>
    /// The first words of each holder the note states, whoever it is: enough to see two notes name
    /// one vehicle, never enough to prove which.
    /// </summary>
    public static IEnumerable<string> StatedHolders(string note) =>
        HeldByVehicle()
            .Matches(Normalize(note))
            .Select(match => match.Groups[1].Value)
            .Where(InsiderHolderNames.IsSpecific);

    /// <summary>The full legal names of the entities the note says hold the shares.</summary>
    public static IEnumerable<string> StatedEntities(string note) =>
        HeldByEntity()
            .Matches(Normalize(note) + " ")
            .Select(match => match.Groups[1].Value)
            // A capture that runs over a verb or an agent is a clause, not a name.
            .Where(name => InsiderHolderNames.IsSpecific(name) && !RunsOn().IsMatch(name));

    /// <summary>
    /// How the note words its holder, in no set and proving nothing: two rows of one joint filing
    /// whose notes word it differently are two allocations.
    /// </summary>
    public static IEnumerable<string> HolderWordings(string note)
    {
        var words = Normalize(note) + " ";
        return HeldByAnyone()
            .Matches(words)
            .Concat(AnyoneHolds().Matches(words))
            .Select(match => match.Groups[1].Value.Trim());
    }

    private static InsiderNoteText Read(string note) => new(InsiderNoteText.WithoutAliases(note));

    private static string Normalize(string note) =>
        InsiderHolderNames.Normalize(InsiderNoteText.WithoutAliases(note));

    // The longest name at each place, so "Fund II LP" is never read as "Fund II".
    private static List<Mention> Mentions(
        InsiderNoteText text,
        IReadOnlyList<InsiderHolderDirectory> holders
    )
    {
        var mentions = new List<Mention>();
        for (var start = 0; start < text.Words.Count; )
        {
            var length = text.StartsName(start)
                ? Math.Min(InsiderNoteText.LongestName, text.Words.Count - start)
                : 0;
            for (; length > 1; length--)
            {
                var name = text.Join(start, length);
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
        InsiderNoteText text,
        Mention mention,
        long filedBalance,
        string designation
    )
    {
        var words = text.Words;
        if (
            mention.End < words.Count
            && (
                InsiderNoteText.ExtendsName(words[mention.End])
                || SharesTheHolding.Contains(words[mention.End])
            )
        )
            return false;

        var before = Between(mention.Start - 60, mention.Start);
        var after = Between(mention.End, mention.End + 14);
        // "May be deemed to be owned by" attributes an interest, not the record holding.
        if (Between(mention.Start - 9, mention.Start).Split(' ').Contains("DEEMED"))
            return false;
        string clause;
        bool last;
        if (HeldBy().IsMatch($" {before} "))
            (clause, last) = (before, true);
        else if (
            Holds().IsMatch($" {after} ")
            && !(mention.Start > 0 && MakesObject.Contains(words[mention.Start - 1]))
        )
            (clause, last) = (after, false);
        else
            return false;
        if (ShareCount(clause, last) is { } count && Math.Abs(count - filedBalance) > 1)
            return false;
        var classes = InsiderShareTitles.Designations(clause);
        return classes.Count == 0
            || (designation.Length > 0 && designation.Split(' ').All(classes.Contains));

        string Between(int from, int to)
        {
            from = Math.Max(0, from);
            return text.Join(from, Math.Min(words.Count, to) - from);
        }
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
    internal const string HeldByPhrase =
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

    [GeneratedRegex(@"\b(?:BY|WHICH|WHO|WHOSE|WHOM|IS|ARE)\b")]
    private static partial Regex RunsOn();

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
