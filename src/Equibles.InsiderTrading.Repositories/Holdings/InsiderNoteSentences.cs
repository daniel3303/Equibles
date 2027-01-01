using System.Text.RegularExpressions;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>Takes a footnote apart: its sentences, and the short names it gives in brackets.</summary>
internal static partial class InsiderNoteSentences
{
    /// <summary>Stands for a 13F filer in a sentence read for its role.</summary>
    public const string Filer = "XFILERX";

    public static IEnumerable<string> Split(string note) =>
        Sentence().Split((note ?? "").Replace("\"\"", "\""));

    /// <summary>A sentence as words, without the short names in its brackets.</summary>
    public static InsiderNoteText Read(string sentence) =>
        new(PlainAlias().Replace(InsiderNoteText.WithoutAliases(sentence), " "));

    /// <summary>
    /// Each short name with what stands before it in its sentence: 'Fund II, L.P. (the "Fund")'.
    /// </summary>
    public static IEnumerable<(string Name, InsiderNoteText Before, bool IsQuoted)> ShortNames(
        string note
    ) =>
        from sentence in Split(note)
        from bracket in QuotedAlias().Matches(sentence).Concat(PlainAlias().Matches(sentence))
        let quoted = Quoted().Matches(bracket.Value)
        let before = Read(sentence[..bracket.Index])
        from given in quoted.Count > 0
            ? quoted.Select(match => match.Groups[1].Value)
            : [bracket.Groups["name"].Value]
        let name = new InsiderNoteText(given).ToString()
        where
            name.Length > 0
            && name.Count(letter => letter == ' ') < 8
            && name is not ("REPORTING PERSON" or "REPORTING PERSONS")
        select (name, before, quoted.Count > 0);

    /// <summary>The words up to where another statement begins.</summary>
    public static string Clause(string words) => NextClause().Split($" {words}")[0].Trim();

    [GeneratedRegex(
        $@" (?:(?:THE |ITS )?(?:SOLE |ULTIMATE )*(?:GENERAL PARTNER|MANAGING MEMBER|MANAGER|SOLE MEMBER) OF|PURSUANT|IS|ARE|WAS|HAS|HAVE|MAY|WHICH|WHO|WHOM|WHOSE|DISCLAIMS?|EXERCISES?|POSSESS(?:ES)?|AS SUCH|MR|MS|DR|{Filer})\b"
    )]
    private static partial Regex NextClause();

    // A full stop ends a sentence unless it is an abbreviation's or stands inside a legal form.
    [GeneratedRegex(
        """(?:(?<=[a-z0-9)\]"”%])(?<!\bMr)(?<!\bMrs)(?<!\bMs)(?<!\bDr)(?<!\bInc)(?<!\bCorp)(?<!\bLtd)(?<!\bCo)(?<!\bNo)(?<!\bSt)(?<!\bJr)(?<!\bSr)\.\s+(?=["“(]?[A-Z]))|(?:\.\s+(?=["“(]?(?:The|Mr|Mrs|Ms|Dr|Each|By|As|In|This|These|Such|Accordingly|Consequently|Pursuant|Because|All|Neither|None|No|Voting|Shares|Securities|Represents|Consists|Includes|Reflects|Therefore|Any|Both|It|They|He|She)\b))|;|\|\|"""
    )]
    private static partial Regex Sentence();

    [GeneratedRegex("""\s*\((?=[^()]*["“”])[^()]*\)""")]
    private static partial Regex QuotedAlias();

    // "(LKCM)" or "(the Funds)", unless the brackets stand inside a name: "Management (UK) Limited".
    [GeneratedRegex(
        @"\s*\((?:the )?(?<name>[A-Z][A-Za-z&.]{1,20}(?: [A-Z0-9][A-Za-z0-9&.]{0,15}){0,3})\)(?!\s*,?\s*(?:LLC|LLP|LP|L\.|Ltd|Limited|Inc|Corp|Co\b|Company|PLC|Pte|S\.|GmbH|AG|B\.))"
    )]
    private static partial Regex PlainAlias();

    [GeneratedRegex("""["“”]+([^"“”]{1,60}?)["“”]+""")]
    private static partial Regex Quoted();
}
