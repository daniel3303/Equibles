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

    /// <summary>The fourth quarter's total revenue the release states, or null where it states none or two.</summary>
    public static ReleaseFourthQuarterRevenue ReadRevenue(
        string releaseText,
        DateOnly releaseFiled
    ) =>
        ReleaseFourthQuarterRevenue.Single([
            .. Statements(releaseText, releaseFiled)
                .Where(statement => statement.Rows.Any(IsNetIncome))
                .SelectMany(statement => Revenues(statement.Rows, statement.End)),
        ]);

    private static bool IsNetIncome(Row row) =>
        !row.Is(PerSharePattern(), null)
        && !row.Is(ShareCountPattern(), null)
        && IncomePattern().IsMatch(row.Source.Label)
        && !row.IsNonGaap
        && row.Quarter is not null
        && row.Year is not null;

    // Each different revenue the statement states; a bank's is the sum of the two parts of its top line.
    private static IEnumerable<ReleaseFourthQuarterRevenue> Revenues(List<Row> rows, DateOnly end)
    {
        var stated = rows.Where(row =>
                row is { IsNonGaap: false, Quarter: not null, Year: not null }
                && !row.Is(PerSharePattern(), null)
            )
            .ToList();
        var totals = stated.Where(row => IsRevenue(row) && IsTotal(row)).ToList();
        if (totals.Count == 0)
            totals = stated.Where(IsRevenue).ToList();
        var revenues = totals
            .Select(row => new ReleaseFourthQuarterRevenue(
                end,
                row.Quarter.Value,
                row.Year.Value,
                row.Quarter.HalfUnit,
                row.Year.HalfUnit,
                row.Source.Line,
                Quote(row.Source, row.Heading)
            ))
            .ToList();
        var interest = stated
            .Where(row => NetInterestIncomePattern().IsMatch(Words(row.Source.Label)))
            .ToList();
        var noninterest = stated
            .Where(row => TotalNoninterestIncomePattern().IsMatch(Words(row.Source.Label)))
            .ToList();
        var sums =
            from first in interest
            from second in noninterest
            select new ReleaseFourthQuarterRevenue(
                end,
                first.Quarter.Value + second.Quarter.Value,
                first.Year.Value + second.Year.Value,
                first.Quarter.HalfUnit + second.Quarter.HalfUnit,
                first.Year.HalfUnit + second.Year.HalfUnit,
                first.Source.Line,
                Quote(first.Source, null)
            );
        return sums.Concat(revenues);
    }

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
