using System.Globalization;
using System.Text.RegularExpressions;

namespace Equibles.CommonStocks.Data.Helpers;

/// <summary>
/// Display name for a company name SEC states. The filing suffixes SEC appends to tell same-named
/// registrants apart ("/DE/", "/ADR", "/CAN/", a bare trailing slash) are dropped first. Then an
/// all-caps name is title-cased while abbreviations and Roman numerals stay upper case; a name
/// with any lowercase keeps its casing.
/// </summary>
public static class CompanyNameCasing
{
    // A trailing state, country or filer-kind segment of two or three letters, a spelled-out
    // jurisdiction, or a bare slash. A one-letter segment is a legal form ("A/S", "S/A") and stays.
    private static readonly Regex FilingSuffixPattern = new(
        @"\s*/\s*(?:[A-Z]{2,3}|CAYMAN(?:\s+ISLANDS)?|CANADA)?\s*/?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly HashSet<string> UpperCaseAbbreviations = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "LLC",
        "LLP",
        "LP",
        "PLC",
        "NV",
        "SA",
        "AG",
        "SE",
        "AB",
        "ASA",
        "ETF",
        "ADR",
        "REIT",
        "USA",
        "US",
        "UK",
    };

    private static readonly Regex RomanNumeralPattern = new(
        @"^M{0,3}(CM|CD|D?C{0,3})(XC|XL|L?X{0,3})(IX|IV|V?I{0,3})$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    // Three-letter English words that happen to satisfy the Roman regex
    // (MIX=1009, DIV=504, LIV=54, CIV=104). Listing them explicitly keeps
    // legitimate short numerals like XL (40), XC (90), CD (400), CM (900),
    // and combos (XLI, XLV, MII) working.
    private static readonly HashSet<string> RomanNumeralFalsePositives = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "MIX",
        "DIV",
        "LIV",
        "CIV",
    };

    private static bool IsRomanNumeral(string token) =>
        RomanNumeralPattern.IsMatch(token) && !RomanNumeralFalsePositives.Contains(token);

    public static string Normalize(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return name;

        name = WithoutFilingSuffixes(name);

        if (name.Any(char.IsLower))
            return name;

        var titleCased = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.ToLowerInvariant());

        var words = titleCased.Split(' ');
        for (var i = 0; i < words.Length; i++)
        {
            var stripped = words[i].TrimStart('(').TrimEnd('.', ',', ';', ')');
            if (
                stripped.Length > 0
                && (UpperCaseAbbreviations.Contains(stripped) || IsRomanNumeral(stripped))
            )
            {
                words[i] = words[i].ToUpperInvariant();
            }
        }

        return string.Join(' ', words);
    }

    /// <summary>
    /// The name without the filing suffixes SEC appends, keeping its casing. Suffixes stack
    /// ("/OH/ /ADV"), so each is dropped in turn; a name that is only a suffix is kept.
    /// </summary>
    public static string WithoutFilingSuffixes(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return name;
        while (true)
        {
            var trimmed = FilingSuffixPattern.Replace(name, string.Empty, 1);
            if (trimmed.Length == name.Length || string.IsNullOrWhiteSpace(trimmed))
                return name;
            name = trimmed;
        }
    }

    /// <summary>
    /// A company name reduced to uppercase letters and digits after SEC's filing suffixes, so
    /// casing and punctuation differences never make one name look like another; empty when none.
    /// </summary>
    public static string ComparisonKey(string name) =>
        string.IsNullOrWhiteSpace(name)
            ? string.Empty
            : string.Concat(
                WithoutFilingSuffixes(name.Trim())
                    .Where(char.IsLetterOrDigit)
                    .Select(char.ToUpperInvariant)
            );

    private static readonly HashSet<string> CoverNamePlaceholderKeys = new(StringComparer.Ordinal)
    {
        "NA",
        "NONE",
        "NOTAPPLICABLE",
        "NOCHANGE",
        "NOCHANGES",
        "UNCHANGED",
        "NOTCHANGED",
        "NOTCHANGEDSINCELASTREPORT",
        "SAME",
        "SAMEASABOVE",
        "SEEABOVE",
        "FORMERNAME",
        "FORMERADDRESS",
        "FORMERNAMEORFORMERADDRESS",
        "FORMERNAMEORFORMERADDRESSIFCHANGEDSINCELASTREPORT",
        "IFCHANGEDSINCELASTREPORT",
    };

    private static readonly Regex UsPostalCodePattern = new(
        @",\s*(?:[A-Za-z]{2}|[A-Za-z]+(?:\s+[A-Za-z]+)?)\s+\d{5}(?:-\d{4})?\b",
        RegexOptions.Compiled
    );

    private static readonly Regex CanadianPostalCodePattern = new(
        @"(?:,|\s)\s*[A-Z]\d[A-Z]\s?\d[A-Z]\d\b",
        RegexOptions.Compiled
    );

    private static readonly Regex PoBoxPattern = new(
        @"\bP\.?\s*O\.?\s+Box\s+\d+\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex StreetAddressPattern = new(
        @"^\d+[A-Za-z]?(?:-\d+)?\s+[\w\s.'-]{1,60}\b(?:Street|St\.?|Avenue|Ave\.?|Boulevard|Blvd\.?|Road|Rd\.?|Drive|Dr\.?|Lane|Ln\.?|Way|Court|Ct\.?|Place|Pl\.?|Parkway|Pkwy\.?|Highway|Hwy\.?|Plaza|Circle|Trail|Terrace|Turnpike|Expressway|Freeway)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    private static readonly Regex SuiteOrFloorPattern = new(
        @"(?:,|\s)\s*(?:Suite|Ste\.?|Floor|Fl\.?|Room|Rm\.?|Apt\.?|Building|Bldg\.?)\s+#?[A-Za-z0-9-]+\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    /// <summary>
    /// True when a Form 8-K cover-page name field carries placeholder prose ("N/A", "Not Applicable",
    /// "No change", caption boilerplate) or a former mailing address instead of a legal company name.
    /// </summary>
    public static bool IsCoverNamePlaceholderOrAddress(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return true;
        var key = ComparisonKey(value);
        if (key.Length == 0 || CoverNamePlaceholderKeys.Contains(key))
            return true;
        if (
            value.Contains("former address", StringComparison.OrdinalIgnoreCase)
            || value.Contains("if changed since last report", StringComparison.OrdinalIgnoreCase)
        )
            return true;
        var trimmed = value.Trim();
        return UsPostalCodePattern.IsMatch(trimmed)
            || CanadianPostalCodePattern.IsMatch(trimmed)
            || PoBoxPattern.IsMatch(trimmed)
            || StreetAddressPattern.IsMatch(trimmed)
            || SuiteOrFloorPattern.IsMatch(trimmed);
    }
}
