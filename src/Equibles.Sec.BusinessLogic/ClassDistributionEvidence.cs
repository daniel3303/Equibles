using System.Globalization;
using System.Text.RegularExpressions;

namespace Equibles.Sec.BusinessLogic;

// An announcement or a record date does not say that the shares actually went out.
// Keep the exchange terms and the completed distribution in adjacent, affirmative sentences.
public static partial class ClassDistributionEvidence
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Date = @"(?<day>[a-z]+ \d{1,2}, \d{4})";
    private const string Stock = @"(?:non[- ]voting )?common stock";
    private const string Owner = @"(?:the company's |our )?";
    private const string Recipients =
        Owner + @"common stock(?: and class (?!\k<letter> )\w (?:common )?stock)?";
    private const string Terms =
        @"The stock dividend was in the form of (?<count>one|two|three|[123]) shares? of "
        + Owner
        + @"class (?<letter>[a-z]) "
        + Stock
        + @" for each (?:outstanding )?share of "
        + Recipients
        + @"\.";

    [GeneratedRegex(
        @"(?:^|(?<=[.!?] ))"
            + Terms
            + @" Class \k<letter> "
            + Stock
            + @"(?: certificates)? (?:were|was) distributed to (?:stockholders|shareholders) on "
            + Date
            + @"\.",
        Options
    )]
    private static partial Regex Distributed();

    [GeneratedRegex(
        @"(?:^|(?<=[.!?] ))On "
            + Date
            + @", (?:we|the company) issued a stock dividend on "
            + Owner
            + @"common stock(?: and class \w (?:common )?stock)?(?: to stockholders of record as of [a-z]+ \d{1,2}, \d{4})?\. "
            + Terms,
        Options
    )]
    private static partial Regex Issued();

    // A cash flow describes operations, including distribution businesses. It is not a payment option.
    private const string Cash = @"\bcash\b(?![- ]flows?\b)";
    private const string Reversal = @"\b(?:cancelled|canceled|rescinded|revoked|withdrawn)\b";

    [GeneratedRegex(
        @"\b(?:cash (?:dividend|distribution)s?|dividends? (?:paid |payable )?in cash|dividends? of \$)\b"
            + "|"
            + Reversal
            + @" (?:the |this )?(?:stock )?(?:dividend|distribution)\b"
            + @"|\b(?:dividend|distribution)\b[^.!?;|]{0,100}(?:"
            + Cash
            + "|"
            + Reversal
            + @"|\$\s*\d+(?:\.\d+)? per share\b)"
            + @"|\b(?:paid|received|distributed) [^.!?]{0,45}\bcash (?:per|for each|in lieu)\b"
            + @"|\b(?:cash (?:instead of|in lieu of|or) shares|shares or cash)\b",
        Options
    )]
    private static partial Regex Counterevidence();

    [GeneratedRegex(Cash + @"|\$\s*\d|" + Reversal, Options)]
    private static partial Regex NearbyConflict();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public static bool Confirms(string text, DateOnly exDate, int shares, string classLetter)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var normalized = Spaces().Replace(text.Replace('’', '\''), " ").Trim();
        if (Counterevidence().IsMatch(normalized))
            return false;

        var found = false;
        foreach (
            var statement in Distributed().Matches(normalized).Concat(Issued().Matches(normalized))
        )
        {
            // A separate sentence can add a cash leg without repeating the word "dividend".
            var start = Math.Max(0, statement.Index - 180);
            var end = Math.Min(normalized.Length, statement.Index + statement.Length + 180);
            if (NearbyConflict().IsMatch(normalized.AsSpan(start, end - start)))
                return false;
            var count = statement.Groups["count"].Value.ToLowerInvariant() switch
            {
                "one" or "1" => 1,
                "two" or "2" => 2,
                _ => 3,
            };
            if (string.IsNullOrEmpty(classLetter))
                classLetter = statement.Groups["letter"].Value;
            if (
                count != shares
                || !statement
                    .Groups["letter"]
                    .Value.Equals(classLetter, StringComparison.OrdinalIgnoreCase)
                || !DateOnly.TryParseExact(
                    statement.Groups["day"].Value,
                    "MMMM d, yyyy",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var paid
                )
                || paid != exDate.AddDays(-1)
            )
                return false;
            found = true;
        }
        return found;
    }
}
