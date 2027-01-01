using System.Text.RegularExpressions;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// The names a footnote gives whoever holds the shares, in the closed set of holders or not. They
/// prove no holder; they only tell one person's vehicles apart.
/// </summary>
internal static partial class InsiderNotedHolders
{
    private static readonly HashSet<string> LegalForms =
    [
        .. "LLC LP LLP LLLP INC CORP LTD CO SARL SA NV BV AG GMBH PLC SCA".Split(' '),
    ];

    /// <summary>
    /// Every holder the notes state, the short names they give it included. One entity stated in
    /// full is the answer; otherwise each count and sentence states its own.
    /// </summary>
    public static HashSet<string> Stated(IReadOnlyList<string> notes)
    {
        var entities = notes
            .SelectMany(InsiderHoldingNotes.StatedEntities)
            .Select(entity => AsTrustee().Replace(entity, ""))
            .ToHashSet();
        if (entities.Count == 1)
            return entities;
        var shortNames = notes
            .SelectMany(InsiderNoteSentences.ShortNames)
            .Where(given =>
                given.IsQuoted
                && InsiderHolderNames.IsSpecific(given.Name)
                && EndsInHolder().IsMatch(given.Before + " ")
            )
            .Select(given => given.Name);
        return notes
            .SelectMany(note => BeforeCount().Split(note))
            .SelectMany(InsiderNoteSentences.Split)
            .Select(sentence => First(InsiderNoteSentences.Read(sentence)))
            .Where(holder => holder != null)
            .Concat(shortNames)
            .ToHashSet();
    }

    /// <summary>The names the notes define their short names for.</summary>
    public static ILookup<string, string> ShortNames(IEnumerable<string> notes) =>
        notes
            .SelectMany(InsiderNoteSentences.ShortNames)
            .Select(given => (given.Name, Entity: NameBeforeBracket(given.Before)))
            .Where(given => InsiderHolderNames.IsSpecific(given.Entity))
            .Distinct()
            .ToLookup(given => given.Name, given => given.Entity);

    /// <summary>
    /// Whether two stated names are one vehicle's: spaces and a legal form aside they are the same,
    /// or the notes define them for the same name.
    /// </summary>
    public static bool AreOne(string left, string right, ILookup<string, string> shortNames)
    {
        var (shorter, longer) = left.Length <= right.Length ? (left, right) : (right, left);
        if (
            longer.StartsWith(shorter + " ", StringComparison.Ordinal)
            && longer[(shorter.Length + 1)..].Split(' ').All(LegalForms.Contains)
        )
            return true;
        return Names(left).Overlaps(Names(right));

        HashSet<string> Names(string name) =>
            shortNames[name].Append(name).Select(stated => stated.Replace(" ", "")).ToHashSet();
    }

    private static string First(InsiderNoteText sentence)
    {
        string subject = null;
        foreach (var (start, length) in sentence.Ranges())
        {
            var stretch = sentence.Join(start, length);
            var stated = StatedIn(sentence, start, stretch, subject);
            if (stated != null)
            {
                var name = Name(stated);
                if (IsName(sentence, name))
                    return name;
            }
            if (
                !stretch.StartsWith("A ", StringComparison.Ordinal)
                && !stretch.StartsWith("AN ", StringComparison.Ordinal)
            )
                subject = stretch;
        }
        return null;
    }

    private static string StatedIn(
        InsiderNoteText sentence,
        int start,
        string stretch,
        string subject
    )
    {
        var heldBy = HeldByName().Match(stretch + " ");
        // "May be deemed to be owned by" attributes an interest, not the record holding.
        if (heldBy.Success && !IsDeemed())
            return heldBy.Groups[1].Value;
        var holds = NameHolds().Match(stretch);
        if (!holds.Success)
            return null;
        return holds.Groups[1].Value is "WHICH" or "WHO" or "THAT"
            ? subject
            : holds.Groups[1].Value;

        bool IsDeemed()
        {
            var before = $"{sentence.Join(0, start)} {stretch[..heldBy.Index]}".Trim();
            return before[Math.Max(0, before.Length - 60)..]
                .Contains("DEEMED", StringComparison.Ordinal);
        }
    }

    private static string Name(string stated)
    {
        // With its leading space kept, words that open with a preposition are no name.
        var words = NextWords()
            .Replace(" " + AsTrustee().Replace(InsiderNoteSentences.Clause(stated), ""), "")
            .Trim();
        return Article().Replace(TrailingAnd().Replace(words, ""), "");
    }

    // A name has a distinctive word the filer wrote with a capital: "a family trust" names none.
    private static bool IsName(InsiderNoteText sentence, string name)
    {
        if (name.Length == 0 || name is "REPORTING PERSON" or "REPORTING PERSONS")
            return false;
        var length = name.Count(letter => letter == ' ') + 1;
        for (var start = 0; start + length <= sentence.Words.Count; start++)
        {
            if (sentence.Join(start, length) == name)
                return InsiderHolderNames.IsSpecific(
                    string.Join(
                        ' ',
                        Enumerable
                            .Range(start, length)
                            .Where(word => !sentence.IsSmall(word))
                            .Select(word => sentence.Words[word])
                    )
                );
        }
        return false;
    }

    // Back to the last small word, mark of punctuation or joining word.
    private static string NameBeforeBracket(InsiderNoteText before)
    {
        var start = before.Words.Count;
        while (
            start > 0
            && !before.IsSmall(start - 1)
            && before.Words[start - 1] is not ("AND" or "OR" or "BY" or "THROUGH")
        )
        {
            start--;
            if (before.IsAfterPunctuation(start))
                break;
        }
        return Apposition().Replace(before.Join(start, before.Words.Count - start), "");
    }

    [GeneratedRegex(InsiderHoldingNotes.HeldByPhrase + "((?:[A-Z0-9]+ ){1,12})")]
    private static partial Regex HeldByName();

    [GeneratedRegex(InsiderHoldingNotes.HeldByPhrase + "(?:[A-Z0-9]+ ){1,12}$")]
    private static partial Regex EndsInHolder();

    [GeneratedRegex(
        @"^(.+?) (?:(?:DIRECTLY|BENEFICIALLY|CURRENTLY) )*(?:HOLDS|OWNS|IS THE (?:SOLE )?(?:DIRECT |RECORD |REGISTERED |BENEFICIAL )?(?:HOLDER|OWNER)|IS THE HOLDER OF RECORD)\b"
    )]
    private static partial Regex NameHolds();

    [GeneratedRegex(
        @" (?:EXCEPT|OTHER|FOR|TO|PRIOR|INCLUDING|BY|OF WHICH|AS|OR|WITH|THAT|IN|ON|AFTER|BEFORE|SINCE|THROUGH|AND THE|AND THIS|AT|FROM|UNDER|WHERE|WHOM)\b.*$"
    )]
    private static partial Regex NextWords();

    [GeneratedRegex("^AS (?:CO ?)?TRUSTEES? (?:OF|FOR) (?:THE )?")]
    private static partial Regex AsTrustee();

    [GeneratedRegex(" AND$")]
    private static partial Regex TrailingAnd();

    [GeneratedRegex("^(?:THE|EACH OF) ")]
    private static partial Regex Article();

    [GeneratedRegex(" AN? [A-Z ]*$")]
    private static partial Regex Apposition();

    // A new count states a new holder: "1,406,480 shares are held by A and 606,269 shares by B".
    [GeneratedRegex(@"\s(?=[0-9,]{4,}\s)")]
    private static partial Regex BeforeCount();
}
