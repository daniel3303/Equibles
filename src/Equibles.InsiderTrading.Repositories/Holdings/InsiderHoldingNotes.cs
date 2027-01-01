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
    /// share count it states there must be the row's own.
    /// </summary>
    public static string Holder(
        string note,
        IReadOnlyList<InsiderHolderDirectory> holders,
        string reporter,
        long filedBalance
    )
    {
        var words = Split(note);
        var mentions = Mentions(words, holders)
            .Where(mention => reporter == null || !mention.Ciks.Contains(reporter))
            .ToList();
        if (mentions.Select(mention => mention.Cik).Distinct().Count() != 1)
            return null;
        return mentions.Any(mention => HoldsTheShares(words, mention, filedBalance))
            ? mentions[0].Cik
            : null;
    }

    /// <summary>Every subject of the closed set the note names, in any role.</summary>
    public static IEnumerable<string> Mentioned(
        string note,
        InsiderHolderDirectory holders
    ) => Mentions(Split(note), [holders]).SelectMany(mention => mention.Ciks);

    /// <summary>
    /// The first words of each holder the note states, whoever it is: enough to see two notes name
    /// one vehicle, never enough to prove which.
    /// </summary>
    public static IEnumerable<string> StatedHolders(string note) =>
        HeldByVehicle()
            .Matches(InsiderHolderNames.Normalize(note))
            .Select(match => match.Groups[1].Value)
            .Where(InsiderHolderNames.IsSpecific);

    private static string[] Split(string note) =>
        InsiderHolderNames
            .Normalize(note)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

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
                var ciks = holders
                    .Select(directory => directory.Find(name))
                    .FirstOrDefault(found => found.Count > 0);
                if (ciks == null)
                    continue;
                mentions.Add(new Mention(start, start + length, ciks));
                break;
            }
            start += Math.Max(length, 1);
        }
        return mentions;
    }

    private static bool HoldsTheShares(string[] words, Mention mention, long filedBalance)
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
        var after = string.Join(
            ' ',
            words[mention.End..Math.Min(words.Length, mention.End + 14)]
        );
        // "May be deemed to be owned by" attributes an interest, not the record holding.
        if (words[Math.Max(0, mention.Start - 9)..mention.Start].Contains("DEEMED"))
            return false;
        long? stated;
        if (HeldBy().IsMatch($" {before} "))
            stated = ShareCount(before, last: true);
        else if (Holds().IsMatch($" {after} "))
            stated = ShareCount(after, last: false);
        else
            return false;
        return stated is not { } count || Math.Abs(count - filedBalance) <= 1;
    }

    private static long? ShareCount(string words, bool last)
    {
        // A number that reads as a year is a date in the sentence, not a count.
        var counts = Count()
            .Matches(words)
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

    [GeneratedRegex(
        @"^ (?:DIRECTLY |BENEFICIALLY |CURRENTLY )*(?:HOLDS|OWNS|HELD|OWNED|IS THE (?:DIRECT |RECORD |REGISTERED )?(?:HOLDER|OWNER)|IS THE HOLDER OF RECORD)\b"
    )]
    private static partial Regex Holds();

    // Four digits or more, so a date's day or a rule's number is no share count.
    [GeneratedRegex("(?<![A-Z0-9])[0-9]{4,12}(?![A-Z0-9])(?! (?:TRUST|PLAN))")]
    private static partial Regex Count();

    private sealed record Mention(int Start, int End, IReadOnlySet<string> Ciks)
    {
        public string Cik { get; } = Ciks.Min(StringComparer.Ordinal);
    }
}
