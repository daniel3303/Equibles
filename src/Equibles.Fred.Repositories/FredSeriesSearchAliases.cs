using System.Text.RegularExpressions;
using Equibles.Data;
using Equibles.Fred.Data;

namespace Equibles.Fred.Repositories;

internal static partial class FredSeriesSearchAliases
{
    private static readonly IReadOnlyDictionary<string, string> SeriesIds = new Dictionary<
        string,
        string
    >(StringComparer.OrdinalIgnoreCase)
    {
        ["fed funds rate"] = "FEDFUNDS",
        ["federal funds rate"] = "FEDFUNDS",
        ["jobless claims"] = "ICSA",
        ["initial jobless claims"] = "ICSA",
        ["payrolls"] = "PAYEMS",
        ["nonfarm payrolls"] = "PAYEMS",
        ["non farm payrolls"] = "PAYEMS",
        ["yield curve"] = "T10Y2Y",
        ["treasury yield curve"] = "T10Y2Y",
        ["core cpi"] = "CPILFESL",
    };

    private static readonly string[] PolicyIds =
    [
        EcbInterestRates.SeriesId(EcbInterestRates.DepositFacility),
        EcbInterestRates.SeriesId(EcbInterestRates.MainRefinancing),
        EcbInterestRates.SeriesId(EcbInterestRates.MarginalLending),
    ];

    private static readonly (string Name, string Id)[] National = EcbInterestRates
        .Countries.Select(c =>
            (
                c.Name.ToLowerInvariant(),
                EcbInterestRates.SeriesId(EcbInterestRates.ConvergenceKey(c.Code, c.Currency))
            )
        )
        .ToArray();

    private static readonly (int Years, string Id)[] Curve = EcbInterestRates
        .SpotYears.Select(y => (y, EcbInterestRates.SeriesId(EcbInterestRates.SpotKey(y))))
        .ToArray();

    // Only € denotes this benchmark. Reject other currency symbols before punctuation loss
    // would turn them into bare STR, which intentionally stays an ordinary text search.
    [GeneratedRegex(@"€[\s-]*str\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShortRate();

    [GeneratedRegex(
        @"[\p{Sc}-[€]][\s-]*str\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex OtherCurrencyRate();

    private static string Name(string query) =>
        SearchTerms.Normalize(ShortRate().Replace(query ?? "", " estr "));

    public static string Single(string query) =>
        OtherCurrencyRate().IsMatch(query ?? "") ? null : SingleName(Name(query));

    private static string SingleName(string name)
    {
        if (SeriesIds.TryGetValue(name, out var id))
            return id;

        var key = string.Join(' ', name.Split(' ').Where(w => w != "daily")) switch
        {
            "ecb deposit"
            or "ecb deposit rate"
            or "ecb deposit facility"
            or "ecb deposit facility rate"
            or "deposit facility rate"
            or "deposit facility" => EcbInterestRates.DepositFacility,
            "ecb refi"
            or "ecb refi rate"
            or "ecb main refi rate"
            or "ecb refinancing rate"
            or "ecb main refinancing rate"
            or "ecb main refinancing operations"
            or "ecb main refinancing operations rate"
            or "main refinancing operations"
            or "main refinancing operations rate" => EcbInterestRates.MainRefinancing,
            "ecb marginal lending"
            or "ecb marginal lending rate"
            or "ecb marginal lending facility"
            or "ecb marginal lending facility rate"
            or "marginal lending facility"
            or "marginal lending facility rate" => EcbInterestRates.MarginalLending,
            "estr"
            or "estr rate"
            or "ecb estr"
            or "ecb estr rate"
            or "euro estr"
            or "euro estr rate"
            or "euro short term rate"
            or "euro short term rate estr"
            or "ecb euro short term rate"
            or "ecb euro short term rate estr" => EcbInterestRates.EuroShortTerm,
            _ => null,
        };
        return key == null ? null : EcbInterestRates.SeriesId(key);
    }

    // Parse before Tokenize deduplicates repeated units in "2 year 10 year". A month tenor
    // has no catalogue match. Embedded numbers (T10Y2Y, L40) and bare digits are not tenors.
    [GeneratedRegex(
        @"(?<![\p{L}\p{N}])(\d+)[\s-]*(years?|yrs?|y|months?|mos?|m)(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Maturity();

    // null keeps ordinary text search. An empty set means a recognized but unsupported request.
    public static string[] Search(string query, out string[] excluded)
    {
        excluded = [];
        if (OtherCurrencyRate().IsMatch(query))
            return [];
        var name = Name(query);
        if (SingleName(name) is { } id)
            return [id];

        var years = new List<int>();
        var rest = Maturity()
            .Replace(
                query.ToLowerInvariant(),
                match =>
                {
                    years.Add(
                        match.Groups[2].Value.StartsWith('y')
                        && int.TryParse(match.Groups[1].Value, out var n)
                            ? n
                            : 0
                    );
                    return " ";
                }
            );
        var targets = Group(years.Count == 0 ? name : Name(rest), years);
        if (targets == null && years.Count > 0)
            excluded = Curve
                .Where(c => !years.Contains(c.Years))
                .Select(c => c.Id)
                .Concat(National.Where(_ => !years.Contains(10)).Select(c => c.Id))
                .ToArray();
        return targets;
    }

    private static string[] Group(string name, List<int> years)
    {
        // Positive vocabularies keep a spread, future or different frequency from silently
        // resolving to a real but incompatible rate. Explicit comparisons stay in text search.
        var words = name.Split(' ').ToHashSet();
        var padded = $" {name} ";
        bool Has(string phrase) => padded.Contains($" {phrase} ", StringComparison.Ordinal);
        if (
            words.Overlaps(["us", "usa", "canada", "canadian", "ca"])
            || Has("united states")
            || Has("u s")
        )
            return null;

        var ecb = words.Contains("ecb");
        if (
            words.Contains("estr")
            || Has("euro short term")
            || Has("deposit facility")
            || Has("main refinancing")
            || Has("marginal lending")
            || (ecb && words.Overlaps(["deposit", "refi", "refinancing"]))
        )
            return [];

        if (ecb && words.Overlaps(["policy", "key"]))
            return
                years.Count == 0
                && words.IsSubsetOf(["ecb", "policy", "key", "interest", "rate", "rates", "daily"])
                ? PolicyIds
                : [];

        if (
            (ecb || Has("euro area") || words.Contains("eurozone"))
            && (
                words.Contains("aaa") || Has("spot rate") || Has("spot rates") || Has("yield curve")
            )
        )
        {
            if (
                years.Count > 1
                || !words.IsSubsetOf([
                    "ecb",
                    "euro",
                    "area",
                    "eurozone",
                    "aaa",
                    "government",
                    "bond",
                    "bonds",
                    "spot",
                    "rate",
                    "rates",
                    "yield",
                    "yields",
                    "curve",
                    "daily",
                ])
            )
                return [];
            return Curve
                .Where(c => years.Count == 0 || years.Contains(c.Years))
                .Select(c => c.Id)
                .ToArray();
        }

        return NationalYields(words, years, Has);
    }

    private static string[] NationalYields(
        HashSet<string> words,
        List<int> years,
        Func<string, bool> hasPhrase
    )
    {
        var bund = words.Contains("bund");
        if (
            !bund
            && years.Count == 0
            && !words.Overlaps(["yield", "yields", "bond", "bonds", "convergence"])
        )
            return null;

        var countries = National
            .Where(c => hasPhrase(c.Name) || (bund && c.Name == "germany"))
            .ToArray();
        if (countries.Length == 0 && !words.Contains("convergence"))
            return null;
        if (countries.Length > 1 || years.Count > 1 || (years.Count == 1 && years[0] != 10))
            return [];

        if (countries.Length == 1)
        {
            words.ExceptWith(countries[0].Name.Split(' '));
            if (countries[0].Name == "netherlands")
                words.Remove("the");
        }
        if (bund)
            words.ExceptWith(["bund", "german"]);
        if (
            !words.IsSubsetOf([
                "ecb",
                "eu",
                "national",
                "monthly",
                "government",
                "bond",
                "bonds",
                "yield",
                "yields",
                "convergence",
                "maastricht",
            ])
        )
            return [];
        return (countries.Length == 0 ? National : countries).Select(c => c.Id).ToArray();
    }
}
