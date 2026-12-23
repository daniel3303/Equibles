using System.Globalization;
using System.Text.RegularExpressions;

namespace Equibles.CommonStocks.BusinessLogic.CusipHandover;

/// <summary>Compares the ratio of <see cref="HolderContinuityFigures"/> with the ratios documents state.</summary>
public static partial class HolderRatio
{
    // The figures' ratio comes from whole shares, so it can miss the stated one by a rounding.
    private const decimal Tolerance = 0.001m;

    private static readonly string[] Numbers =
    [
        "one",
        "two",
        "three",
        "four",
        "five",
        "six",
        "seven",
        "eight",
        "nine",
        "ten",
    ];

    private static readonly Dictionary<string, decimal> Parts = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        ["half"] = 2,
        ["third"] = 3,
        ["quarter"] = 4,
        ["fourth"] = 4,
        ["fifth"] = 5,
        ["tenth"] = 10,
        ["twentieth"] = 20,
    };

    /// <param name="ratio">New shares for each old one, "1/10" for one in ten.</param>
    public static bool Is(string ratio, decimal stated) =>
        Parse(ratio) is { } held && Math.Abs(held - stated) <= Tolerance * stated;

    /// <summary>
    /// The shares one depositary receipt stands for, as its registered title states them; null when
    /// the title states none.
    /// </summary>
    public static decimal? SharesPerReceipt(string title)
    {
        var match = Represents().Match(title ?? string.Empty);
        if (!match.Success)
            return null;
        var part = match.Groups["part"];
        if (part.Success)
            return 1 / Parts[part.Value];
        var number = match.Groups["number"].Value;
        var word = Array.FindIndex(
            Numbers,
            candidate => candidate.Equals(number, StringComparison.OrdinalIgnoreCase)
        );
        return word >= 0 ? word + 1 : Parse(number);
    }

    private static decimal? Parse(string ratio)
    {
        var terms = (ratio ?? string.Empty).Split('/');
        if (
            terms.Length > 2
            || !decimal.TryParse(
                terms[0],
                NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var numerator
            )
        )
            return null;
        if (terms.Length == 1)
            return numerator > 0 ? numerator : null;
        return
            decimal.TryParse(
                terms[1],
                NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var denominator
            )
            && denominator > 0
            && numerator > 0
            ? numerator / denominator
            : null;
    }

    [GeneratedRegex(
        @"\brepresent(?:s|ing)\s+(?:the right to receive\s+)?(?:an?\s+|one[\s-]+)?(?:(?<part>half|third|quarter|fourth|fifth|tenth|twentieth)\b|(?<number>\d+/\d+|\d+(?:\.\d+)?|one|two|three|four|five|six|seven|eight|nine|ten)(?:st|nd|rd|th)?\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Represents();
}
