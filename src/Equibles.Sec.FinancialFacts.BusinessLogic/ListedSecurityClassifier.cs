using System.Globalization;
using System.Text.RegularExpressions;
using Equibles.CommonStocks.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Maps a security's SEC 12(b) registration title (<c>dei:Security12bTitle</c>)
/// to its <see cref="ListedSecurityType"/>. The title is the issuer's own
/// authoritative statement of what the listed security is, so this is a
/// deterministic mapping of the designated field — not a ticker or company-name
/// heuristic, which the data-accuracy rules forbid.
///
/// <para>
/// A title that is only the word "Common" is common stock. Every other title follows
/// three ordered rules, matching whole words except "preferred", which filers run
/// into the word beside it:
/// <list type="number">
/// <item>Rider clauses are stripped first — parenthetical segments, trailing
/// "associated …" language ("Common Stock (and associated Preferred Share
/// Purchase Rights)") and a trailing "including … rights" clause ("Common
/// Stock, $0.01 par value including the Preferred Stock Purchase Rights")
/// describe a poison-pill rider attached to the security, not the security
/// itself; classifying them would exclude genuine common stock.</item>
/// <item>A "purchase warrants/rights/units" phrase names the security by its
/// trailing head noun ("Common Stock Purchase Warrants" is a listed warrant),
/// so that wrapper wins. The phrase requires the wrapper immediately after
/// "purchase": "Warrants to purchase Common Units" does not fire it.</item>
/// <item>Otherwise the kind whose keyword appears EARLIEST in the remaining
/// title wins (and a depositary share whose remainder names none is preferred when
/// the parenthetical right after it represents preferred shares) — titles lead with the security's own noun and then describe
/// what they bundle ("Units, each consisting of one share of Class A Common
/// Stock and one Warrant") or convert into ("Warrants to purchase Common
/// Units").</item>
/// </list>
/// One deliberate asymmetry: bare "depositary shares" is not a common-equity
/// keyword (those receipts usually wrap a preferred series, named later in the
/// title), while "American depositary shares" is — an ADS is the US-listed
/// form of ordinary shares. Titles matching nothing map to
/// <see cref="ListedSecurityType.Other"/>, which surfaces treat exactly like
/// <see cref="ListedSecurityType.Unknown"/> — exclusion always requires
/// positive evidence.
/// </para>
/// </summary>
public static class ListedSecurityClassifier
{
    // Whole-word, case-insensitive tests. Word boundaries stop "rights" from
    // matching inside "brights" and "unit" inside "united"; singular/plural is
    // handled by matching the stem with an optional 's'.
    private static readonly (Regex Pattern, ListedSecurityType Type)[] Kinds =
    [
        (Pattern("warrants?"), ListedSecurityType.Warrants),
        (Pattern("rights?"), ListedSecurityType.Rights),
        (Pattern("units?"), ListedSecurityType.Units),
        // Filers run "preferred" into its neighbours ("PerpetualPreferred Stock", "PreferredShares")
        // and abbreviate it; "TruPS" are trust preferred securities.
        (
            new Regex(
                @"preferred|\b(?:preference|prefs?|pfds?|trups)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
            ),
            ListedSecurityType.PreferredShares
        ),
        // "ETN" is the exchange-traded note's own abbreviation, which issuers file as the title's head noun.
        (
            Pattern("notes?|debentures?|bonds?|etns?|(?:debt|subordinated|capital) securities"),
            ListedSecurityType.DebtSecurities
        ),
        (
            Pattern(
                "common (stock|shares?)|ordinary shares?|american depositary (shares?|receipts?)|shares? of beneficial interest"
            ),
            ListedSecurityType.CommonShares
        ),
    ];

    // A depositary share of the issuer's own security can say what it represents only in the
    // parenthetical right after it, which Classify strips; an American or global one is the listed
    // form of ordinary shares.
    private static readonly Regex OwnDepositary = new(
        @"(?<!\b(?:american|global)\s+)\bdeposit[ao]ry\s+(?:shares?|shrs?)\s*\((?<represented>[^)]*)\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    // Rider language: a parenthetical segment, or a clause from "associated"
    // (optionally led by ", and" / "together with") to the end of the title.
    // Both describe something attached to the listed security, except the parenthetical OwnDepositary reads.
    private static readonly Regex Parenthetical = new(
        @"\([^)]*\)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled
    );
    private static readonly Regex AssociatedTail = new(
        @"[,;]?\s+(and\s+|together\s+with\s+)?(the\s+)?associated\b.*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    // "…, including the Preferred Stock Purchase Rights": the rights ride on the security named before it.
    private static readonly Regex IncludedRightsTail = new(
        @"[,;]?\s*\bincluding\b.*\brights?\b.*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
    );

    // "… Purchase Warrants" / "… Purchase Rights" / "… Purchase Units": the
    // wrapper immediately after "purchase" is the title's head noun.
    private static readonly (Regex Pattern, ListedSecurityType Type)[] PurchaseWrappers =
    [
        (Pattern("purchase warrants?"), ListedSecurityType.Warrants),
        (Pattern("purchase rights?"), ListedSecurityType.Rights),
        (Pattern("purchase units?"), ListedSecurityType.Units),
    ];

    private static Regex Pattern(string body) =>
        new(
            $@"\b(?:{body})\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled
        );

    // The listed unit is a depositary receipt. Deliberately matched against the RAW title, not
    // the rider-stripped one Classify uses: the question here is only whether the issuer names
    // an American Depositary Share anywhere in the title it registered, and a title can put that
    // phrase inside a parenthetical ("Ordinary Shares (represented by American Depositary
    // Shares)") that Classify strips before choosing a kind.
    //
    // "Deposit[ao]ry" spells the issuer's own typo into the pattern rather than around it. The
    // canonical word is "depositary"; a handful of filers register "American Depository Shares"
    // instead, and because this is the title THEY filed there is nothing upstream to normalize
    // it. "American" is required either way, so the far commoner preferred-stock form
    // ("Depositary Shares, each representing a 1/1,000th interest in a share of Series A
    // Preferred Stock") cannot match: that one is a fractional interest in the issuer's OWN
    // preferred, counted on the same basis as the cover page, and there is no unit mismatch.
    // A Global Depositary Share carries the same mismatch and is deliberately left out: every GDS
    // issuer on record files as a foreign private issuer, so the form-based guard already answers
    // for them, and one unexercised alternation is a rule nothing pins.
    private static readonly Regex AmericanDepositary = Pattern(
        "american deposit[ao]ry (shares?|receipts?)"
    );

    /// <summary>
    /// True when the issuer's own registered title says the LISTED security is an American
    /// Depositary Share or Receipt.
    /// </summary>
    ///
    /// <remarks>
    /// A separate question from <see cref="Classify"/>, which answers what KIND of security is
    /// listed (an ADS over ordinary shares is common equity, and classifies as such). This one
    /// answers what UNIT the listing is quoted in, which is what a share count has to agree with:
    /// the depositary receipt is priced per receipt while the issuer's SEC cover page counts
    /// ordinary shares, and the two differ by the deposit ratio. Callers use it to refuse to mix
    /// the bases, never to derive the ratio — the ratio is stated in prose and reading a number
    /// out of prose is exactly what the registered title is authoritative INSTEAD of.
    /// </remarks>
    public static bool IsAmericanDepositary(string securityTitle) =>
        !string.IsNullOrWhiteSpace(securityTitle) && AmericanDepositary.IsMatch(securityTitle);

    // "each representing 900 Class A ordinary shares", "each ADS represents 15 ordinary shares":
    // a whole number in digits straight after the verb. A fraction ("one half of", "0.4",
    // "1/1,000th") and the inverse form ("each twenty ADSs representing one share") never match,
    // so a receipt worth less than one share reads as no ratio.
    private static readonly Regex SharesPerReceipt = Pattern(
        @"represent(?:s|ing)\s+(?<count>\d{1,3}(?:,\d{3})+|\d+)\s+(?:[a-z][a-z\-]*\s+){0,4}?shares?"
    );

    /// <summary>
    /// The whole number of underlying shares one American Depositary Share stands for, as the
    /// issuer's registered title states it in digits. False when the title names no receipt or
    /// states no such number.
    /// </summary>
    ///
    /// <remarks>
    /// A title is registered once and a deposit ratio changes without it, so the number is
    /// evidence of scale only: enough to tell a count of receipts from a count of the shares
    /// behind them, never a divisor for a stored figure.
    /// </remarks>
    public static bool TryReadSharesPerReceipt(string securityTitle, out long sharesPerReceipt)
    {
        sharesPerReceipt = 0;
        if (!IsAmericanDepositary(securityTitle))
            return false;

        var match = SharesPerReceipt.Match(securityTitle);
        return match.Success
            && long.TryParse(
                match.Groups["count"].Value.Replace(",", ""),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out sharesPerReceipt
            )
            && sharesPerReceipt > 0;
    }

    public static ListedSecurityType Classify(string securityTitle)
    {
        if (string.IsNullOrWhiteSpace(securityTitle))
            return ListedSecurityType.Unknown;

        // Some companies file their common stock under this one word. The whole title must be it: "Class A Common" or
        // "Common (…)" leaves open what the listed security is, so those stay with the rules below.
        if (securityTitle.Trim().Equals("Common", StringComparison.OrdinalIgnoreCase))
            return ListedSecurityType.CommonShares;

        var title = WithoutRiderTails(Parenthetical.Replace(securityTitle, " "));
        if (string.IsNullOrWhiteSpace(title))
            return ListedSecurityType.Other;

        foreach (var (pattern, type) in PurchaseWrappers)
        {
            if (pattern.IsMatch(title))
                return type;
        }

        var kind = EarliestKind(title, Kinds);
        return kind == ListedSecurityType.Other && RepresentsPreferred(securityTitle)
            ? ListedSecurityType.PreferredShares
            : kind;
    }

    // Only shares can be represented, so "the right to receive one preferred share" is a preferred,
    // and a purchase right beside an unnamed share says nothing about that share.
    private static bool RepresentsPreferred(string securityTitle)
    {
        var represented = WithoutRiderTails(
            OwnDepositary.Match(securityTitle).Groups["represented"].Value
        );
        return !PurchaseWrappers.Any(wrapper => wrapper.Pattern.IsMatch(represented))
            && EarliestKind(
                represented,
                Kinds.Where(kind =>
                    kind.Type
                        is ListedSecurityType.PreferredShares
                            or ListedSecurityType.CommonShares
                )
            ) == ListedSecurityType.PreferredShares;
    }

    private static string WithoutRiderTails(string title) =>
        IncludedRightsTail.Replace(AssociatedTail.Replace(title, " "), " ");

    private static ListedSecurityType EarliestKind(
        string title,
        IEnumerable<(Regex Pattern, ListedSecurityType Type)> kinds
    )
    {
        var best = ListedSecurityType.Other;
        var bestIndex = int.MaxValue;
        foreach (var (pattern, type) in kinds)
        {
            var match = pattern.Match(title);
            // Strict '<': on the (unobserved) chance two kinds match at the same
            // position, the earlier entry in Kinds wins deterministically.
            if (match.Success && match.Index < bestIndex)
            {
                bestIndex = match.Index;
                best = type;
            }
        }
        return best;
    }
}
