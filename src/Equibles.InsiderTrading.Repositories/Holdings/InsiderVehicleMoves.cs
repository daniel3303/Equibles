using System.Text.RegularExpressions;

namespace Equibles.InsiderTrading.Repositories.Holdings;

/// <summary>
/// Reads what a later filing's notes say became of a vehicle an earlier one named: its shares went
/// elsewhere, another balance now includes them, or the person holds none through it.
/// </summary>
internal static partial class InsiderVehicleMoves
{
    private const RegexOptions AnyCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>
    /// Whether the note accounts for the vehicle's last balance: "78,356 shares transferred from the
    /// Doe Annuity Trust", "a terminating distribution from the Doe GRAT", or a balance that
    /// "includes 3,465,000 shares held by Fund II LP".
    /// </summary>
    public static bool Accounts(string note, string vehicle, string designation, long balance)
    {
        var text = InsiderVehicleNames.Plain(note);
        var sentences = InsiderHoldingAdvisers.Sentence().Split(text);
        return sentences.Any(sentence =>
                CameOutOf(sentence, vehicle, designation, balance)
                || Itemises(sentence, vehicle, designation)
            ) || NamesItsBalance(text, vehicle, designation, balance);
    }

    /// <summary>"Indirectly owned no shares of common stock through Doe LLC".</summary>
    /// <param name="mustStateClass">Whether words that state no share class say too little.</param>
    public static bool SaysNoneIsHeld(
        string note,
        string vehicle,
        string designation,
        bool mustStateClass
    )
    {
        var text = InsiderVehicleNames.Plain(note);
        return HoldsNone()
            .Matches(text)
            .Any(none =>
            {
                // Every name behind the words counts, not only the nearest.
                var clause = text[none.Index..Math.Min(text.Length, none.Index + none.Length + 90)];
                return (!mustStateClass || InsiderShareTitles.Designation(clause).Length > 0)
                    && InsiderShareTitles.MaySpeakOf(clause, designation)
                    && Through()
                        .Matches(clause)
                        .Any(through =>
                            InsiderVehicleNames.BeginsWithExactly(
                                text[(none.Index + through.Index + through.Length)..],
                                vehicle
                            )
                        );
            });
    }

    /// <summary>Whether the note names the vehicle in any role.</summary>
    public static bool Names(string note, string vehicle) =>
        $" {InsiderVehicleNames.Key(InsiderVehicleNames.Plain(note))} ".Contains(
            $" {InsiderVehicleNames.Base(vehicle)} ",
            StringComparison.Ordinal
        );

    private static bool CameOutOf(
        string sentence,
        string vehicle,
        string designation,
        long balance
    ) =>
        OutOf()
            .Matches(sentence)
            .Any(source =>
            {
                if (
                    !InsiderVehicleNames.BeginsWithExactly(
                        sentence[(source.Index + source.Length)..],
                        vehicle
                    )
                )
                    return false;
                var before = sentence[..source.Index];
                if (!InsiderShareTitles.MaySpeakOf(before, designation))
                    return false;
                if (Ends().IsMatch(before))
                    return true;
                var (written, shares) = InsiderVehicleNames.Counts(before).LastOrDefault();
                return written != null
                    && InsiderHoldings.Agrees(shares, balance)
                    && Moves().IsMatch(before[(written.Index + written.Length)..]);
            });

    // The vehicle has a count of its own inside another balance, whatever it is now.
    private static bool Itemises(string sentence, string vehicle, string designation) =>
        Item()
            .Matches(sentence)
            .Any(item =>
                !LeavesOut().IsMatch(sentence[..item.Index])
                && InsiderShareTitles.MaySpeakOf(item.Value, designation)
                && !InsiderVehicleNames.IsYear(InsiderVehicleNames.ReadCount(item.Groups[1].Value))
                && InsiderVehicleNames.NamesAlone(sentence[(item.Index + item.Length)..], vehicle)
            );

    private static bool NamesItsBalance(
        string text,
        string vehicle,
        string designation,
        long balance
    ) =>
        InsiderVehicleNames
            .Counts(text)
            .Any(count =>
                InsiderHoldings.Agrees(count.Shares, balance)
                && InsiderShareTitles.MaySpeakOf(
                    text[
                        count.Written.Index..Math.Min(
                            text.Length,
                            count.Written.Index + count.Written.Length + 60
                        )
                    ],
                    designation
                )
                && !LeavesOut()
                    .IsMatch(text[Math.Max(0, count.Written.Index - 60)..count.Written.Index])
            )
        && AnyRole()
            .Matches(text)
            .Any(role =>
                InsiderVehicleNames.NamesAlone(text[(role.Index + role.Length)..], vehicle)
            );

    private const string ThenName = @"\s+(?:the\s+)?(?=(?-i:[A-Z0-9]))";

    [GeneratedRegex(@"\b(?:from|of)" + ThenName, AnyCase)]
    private static partial Regex OutOf();

    [GeneratedRegex(@"\b(?:through|by|in|of)" + ThenName, AnyCase)]
    private static partial Regex Through();

    [GeneratedRegex(@"\b(?:by|from|through|of|in)" + ThenName, AnyCase)]
    private static partial Regex AnyRole();

    [GeneratedRegex(@"\b(?:distribut|transfer|contribut|gift|convey|assign)\w*", AnyCase)]
    private static partial Regex Moves();

    [GeneratedRegex(
        @"\b(?:terminating\s+distribution|final\s+distribution|termination|liquidation|dissolution)\s*$",
        AnyCase
    )]
    private static partial Regex Ends();

    [GeneratedRegex(
        InsiderVehicleNames.CountPattern
            + @"[^.;]{0,90}?\b(?:held|owned)\b[^.;()]{0,40}?\b(?:by|in|through)"
            + ThenName,
        AnyCase
    )]
    private static partial Regex Item();

    [GeneratedRegex(@"\b(?:exclud\w*|not\s+includ\w*|other\s+than|in\s+addition)\b", AnyCase)]
    private static partial Regex LeavesOut();

    [GeneratedRegex(
        @"\b(?:0|no|zero)\s+(?:longer\b|(?:(?:class\s+[a-c]|common|ordinary)\s+)*shares\b)[^.;]{0,90}?\b(?:through|by|in|of)"
            + ThenName,
        AnyCase
    )]
    private static partial Regex HoldsNone();
}
