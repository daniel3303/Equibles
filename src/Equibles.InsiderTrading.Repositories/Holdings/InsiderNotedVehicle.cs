using System.Text.RegularExpressions;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// The vehicle a balance's own notes say holds all of it, and every holder they word at all.
/// <para>
/// <see cref="Name"/> is set only when the notes assign the whole balance to one exactly named
/// vehicle: each statement that the shares are held or owned must name it, and a count beside it
/// must be the balance's own. <see cref="Worded"/> proves no holder; it says what a balance cannot
/// be when the words disagree.
/// </para>
/// </summary>
internal sealed partial record InsiderNotedVehicle(string Name, IReadOnlySet<string> Worded)
{
    private const int LongestBareName = 14;

    private const RegexOptions AnyCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // The words that may stand alone before "held by": "which are directly held by".
    private static readonly HashSet<string> Auxiliaries =
    [
        .. "are is were was been directly indirectly beneficially represents represent reflects reflect and also".Split(
            ' '
        ),
    ];

    public static InsiderNotedVehicle Read(
        IReadOnlyList<string> notes,
        long balance,
        InsiderVehicleAliases aliases
    )
    {
        var reading = new Reading(balance, aliases);
        var texts = notes.Select(note => InsiderVehicleNames.Plain(note).Trim()).ToList();
        foreach (var text in texts)
        {
            if (reading.ReadBareName(text))
                continue;
            foreach (var sentence in InsiderHoldingAdvisers.Sentence().Split(text))
            {
                reading.ReadHeldBy(sentence);
                reading.ReadHolds(sentence);
            }
        }
        if (reading.Holders.Count == 0)
        {
            foreach (
                var sentence in texts.SelectMany(text =>
                    InsiderHoldingAdvisers.Sentence().Split(text)
                )
            )
                reading.ReadReceivers(sentence);
            return new InsiderNotedVehicle(null, reading.Mentioned);
        }

        var names = reading.Holders.Select(holder => holder.Name).ToHashSet();
        var beneficiaries = reading
            .Holders.Select(holder => holder.Beneficiary)
            .Where(beneficiary => beneficiary.Length > 0)
            .ToHashSet();
        var exact = names.Count == 1 && !reading.IsUnclear && beneficiaries.Count <= 1;
        return new InsiderNotedVehicle(
            exact ? string.Join(" / ", names.Concat(beneficiaries)) : null,
            names
        );
    }

    /// <summary>Whether the notes say, in a sentence of their own, that the vehicle holds shares.</summary>
    public static bool SayHolds(IReadOnlyList<string> notes, string vehicle) =>
        notes
            .Select(InsiderVehicleNames.Plain)
            .Any(note =>
                HeldBy()
                    .Matches(note)
                    .Any(held =>
                        InsiderVehicleNames.NamesAlone(note[(held.Index + held.Length)..], vehicle)
                    )
            );

    private sealed class Reading(long balance, InsiderVehicleAliases aliases)
    {
        public List<(string Name, string Beneficiary)> Holders { get; } = [];

        /// <summary>Vehicles the notes say received shares or power over them, holding or not.</summary>
        public HashSet<string> Mentioned { get; } = [];

        /// <summary>A statement of who holds the shares names nobody exactly, or only a part.</summary>
        public bool IsUnclear { get; private set; }

        // "By the Doe Family Trust", or the name alone.
        public bool ReadBareName(string text)
        {
            var name = LeadingHolder().Replace(text, "");
            if (
                text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length
                    > LongestBareName
                || HeldBy().IsMatch(text)
                || Holds().IsMatch(text)
                || AnotherSentence().IsMatch(name)
                || InsiderVehicleNames.Read(name.TrimEnd('.'), aliases) is not { } vehicle
                || !(
                    StartsWithPreposition().IsMatch(text)
                    // "John Smith III" alone says nothing of ownership; "Acme Fund III" is a holder.
                    || InsiderHolderNames.IsEntity(Generation().Replace(vehicle.Key, ""))
                )
            )
                return false;
            Add(vehicle);
            return true;
        }

        // "The shares are held of record by X".
        public void ReadHeldBy(string sentence)
        {
            foreach (Match held in HeldBy().Matches(sentence))
            {
                var before = sentence[..held.Index];
                var after = sentence[(held.Index + held.Length)..];
                var clause = ClauseBreak().Split(before)[^1];
                var isBare = string.IsNullOrWhiteSpace(clause);
                if (
                    Disclaims().IsMatch(before)
                    || !(
                        NamesShares().IsMatch(clause)
                        || clause
                            .ToLowerInvariant()
                            .Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
                            .All(Auxiliaries.Contains)
                    )
                    // A percentage of the vehicle itself, not of the shares.
                    || OwnedInPart().IsMatch(before)
                    || (
                        isBare
                        && !string.IsNullOrWhiteSpace(before)
                        && !NamesShares().IsMatch(before)
                    )
                )
                    continue;
                var vehicle = InsiderVehicleNames.Read(after, aliases);
                // "Power over the shares held by X" says who X is, not who holds this balance.
                if (PowerOver().IsMatch(before))
                {
                    if (vehicle != null)
                        Mentioned.Add(vehicle.Key);
                }
                else if (vehicle != null)
                    Add(vehicle, before);
                else if (
                    !(
                        held.Groups[1].Value.Equals("in", StringComparison.OrdinalIgnoreCase)
                        && !IsVehicleAhead(after)
                    ) && !PointsBack(after)
                )
                    IsUnclear = true;
            }
        }

        // "Held in lots", "held in 2024".
        private static bool IsVehicleAhead(string after) =>
            SomeVehicle().IsMatch(after)
            || VehicleForm().IsMatch(after.Length > 60 ? after[..60] : after);

        // "X is the record holder of the shares", "X directly owns these shares".
        public void ReadHolds(string sentence)
        {
            foreach (Match holds in Holds().Matches(sentence))
            {
                var before = sentence[..holds.Index];
                var after = sentence[(holds.Index + holds.Length)..];
                var words = after.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (
                    Disclaims().IsMatch(before)
                    || AndControls().IsMatch(after)
                    || !NamesShares().IsMatch(string.Join(' ', words.Take(14)))
                    || NotTheShares().IsMatch(after)
                    || (
                        InterestAhead().IsMatch(after)
                        && !NamesShares().IsMatch(after.Length > 40 ? after[..40] : after)
                    )
                )
                    continue;
                var subject = TrailingRelative().Replace(before, "");
                if (EndsInPronoun().IsMatch(subject))
                    continue;
                var vehicle = string.IsNullOrWhiteSpace(subject)
                    ? null
                    : InsiderVehicleNames.Read(subject + " is", aliases);
                if (vehicle != null)
                    Add(vehicle, string.Join(' ', words.Take(10)));
                else if (!PointsBack(subject))
                    IsUnclear = true;
            }
        }

        // "Shares issued to X", "purchased by X": who the shares went to, not who holds them.
        public void ReadReceivers(string sentence)
        {
            foreach (Match received in Receives().Matches(sentence))
            {
                var before = sentence[..received.Index];
                if (
                    Disclaims().IsMatch(before)
                    || (!string.IsNullOrWhiteSpace(before) && !NamesShares().IsMatch(before))
                )
                    continue;
                var after = sentence[(received.Index + received.Length)..];
                if (InsiderVehicleNames.Read(after, aliases) is { } vehicle)
                    Mentioned.Add(vehicle.Key);
            }
        }

        private void Add(InsiderVehicleName vehicle, string countWords = null)
        {
            if (countWords != null)
                IsUnclear |= IsPart(countWords);
            var beneficiary = WhoBenefits().Match(vehicle.Rest);
            Holders.Add(
                (
                    vehicle.Key,
                    beneficiary.Success ? InsiderVehicleNames.Key(beneficiary.Groups[1].Value) : ""
                )
            );
        }

        // "Includes shares held by X", or a count that is not the balance's.
        private bool IsPart(string words)
        {
            if (Includes().IsMatch(words) && !StatesCount().IsMatch(words))
                return true;
            var counts = InsiderVehicleNames.Counts(words).ToList();
            return counts.Count > 0 && Math.Abs(counts[^1].Shares - balance) > 1;
        }

        // "The trust", "such entity" after a named one only points back at it.
        private bool PointsBack(string text)
        {
            if (Holders.Count == 0)
                return false;
            if (Pronoun().IsMatch(text))
                return true;
            var kind = InsiderVehicleNames.Key(BackReference().Match(text).Groups[1].Value);
            var last = Holders[^1].Name;
            return kind.Length > 0
                && (
                    last.Split(' ').Contains(kind)
                    || (AnyEntity().IsMatch(kind) && InsiderHolderNames.IsEntity(last))
                );
        }
    }

    [GeneratedRegex(
        @"^(?:(?:shares|securities)\s+)?(?:held\s+|owned\s+)?(?:directly\s+|indirectly\s+)?(?:by|through|in)\s+(?:the\s+)?",
        AnyCase
    )]
    private static partial Regex LeadingHolder();

    [GeneratedRegex(@"[.;]\s+\S")]
    private static partial Regex AnotherSentence();

    [GeneratedRegex(@"^(?:by|through|in)\b", AnyCase)]
    private static partial Regex StartsWithPreposition();

    [GeneratedRegex(
        @"\b(?:held|owned)\s+(?:(?:also|collectively|directly|indirectly|beneficially|solely|legally|jointly|of record|in the name|for the account|and)\s+)*(by|of|in)\s+",
        AnyCase
    )]
    private static partial Regex HeldBy();

    [GeneratedRegex(
        @"\b(?:(?:directly|beneficially|currently|also|jointly|indirectly)\s+)*(?:(?:holds|owns)\b|is\s+the\s+(?:(?:sole|direct|record|registered|beneficial|legal)\s+(?:and\s+)?)*(?:holder|owner)\b(?:\s+of\s+record)?)",
        AnyCase
    )]
    private static partial Regex Holds();

    [GeneratedRegex(
        @"\b(?:(?:issued|transferred|contributed|gifted)\s+to|(?:purchased|acquired|bought|received)\b(?:\s+in\s+the\s+open\s+market)?(?:\s+directly)?\s+by)\s+",
        AnyCase
    )]
    private static partial Regex Receives();

    [GeneratedRegex(@"[,;:()]|\b(?:which|who|that|and)\b")]
    private static partial Regex ClauseBreak();

    [GeneratedRegex(@"\b(?:shares?|securities|stock|units?|ADSs?|ADRs?)\b", AnyCase)]
    private static partial Regex NamesShares();

    [GeneratedRegex(@"\b(?:deemed|disclaim\w*|admission|admit\w*)\b", AnyCase)]
    private static partial Regex Disclaims();

    [GeneratedRegex(@"\b(?:wholly|majority|percent|interests?)\W*$|%\W*$", AnyCase)]
    private static partial Regex OwnedInPart();

    [GeneratedRegex(
        @"\b(?:over|with respect to|as to|interests?\s+in|dispos\w+\s+of|vote|voting|control\s+of|ownership\s+of|respecting|regarding|all\s+of)\s+(?:(?:the|any|all|such|these|those|of|reported|common|ordinary|class|[a-c]|aforementioned)\s+)*(?:shares?|securities|stock|units?)(?:\s+of\s+(?:class\s+[a-c]\s+)?(?:common\s+|ordinary\s+)?(?:stock|shares))?(?:\s+(?:that\s+)?(?:are|is|were))?\s*(?:directly\s*)?$",
        AnyCase
    )]
    private static partial Regex PowerOver();

    [GeneratedRegex(@"^(?:an?|various|certain|one|two|three)\b", AnyCase)]
    private static partial Regex SomeVehicle();

    [GeneratedRegex(@"\btrust|\bLLC|\bL\.?P\b", AnyCase)]
    private static partial Regex VehicleForm();

    [GeneratedRegex(@"^\s+and\s+controls?\b")]
    private static partial Regex AndControls();

    [GeneratedRegex(
        @"^\s+(?:sole|shared|voting|power|entities|(?:all\s+of\s+)?the\s+(?:equity|membership|general)|an?\s+interest|approximately|\d+(?:\.\d+)?%)",
        AnyCase
    )]
    private static partial Regex NotTheShares();

    [GeneratedRegex(@"^.{0,40}?\b(?:interests?|power|control)\b", AnyCase)]
    private static partial Regex InterestAhead();

    [GeneratedRegex(@"\s*,?\s*(?:which|who|that)\s*$")]
    private static partial Regex TrailingRelative();

    [GeneratedRegex(@"\b(?:it|they|he|she)\s*$", AnyCase)]
    private static partial Regex EndsInPronoun();

    [GeneratedRegex(@"^\s*(?:it|them)\b")]
    private static partial Regex Pronoun();

    [GeneratedRegex(@"^\s*(?:the|such|said)\s+([A-Za-z]+)\b")]
    private static partial Regex BackReference();

    [GeneratedRegex("^(?:ENTITY|PARTNERSHIP|FUND)$")]
    private static partial Regex AnyEntity();

    [GeneratedRegex(" (?:JR|SR|II|III|IV|V)$")]
    private static partial Regex Generation();

    // "of which the sole beneficiary is Jane Doe" tells two trusts of one name apart.
    [GeneratedRegex(
        @"\b(?:sole\s+|primary\s+)?beneficiar(?:y|ies)\b(?:\s+of\s+(?:which|whom|the\s+trust))?\s+(?:is|are)\b(.*)$",
        AnyCase | RegexOptions.Singleline
    )]
    private static partial Regex WhoBenefits();

    [GeneratedRegex(@"\binclud", AnyCase)]
    private static partial Regex Includes();

    [GeneratedRegex(InsiderVehicleNames.CountPattern)]
    private static partial Regex StatesCount();
}
