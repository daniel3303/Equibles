using System.Globalization;
using System.Text.RegularExpressions;
using Equibles.InsiderTrading.Repositories.Holdings.Models;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Reads whether a holding's own notes put a 13F filer in charge of it: investment adviser or
/// manager, general partner or managing member of the vehicle that holds the shares, or the one with
/// discretion or voting and dispositive power over them.
/// <para>
/// A 13F filer reports the shares it has discretion over, so such a block may already be in its
/// report. It often is not (advice need not carry discretion, and sponsors leave stakes out), so the
/// role is only a doubt: it excludes nothing and joins no two reports.
/// </para>
/// </summary>
internal static partial class InsiderHoldingAdvisers
{
    // Stands for the filer and every short name the note gives it.
    private const string Filer = "XFILERX";

    /// <summary>
    /// The shares of the balance its notes put under 13F filers, on the balance's own share basis:
    /// the counts they state for the vehicles managed, or the whole balance where they state none.
    /// </summary>
    public static long SharesManaged(
        InsiderHoldingBalance balance,
        InsiderHoldingsIssuer issuer,
        InsiderHolderDirectory institutions,
        InsiderHolderDirectory persons
    )
    {
        // Shares a natural person is proven to hold directly are that person's own.
        if (
            balance.Shares <= 0
            || balance.Notes.Count == 0
            || (balance.IsDirect && balance.Holder != null && persons.IsPerson(balance.Holder))
        )
            return 0;

        var note = string.Join(" || ", balance.Notes).Replace("\"\"", "\"");
        var sentences = Sentence()
            .Split(note)
            .Select(sentence => new InsiderNoteText(WithoutAliases(sentence)))
            .ToList();
        var filers = Filers(sentences, issuer, institutions);
        if (filers.Count == 0)
            return 0;

        var filed = balance.Closing.SharesOwnedAfter;
        var aliases = Aliases(note);
        var vehicles = Vehicles(balance, sentences, aliases);
        var counts = StatedCounts(sentences);
        var attributed = new Dictionary<(int Sentence, int Place), long>();
        foreach (var names in filers.Select(filer => NamesOf(filer, aliases)))
        {
            var marked = sentences.Select(sentence => Mark(sentence, names)).ToList();
            if (
                marked.Any(words =>
                    (words.Contains(Filer) || words.StartsWith("IT ", StringComparison.Ordinal))
                    && Denies().IsMatch(words)
                )
            )
                continue;
            var roles = marked
                .Select((words, index) => (Words: words, Index: index))
                .Where(sentence => sentence.Words.Contains(Filer))
                .SelectMany(
                    sentence => Managed(sentence.Words),
                    (sentence, role) => (sentence.Words, sentence.Index, role.Managed, role.IsRole)
                )
                .Where(role =>
                    !AnotherEntity().IsMatch(role.Managed)
                    && IsSameClass(role.Words, balance.Closing.SecurityTitle)
                );
            foreach (var role in roles)
            {
                var held = vehicles
                    .Where(vehicle =>
                        !names.Exists(name => name.Words == vehicle)
                        && IsNamed(role.Managed, vehicle)
                    )
                    .ToList();
                if (role.IsRole && held.Count == 0 && !Pool().IsMatch(role.Managed))
                    continue;
                var stated = counts.FindAll(count =>
                    held.Exists(vehicle => IsNamed(count.Holder, vehicle))
                );
                if (stated.Count == 0)
                    stated = counts.FindAll(count => count.Sentence == role.Index);
                if (
                    stated.Count == 0
                    || stated.Exists(count => InsiderHoldings.Agrees(count.Shares, filed))
                )
                    return balance.Shares;
                // A count larger than the balance speaks of another one.
                foreach (var count in stated.Where(count => count.Shares < filed))
                    attributed[(count.Sentence, count.Place)] = count.Shares;
            }
        }
        // The notes count as filed; the balance may since have split.
        var portion = (decimal)attributed.Values.Sum() / Math.Max(1, filed);
        return portion >= 1 ? balance.Shares : (long)Math.Round(balance.Shares * portion);
    }

    // The whole legal name of exactly one 13F filer, never the issuer's own.
    private static HashSet<string> Filers(
        List<InsiderNoteText> sentences,
        InsiderHoldingsIssuer issuer,
        InsiderHolderDirectory institutions
    )
    {
        var own = InsiderHolderNames.Normalize(issuer.Name);
        var filers = new HashSet<string>();
        foreach (var sentence in sentences)
        {
            for (var start = 0; start < sentence.Words.Count; )
            {
                var length = sentence.StartsName(start)
                    ? Math.Min(InsiderNoteText.LongestName, sentence.Words.Count - start)
                    : 0;
                for (; length > 1; length--)
                {
                    var name = sentence.Join(start, length);
                    var ciks = institutions.Find(name);
                    if (
                        ciks.Count != 1
                        || ciks.Overlaps(issuer.Ciks)
                        || name == own
                        || !sentence.EndsName(start + length)
                    )
                        continue;
                    filers.Add(name);
                    break;
                }
                start += Math.Max(length, 1);
            }
        }
        return filers;
    }

    // Short names by what stands before them in their sentence: 'Fund II, L.P. (the "Fund")'.
    private static Dictionary<string, string> Aliases(string note)
    {
        var aliases = new Dictionary<string, string>();
        foreach (var sentence in Sentence().Split(note))
        {
            foreach (
                var bracket in QuotedAlias()
                    .Matches(sentence)
                    .Concat(PlainAlias().Matches(sentence))
            )
            {
                var quoted = Quoted().Matches(bracket.Value);
                var given =
                    quoted.Count > 0
                        ? quoted.Select(match => match.Groups[1].Value)
                        : [bracket.Groups["name"].Value];
                var before = Join(new InsiderNoteText(WithoutAliases(sentence[..bracket.Index])));
                var usable = given
                    .Select(name => Join(new InsiderNoteText(name)))
                    .Where(alias =>
                        alias.Length > 0
                        && alias.Count(letter => letter == ' ') < 8
                        && alias is not ("REPORTING PERSON" or "REPORTING PERSONS")
                    );
                foreach (var alias in usable)
                    aliases.TryAdd(alias, before);
            }
        }
        return aliases;
    }

    private static List<Name> NamesOf(string filer, Dictionary<string, string> aliases)
    {
        var defined = new Regex(
            $"(?:^| ){Regex.Escape(filer)}(?: AN?(?: [A-Z0-9]+)*)?$",
            RegexOptions.CultureInvariant
        );
        return aliases
            .Where(alias => defined.IsMatch(alias.Value))
            .Select(alias => new Name(alias.Key, true))
            .Prepend(new Name(filer, false))
            .OrderByDescending(name => name.Length)
            .ThenBy(name => name.Words, StringComparer.Ordinal)
            .ToList();
    }

    private static string Mark(InsiderNoteText sentence, List<Name> names)
    {
        var words = new List<string>();
        for (var start = 0; start < sentence.Words.Count; )
        {
            var found = names.Find(name =>
                start + name.Length <= sentence.Words.Count
                && sentence.Join(start, name.Length) == name.Words
                && sentence.StartsName(start)
                && (
                    name.IsAlias
                        ? sentence.EndsAlias(start + name.Length)
                        : sentence.EndsName(start + name.Length)
                )
            );
            words.Add(found == null ? sentence.Words[start] : Filer);
            start += found?.Length ?? 1;
        }
        return string.Join(' ', words);
    }

    // What the sentence says the filer manages, and whether by a named role or by power over shares.
    private static IEnumerable<(string Managed, bool IsRole)> Managed(string words)
    {
        foreach (
            var match in IsRoleOf()
                .Matches(words)
                .Concat(RoleIsFiler().Matches(words))
                .Concat(HasAgreement().Matches(words))
                .Concat(ProvidesServices().Matches(words))
        )
        {
            foreach (var managed in AndRoleOf().Split(match.Groups["managed"].Value))
                yield return (Clause(managed), true);
        }
        foreach (
            var match in ManagedByFiler()
                .Matches(words)
                .Concat(WhoseRoleIsFiler().Matches(words))
                .Concat(OfWhichFilerIs().Matches(words))
        )
            yield return (match.Groups["managed"].Value.Trim(), true);
        foreach (
            var match in HasPower()
                .Matches(words)
                .Concat(DelegatesPower().Matches(words))
                .Concat(PowerIsFilers().Matches(words))
                .Where(match => !match.Value.Contains("DEEMED", StringComparison.Ordinal))
        )
            yield return (match.Groups["managed"].Value.Trim(), false);
    }

    private static string Clause(string words) => NextClause().Split($" {words}")[0].Trim();

    // The vehicles the row, or its notes, say hold the shares, with the short names they get.
    private static HashSet<string> Vehicles(
        InsiderHoldingBalance balance,
        List<InsiderNoteText> sentences,
        Dictionary<string, string> aliases
    )
    {
        var vehicles = new HashSet<string>();
        if (balance.IsDirect)
            vehicles.Add(InsiderHolderNames.Normalize(balance.OwnerName));
        else if (InsiderHolderNames.IsSpecific(balance.Vehicle))
            vehicles.Add(balance.Vehicle);
        foreach (var sentence in sentences)
        {
            string subject = null;
            foreach (var stretch in sentence.Stretches())
            {
                foreach (Match match in HeldByVehicle().Matches(stretch + " "))
                    vehicles.Add(Clause(match.Groups[1].Value));
                var holds = VehicleHolds().Match(stretch);
                if (holds.Success && !IsRelative(holds.Groups[1].Value))
                    vehicles.Add(holds.Groups[1].Value);
                // "Fund II, a Delaware limited partnership, which is the direct owner".
                else if (holds.Success && subject != null)
                    vehicles.UnionWith([subject, Object().Split(subject)[^1]]);
                if (!Apposition().IsMatch(stretch))
                    subject = stretch;
            }
        }
        vehicles.Remove("");
        foreach (var (alias, before) in aliases)
        {
            if (
                vehicles.Any(vehicle =>
                    DefinedAfter(before, vehicle)
                    || $"{vehicle} ".StartsWith($"{alias} ", StringComparison.Ordinal)
                    || $" {vehicle}".EndsWith($" {alias}", StringComparison.Ordinal)
                )
            )
                vehicles.Add(alias);
        }
        vehicles.RemoveWhere(vehicle =>
            !aliases.ContainsKey(vehicle)
            && !(vehicle.Contains(' ') && InsiderHolderNames.IsSpecific(vehicle))
        );
        return vehicles;

        static bool IsRelative(string subject) => subject is "WHICH" or "WHO" or "THAT";

        static bool DefinedAfter(string before, string vehicle)
        {
            var at = $" {before} ".LastIndexOf($" {vehicle} ", StringComparison.Ordinal);
            return at >= 0 && OnlyApposition().IsMatch(before[(at + vehicle.Length)..]);
        }
    }

    private static List<StatedCount> StatedCounts(List<InsiderNoteText> sentences) =>
        sentences
            .SelectMany(
                (sentence, index) =>
                    CountHeldBy()
                        .Matches(Join(sentence) + " ")
                        .Select(match => new StatedCount(
                            index,
                            match.Index,
                            long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                            match.Groups[2].Value.Trim()
                        ))
            )
            // A number that reads as a year is a date in the sentence, not a count.
            .Where(count => count.Shares is < 1900 or > 2100)
            .ToList();

    // By its whole name, or by its first two or more words where no longer name runs on from them.
    private static bool IsNamed(string text, string vehicle)
    {
        var words = text.Split(' ');
        var name = vehicle.Split(' ');
        for (var start = 0; start < words.Length; start++)
        {
            var same = words.AsSpan(start).CommonPrefixLength(name);
            if (
                same == name.Length
                || (
                    same >= 2
                    && (
                        start + same == words.Length
                        || InsiderNoteText.LeavesNameWhole(words[start + same])
                    )
                )
            )
                return true;
        }
        return false;
    }

    private static bool IsSameClass(string words, string title)
    {
        var stated = InsiderShareTitles.Designations(words);
        var own = InsiderShareTitles.Designation(title);
        return stated.Count == 0 || (own.Length > 0 && own.Split(' ').All(stated.Contains));
    }

    private static string WithoutAliases(string text) =>
        PlainAlias().Replace(InsiderNoteText.WithoutAliases(text), " ");

    private static string Join(InsiderNoteText text) => text.Join(0, text.Words.Count);

    private sealed record Name(string Words, bool IsAlias)
    {
        public int Length { get; } = Words.Split(' ').Length;
    }

    private sealed record StatedCount(int Sentence, int Place, long Shares, string Holder);

    private const string Role =
        "(?:(?:INVESTMENT |PORTFOLIO )?(?:SUB ?)?(?:ADVIS[EO]RS?|MANAGERS?)|MANAGEMENT CO|(?:ULTIMATE |SOLE )*GENERAL PARTNERS?|(?:SOLE )?MANAGING MEMBERS?)";
    private const string Article =
        "(?:(?:THE|AN?|ITS|SOLE|ONLY|REGISTERED|DISCRETIONARY|PRIMARY|EXTERNAL) )*";
    private const string Roles = $"(?:{Role}(?:(?: AND| OR| OF AND| TO AND) {Article}{Role})*)";

    // "X, a Delaware limited partnership and a registered investment adviser, ..."
    private const string Described = "(?: AN? (?:[A-Z0-9]+ ){1,16}?)? ?";
    private const string Power =
        "(?:(?:SOLE|SHARED|FULL|EXCLUSIVE) )*(?:INVESTMENT (?:AND VOTING )?DISCRETION"
        + "|(?:VOTING|VOTE)(?: [A-Z]+){0,3} (?:AND|OR) (?:[A-Z]+ ){0,3}(?:DISPOSITIVE|DISPOSITION|DISPOSE)(?: (?:POWER|CONTROL|DISCRETION))?"
        + "|(?:INVESTMENT|DISPOSITIVE) AND VOTING (?:POWER|DISCRETION|CONTROL)"
        + "|VOTING AND INVESTMENT (?:POWER|DISCRETION|CONTROL)"
        + "|POWER TO VOTE(?: [A-Z]+){0,12}? DISPOSE)";

    [GeneratedRegex(
        $"{Filer}{Described}(?:AND (?:[A-Z0-9]+ ){{1,8}}?(?=ARE ))?(?:WHICH |WHO |EACH OF WHICH |IN ITS CAPACITY )?(?:ALSO )?(?:(?:IS|ARE|ACTS? AS|SERVES? AS|SERVED AS|SERVING AS|ACTING AS|AS) )?{Article}{Roles} (?:OF|TO|FOR|WITH RESPECT TO) (?<managed>.{{1,260}})"
    )]
    private static partial Regex IsRoleOf();

    [GeneratedRegex(
        $@"\b{Roles} (?:OF|TO|FOR) (?<managed>(?:[A-Z0-9]+ ){{1,24}}?)(?:IS|ARE) {Filer}"
    )]
    private static partial Regex RoleIsFiler();

    [GeneratedRegex(
        $"{Filer}(?: [A-Z0-9]+){{0,12}}? AN? INVESTMENT (?:MANAGEMENT|ADVISORY) AGREEMENT WITH (?<managed>.{{1,260}})"
    )]
    private static partial Regex HasAgreement();

    [GeneratedRegex(
        $"{Filer}(?: [A-Z0-9]+){{0,12}}? PROVIDES? (?:INVESTMENT|DISCRETIONARY) (?:MANAGEMENT|ADVISORY) SERVICES TO (?<managed>.{{1,260}})"
    )]
    private static partial Regex ProvidesServices();

    [GeneratedRegex(
        $@"(?<managed>.{{0,260}})\b(?:MANAGED|ADVISED)(?: (?:DIRECTLY|INDIRECTLY|AND|OR|EXCLUSIVELY|SOLELY|MANAGED|ADVISED))* BY (?:(?:ITS|THEIR|THE) {Roles} )?{Filer}"
    )]
    private static partial Regex ManagedByFiler();

    [GeneratedRegex($@"(?<managed>.{{0,260}})\bWHOSE {Roles} (?:IS|ARE) {Filer}")]
    private static partial Regex WhoseRoleIsFiler();

    [GeneratedRegex(
        $@"(?<managed>.{{0,260}})\b(?:FOR|TO|OF) WHICH {Filer}{Described}(?:ACTS? AS|SERVES? AS|IS) {Article}{Roles}\b"
    )]
    private static partial Regex OfWhichFilerIs();

    [GeneratedRegex($" AND (?:THE )?{Roles} (?:OF|TO|FOR) ")]
    private static partial Regex AndRoleOf();

    [GeneratedRegex(
        $"{Filer}{Described}(?:WHICH |EACH OF WHICH )?(?:(?:ALSO|ULTIMATELY|GENERALLY) )?(?:HAS|HAVE|HOLDS|EXERCISES?|POSSESSES|RETAINS|SHARES?) (?:THE )?{Power}(?<managed>.{{0,200}})"
    )]
    private static partial Regex HasPower();

    [GeneratedRegex(
        $@"\bDELEGATED (?:[A-Z]+ ){{0,4}}?{Power}(?<managed>(?: [A-Z0-9]+){{0,10}}?) TO {Filer}"
    )]
    private static partial Regex DelegatesPower();

    [GeneratedRegex(
        $"{Power}(?<managed>(?: [A-Z0-9]+){{0,14}}?) (?:IS|ARE)(?: [A-Z]+)? (?:EXERCISED|HELD|VESTED|MADE)(?: SOLELY)? (?:BY|IN|WITH) {Filer}"
    )]
    private static partial Regex PowerIsFilers();

    // "Does not have discretion over", "advises accounts other than these shares".
    [GeneratedRegex(
        @"\b(?:NOT|NO|NEITHER|WITHOUT)(?: [A-Z]+){0,4}? (?:ADVISE|MANAGE|DISCRETION|VOTING|DISPOSITIVE|INVESTMENT (?:POWER|DISCRETION|CONTROL))\b|\b(?:NOT|NO|EXCLUDING|OTHER THAN)(?: [A-Z]+){0,3}? (?:OVER|WITH RESPECT TO|FOR|TO|AS TO) (?:THE|THESE|SUCH|THOSE|ANY)(?: OF THE| OF THESE)?(?: REPORTED)? (?:SHARES|SECURITIES)\b"
    )]
    private static partial Regex Denies();

    // The manager of a vehicle's general partner is a link up the chain, not the vehicle's manager.
    [GeneratedRegex(
        @"^(?:(?:THE|ITS|EACH|SUCH|A|AN|BOTH|OF) )*(?:SOLE |ULTIMATE |INVESTMENT )*(?:GENERAL PARTNERS?|MANAGING MEMBERS?|MANAGERS?|ADVIS[EO]RS?|SOLE MEMBERS?|MEMBERS?|PARENT|DIRECTORS|BOARD) (?:OF|TO|FOR)\b"
    )]
    private static partial Regex AnotherEntity();

    // A vehicle a note does not name: "private funds", "the partnership", "these shares". A fund's
    // general partner or manager is no fund.
    [GeneratedRegex(
        @"\b(?:FUNDS?(?! (?:[IVX0-9]+ )?(?:GP|GENPAR|GENERAL|MANAGEMENT|MANAGERS?|ADVIS[EO]RS?)\b)|ACCOUNTS?|CLIENTS?|INVESTMENT VEHICLES?|(?:THE|SUCH|THIS|THESE|THOSE) (?:PARTNERSHIPS?|ENTITY|ENTITIES|TRUSTS?|VEHICLES?|SHARES|SECURITIES|HOLDERS?))\b"
    )]
    private static partial Regex Pool();

    [GeneratedRegex(
        $@" (?:(?:THE |ITS )?(?:SOLE |ULTIMATE )*(?:GENERAL PARTNER|MANAGING MEMBER|MANAGER|SOLE MEMBER) OF|PURSUANT|IS|ARE|WAS|HAS|HAVE|MAY|WHICH|WHO|WHOM|WHOSE|DISCLAIMS?|EXERCISES?|POSSESS(?:ES)?|AS SUCH|MR|MS|DR|{Filer})\b"
    )]
    private static partial Regex NextClause();

    private const string Held =
        "(?: (?:DIRECTLY|INDIRECTLY|BENEFICIALLY|OF|RECORD|AND|SOLELY|IN|THE|NAME|FOR|ACCOUNT|ACCOUNTS))*";

    [GeneratedRegex(
        $@"\b(?:HELD|OWNED|HOLDINGS|PURCHASED|ACQUIRED){Held}(?: BY| OF)(?: AND THROUGH)? (?:THE )?((?:[A-Z0-9]+ ?){{1,12}})"
    )]
    private static partial Regex HeldByVehicle();

    [GeneratedRegex(
        @"^(.+?) (?:(?:DIRECTLY|BENEFICIALLY|CURRENTLY) )*(?:HOLDS|OWNS|IS THE (?:SOLE )?(?:DIRECT |RECORD |REGISTERED |BENEFICIAL )?(?:HOLDER|OWNER)|IS THE HOLDER OF RECORD)\b"
    )]
    private static partial Regex VehicleHolds();

    [GeneratedRegex("^AN? ")]
    private static partial Regex Apposition();

    [GeneratedRegex("^(?: AN? .{1,60})?$")]
    private static partial Regex OnlyApposition();

    [GeneratedRegex(" (?:OF|TO|FOR|BY) (?:THE )?")]
    private static partial Regex Object();

    [GeneratedRegex(
        $@"(?<![A-Z0-9])([0-9]{{4,12}}|[1-9][0-9]{{0,2}}(?= (?:[A-Z][A-Z0-9]* ){{0,5}}?(?:SHARES|UNITS|STOCK)\b)) (?:(?![0-9]{{3,}} )[A-Z0-9]+ ){{0,14}}?(?:HELD|OWNED|HOLDINGS){Held}(?: BY| OF| IN| FOR)?(?: THE)? ((?:(?![0-9]{{3,}} )[A-Z0-9]+ ){{1,14}})"
    )]
    private static partial Regex CountHeldBy();

    // A full stop ends a sentence unless it is an abbreviation's or stands inside a legal form.
    [GeneratedRegex(
        """(?:(?<=[a-z0-9)\]"”%])(?<!\bMr)(?<!\bMrs)(?<!\bMs)(?<!\bDr)(?<!\bInc)(?<!\bCorp)(?<!\bLtd)(?<!\bCo)(?<!\bNo)(?<!\bSt)(?<!\bJr)(?<!\bSr)\.\s+(?=["“(]?[A-Z]))|(?:\.\s+(?=["“(]?(?:The|Mr|Mrs|Ms|Dr|Each|By|As|In|This|These|Such|Accordingly|Consequently|Pursuant|Because|All|Neither|None|No|Voting|Shares|Securities|Represents|Consists|Includes|Reflects|Therefore|Any|Both|It|They|He|She)\b))|;|\|\|"""
    )]
    internal static partial Regex Sentence();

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
