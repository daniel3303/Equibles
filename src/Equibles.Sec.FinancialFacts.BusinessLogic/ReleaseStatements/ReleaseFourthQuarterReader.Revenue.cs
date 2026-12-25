using System.Text.RegularExpressions;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.ReleaseStatements;

/// <summary>
/// The revenue path. A row is chosen by its label alone, never by a filed figure: a tag that covers a part
/// of revenue would find its own part in the release and prove itself.
/// </summary>
public static partial class ReleaseFourthQuarterReader
{
    // The words a line of total revenue is made of. One with any other word is a part of it, or another measure.
    private static readonly HashSet<string> RevenueWords = new(StringComparer.Ordinal)
    {
        "total",
        "net",
        "operating",
        "consolidated",
        "company",
        "reported",
        "gaap",
        "revenue",
        "revenues",
        "sales",
        "and",
        "other",
        "income",
        "of",
        "interest",
        "expense",
    };

    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]")]
    private static partial Regex AsidePattern();

    [GeneratedRegex("[a-z]+")]
    private static partial Regex WordsPattern();

    [GeneratedRegex(@"^(total )?net interest income( before provision.*)?$")]
    private static partial Regex NetInterestIncomePattern();

    [GeneratedRegex(@"^total (non ?interest|other|other operating) (income|revenues?)$")]
    private static partial Regex TotalNoninterestIncomePattern();

    // What a bracket may hold without naming another measure: a footnote's mark, or the word for a loss.
    [GeneratedRegex(
        @"^(((foot)?notes? )?(\d{1,2}|[a-z]{1,2}|[ivx]{1,4}|\W+)([,&\s]+(\d{1,2}|[a-z]{1,2}|[ivx]{1,4}|\W+))*|loss(es)?|deficit|expenses?)?$"
    )]
    private static partial Regex HarmlessAsidePattern();

    // A heading that makes "Net sales" the sales of a part, at other exchange rates, or of a company's own measure.
    [GeneratedRegex(
        @"\bsegments?\b|constant[\s\-\u2010-\u2015]+currenc|\bdiscontinued\b|\bcore\s+(earnings|income|results)\b",
        RegexOptions.IgnoreCase
    )]
    private static partial Regex OtherBasisPattern();

    [GeneratedRegex(@"\b(costs?|expenses?|charges)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CostPattern();

    // The currencies a statement most often names over its columns, by the units each sign can stand for.
    private static readonly (string[] Units, Regex Named)[] Currencies =
    [
        (
            ["USD"],
            new(
                @"\b(u\.?\s?s\.?|united states)\s+dollars?\b|\bu\.?\s?s\.?\s?\$|\busd\b",
                RegexOptions.IgnoreCase
            )
        ),
        (
            ["CAD"],
            new(@"\bcanadian\s+(dollars?\b|\$)|\bc\$|\bcdn\b|\bcad\b", RegexOptions.IgnoreCase)
        ),
        (["EUR"], new(@"€|\beuros?\b", RegexOptions.IgnoreCase)),
        (["GBP"], new(@"£|\bpounds sterling\b", RegexOptions.IgnoreCase)),
        (["JPY", "CNY"], new("¥")),
        (["JPY"], new(@"\byen\b", RegexOptions.IgnoreCase)),
        (["CNY"], new(@"\b(rmb|renminbi)\b", RegexOptions.IgnoreCase)),
        (["CHF"], new(@"\b(chf|swiss francs?)\b", RegexOptions.IgnoreCase)),
    ];

    /// <summary>
    /// The fourth quarter's total revenue the release states, or null where it states none or two, or where any
    /// statement leaves open whether its row is the whole: a wrong reading would let a wrong quarter through.
    /// </summary>
    /// <param name="currency">
    /// The unit the company files in. A statement that names another one is a subsidiary's or a translation.
    /// </param>
    public static ReleaseFourthQuarterRevenue ReadRevenue(
        string releaseText,
        DateOnly releaseFiled,
        string currency = null
    )
    {
        var readings = new List<ReleaseFourthQuarterRevenue>();
        foreach (
            var statement in Statements(releaseText, releaseFiled)
                .Where(statement => statement.Rows.Any(IsNetIncome))
                // A table titled as a segment's stands beside the company's own statement and says nothing about it.
                .Where(statement => !statement.Titles.Any(OtherBasisPattern().IsMatch))
        )
        {
            var revenues = Revenues(statement);
            if (revenues == null || revenues.Count > 0 && IsInAnotherCurrency(statement, currency))
                return null;
            readings.AddRange(revenues);
        }
        return ReleaseFourthQuarterRevenue.Single(readings);
    }

    private static bool IsNetIncome(Row row) =>
        !row.Is(PerSharePattern(), null)
        && !row.Is(ShareCountPattern(), null)
        && IncomePattern().IsMatch(row.Source.Label)
        && !row.IsNonGaap
        && row.Quarter is not null
        && row.Year is not null;

    // Each different revenue the statement states, a bank's as the sum of the two parts of its top line; null where
    // one of them may be a part of the whole or another measure.
    private static List<ReleaseFourthQuarterRevenue> Revenues(Statement statement)
    {
        var stated = statement
            .Rows.Where(row =>
                row is { IsNonGaap: false, Quarter: not null, Year: not null }
                && (row.Quarter.Value != 0m || row.Year.Value != 0m)
                && !row.Is(PerSharePattern(), null)
            )
            .ToList();
        var named = stated.Where(IsRevenue).ToList();
        var chosen = named.Where(IsTotal).ToList();
        if (chosen.Count == 0)
            chosen = named;
        var interest = stated
            .Where(row => NetInterestIncomePattern().IsMatch(Words(row.Source.Label)))
            .ToList();
        var noninterest = stated
            .Where(row => TotalNoninterestIncomePattern().IsMatch(Words(row.Source.Label)))
            .ToList();
        List<Row> parts =
            interest.Count > 0 && noninterest.Count > 0 ? [.. interest, .. noninterest] : [];
        if (
            chosen.Exists(row => IsInterestOnly(row) || !IsPlain(row))
            || parts.Exists(row => !IsPlain(row))
        )
            return null;

        var sums =
            from first in interest
            from second in noninterest
            select new ReleaseFourthQuarterRevenue(
                statement.End,
                first.Quarter.Value + second.Quarter.Value,
                first.Year.Value + second.Year.Value,
                first.Quarter.HalfUnit + second.Quarter.HalfUnit,
                first.Year.HalfUnit + second.Year.HalfUnit,
                first.Source.Line,
                Quote(first.Source, null)
            );
        List<ReleaseFourthQuarterRevenue> readings =
        [
            .. sums,
            .. chosen.Select(row => new ReleaseFourthQuarterRevenue(
                statement.End,
                row.Quarter.Value,
                row.Year.Value,
                row.Quarter.HalfUnit,
                row.Year.HalfUnit,
                row.Source.Line,
                Quote(row.Source, row.Heading)
            )),
        ];
        return stated.Exists(row =>
            (IsRevenue(row) || IsBareTotal(row))
            && readings.Exists(reading => IsLarger(row, reading))
        )
            ? null
            : readings;

        bool IsPlain(Row row) =>
            AsidePattern()
                .Matches(row.Source.Label.ToLowerInvariant())
                .All(aside => HarmlessAsidePattern().IsMatch(aside.Value[1..^1].Trim()))
            && !statement
                .Headers.Concat(row.Source.Headings ?? [])
                .Any(OtherBasisPattern().IsMatch);
    }

    private static bool IsInterestOnly(Row row)
    {
        var words = Words(row.Source.Label);
        return words.Contains("interest") && !words.Contains("net of interest expense");
    }

    // A total no word names is one of revenue as far as the reader can tell, unless its heading names costs.
    private static bool IsBareTotal(Row row) =>
        Words(row.Source.Label) == "total" && !CostPattern().IsMatch(row.Heading ?? string.Empty);

    private static bool IsLarger(Row row, ReleaseFourthQuarterRevenue reading) =>
        row.Quarter.Value - reading.Quarter > row.Quarter.HalfUnit + reading.QuarterRounding
        || row.Year.Value - reading.Year > row.Year.HalfUnit + reading.YearRounding;

    // One that names two currencies may state its row in either.
    private static bool IsInAnotherCurrency(Statement statement, string currency) =>
        currency != null
        && Currencies.Any(one =>
            !one.Units.Contains(currency)
            && statement.Titles.Concat(statement.Headers).Any(one.Named.IsMatch)
        );

    // "Total" alone names what its heading does.
    private static bool IsRevenue(Row row)
    {
        var words = Words(row.Source.Label);
        if (words == "total")
            words = $"total {Words(row.Heading ?? string.Empty)}";
        var named = words.Split(' ');
        // "% of revenues" is a ratio to it.
        return named.All(RevenueWords.Contains)
            && named[0] is not ("other" or "of")
            && !words.StartsWith("total other", StringComparison.Ordinal)
            && named.Any(word => word is "revenue" or "revenues" or "sales");
    }

    private static bool IsTotal(Row row) =>
        Words(row.Source.Label).StartsWith("total", StringComparison.Ordinal);

    private static string Words(string label) =>
        string.Join(
            ' ',
            WordsPattern()
                .Matches(AsidePattern().Replace(label, " ").ToLowerInvariant())
                .Select(word => word.Value)
        );
}
