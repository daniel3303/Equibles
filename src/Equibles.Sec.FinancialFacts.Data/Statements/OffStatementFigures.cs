using System.Globalization;
using System.Text.RegularExpressions;
using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// Template lines of an income statement whose figure the filer gives only outside it, in a note or
/// another statement: a total over costs the statement states in parts (Broadcom FY2025 amortization,
/// 8,062M over 6,031M in cost of revenue and 2,031M in operating expenses), or a charge already inside
/// another line. Shown among the statement's own lines it counts the same cost twice.
/// <para>
/// A line leaves only on proof from the filer's own statement for the exact period: no row of it
/// states the concept or the amount, and the rows it does state add up to the income they lead to, so no
/// cost is missing. A statement that does not foot (read in part, an older layout, gains printed
/// with the costs' sign) proves nothing and keeps every line.
/// </para>
/// </summary>
public static partial class OffStatementFigures
{
    /// <summary>The figure a line shows for the period.</summary>
    public readonly record struct Figure(string Alias, string Unit, decimal Value);

    /// <summary>What a reader says of a line that is <see cref="StatementLine.IsOffStatement"/>.</summary>
    public const string Basis = "Outside the statement";

    public const string Note =
        "A figure outside the statement is one the filing gives in a note or another statement. "
        + "The income statement itself does not list it and adds up without it, so it is already "
        + "counted in the statement's own lines: do not add it to them.";

    // Costs above operating income. Totals, revenue and cost of revenue are no candidates: a subtotal the
    // filer leaves off its statement repeats no single line, and other figures are derived from them.
    private static readonly string[] OperatingAliases =
    [
        "research-and-development",
        "selling-and-marketing",
        "general-and-administrative",
        "selling-general-and-administrative",
        "amortization-of-intangibles",
        "restructuring",
    ];

    private static readonly string[] NonOperatingAliases =
    [
        "interest-expense",
        "interest-income",
        "other-nonoperating-income",
    ];

    // A period's length as its column states it ("12 Months Ended") rounds a 52-week year or a
    // 12-week quarter, by less than the distance to the next length a statement presents.
    private const int PeriodLengthSlackDays = 10;
    private const double DaysPerMonth = 365.25 / 12;

    public static bool IsCandidate(StatementLine line) =>
        OperatingAliases.Contains(line.Alias) || NonOperatingAliases.Contains(line.Alias);

    /// <summary>
    /// The statement's one column for the period, null when it has none or two. With
    /// <paramref name="orLonger"/>, a period with no column of its own (a fourth quarter) takes the
    /// shortest longer one ending the same day, the period it is cut from.
    /// </summary>
    public static int? ColumnFor(
        ReportedStatementPayload statement,
        DateOnly start,
        DateOnly end,
        bool orLonger = false
    )
    {
        var days = end.DayNumber - start.DayNumber + 1;
        var columns = (statement?.Columns ?? [])
            .Select((column, index) => (Index: index, column.PeriodEnd, Days: DaysOf(column)))
            .Where(column => column.PeriodEnd == end && column.Days != null)
            .ToList();
        var exact = columns
            .Where(column => Math.Abs(column.Days.Value - days) <= PeriodLengthSlackDays)
            .ToList();
        if (exact.Count > 0)
            return exact.Count == 1 ? exact[0].Index : null;
        if (!orLonger)
            return null;

        var longer = columns
            .Where(column => column.Days > days)
            .GroupBy(column => column.Days)
            .MinBy(group => group.Key)
            ?.ToList();
        return longer?.Count == 1 ? longer[0].Index : null;
    }

    /// <summary>Whether a period is the one the column states.</summary>
    public static bool IsPeriodOf(ReportedStatementColumn column, DateOnly start, DateOnly end) =>
        column.PeriodEnd == end
        && DaysOf(column) is { } days
        && Math.Abs(days - (end.DayNumber - start.DayNumber + 1)) <= PeriodLengthSlackDays;

    /// <summary>
    /// The aliases among <paramref name="figures"/>, all for the column's period, that the statement
    /// proves are given outside it.
    /// </summary>
    public static HashSet<string> Find(
        ReportedStatementPayload statement,
        int columnIndex,
        IReadOnlyList<StatementLine> lines,
        IEnumerable<Figure> figures
    )
    {
        var column = statement.Columns[columnIndex];
        if (column.Scale is not > 0 || string.IsNullOrEmpty(column.Currency))
            return [];

        var rows = statement
            .Rows.Where(row =>
                !row.IsAbstract
                && row.PresentationContext == null
                && columnIndex < row.Values.Count
                && row.Values[columnIndex] != null
            )
            .Select(row =>
                (
                    Concept: KeyOf(FilerStatementLines.ConceptOf(row)),
                    Value: row.Values[columnIndex].Value,
                    row.IsTotal
                )
            )
            .ToList();
        var footing = Foot(rows);
        var stated = rows.Select(row => row.Concept).OfType<(FactTaxonomy, string)>().ToHashSet();
        var covered = lines
            .SelectMany(line => line.Concepts)
            .Select(concept => (concept.Taxonomy, concept.Tag))
            .ToHashSet();
        // An amount the statement states under a concept no line covers (a filer's own tag for the
        // same charge) is that row's figure, so the line belongs among the statement's own.
        var uncovered = rows.Where(row =>
                row.Concept is not { } concept || !covered.Contains(concept)
            )
            .Select(row => Math.Abs(row.Value))
            .ToList();

        var found = new HashSet<string>();
        foreach (var figure in figures)
        {
            var isOperating = OperatingAliases.Contains(figure.Alias);
            if (!isOperating && !NonOperatingAliases.Contains(figure.Alias))
                continue;
            var residual = isOperating ? footing.Operating ?? footing.Pretax : footing.Pretax;
            if (
                residual == null
                || figure.Value == 0
                || !string.Equals(figure.Unit, column.Currency, StringComparison.OrdinalIgnoreCase)
            )
                continue;

            var line = lines.FirstOrDefault(candidate => candidate.Alias == figure.Alias);
            // A variant of the line the statement does state stays in its place: moving the line
            // would leave the stated row without one.
            if (
                line == null
                || line.Concepts.Any(concept => stated.Contains((concept.Taxonomy, concept.Tag)))
            )
                continue;

            var amount = Math.Abs(figure.Value) / column.Scale.Value;
            if (uncovered.Any(value => Math.Abs(value - amount) <= 0.5m))
                continue;
            // What the rows leave unexplained must be rounding, never part of this charge.
            if (amount > 2 * residual)
                found.Add(figure.Alias);
        }
        return found;
    }

    /// <summary>
    /// <paramref name="lines"/> with the lines of <paramref name="aliases"/> marked and moved after
    /// every other.
    /// </summary>
    public static IReadOnlyList<StatementLine> MoveOut(
        IReadOnlyList<StatementLine> lines,
        IReadOnlySet<string> aliases
    ) =>
        aliases.Count == 0
            ? lines
            :
            [
                .. lines.Where(line => !aliases.Contains(line.Alias)),
                .. lines
                    .Where(line => aliases.Contains(line.Alias))
                    .Select(line => new StatementLine(line.Alias, line.Label, line.Concepts)
                    {
                        IsOffStatement = true,
                    }),
            ];

    // What the rows down to operating income, and to pretax income, leave unexplained in presentation
    // units; null where they do not add up to it. Each total folds the rows it sums, or the first
    // less the others (gross profit), and the income must use up every row above it.
    private static (decimal? Operating, decimal? Pretax) Foot(
        List<((FactTaxonomy Taxonomy, string Tag)? Concept, decimal Value, bool IsTotal)> rows
    )
    {
        var operatingIncome = ConceptsOf("operating-income");
        var pretaxIncome = ConceptsOf("pretax-income");
        var incomeRow = rows.FindIndex(row =>
            row.Concept is { } income && pretaxIncome.Contains(income)
        );
        // Per-share rows below the income are printed finer than the money above it.
        var step = CalculationBlock.StepOf([
            .. rows.Take(incomeRow < 0 ? rows.Count : incomeRow + 1).Select(row => row.Value),
        ]);
        var open = new List<decimal>();
        decimal residual = 0;
        decimal? operating = null;
        foreach (var (concept, value, isTotal) in rows)
        {
            var isOperating = concept is { } key && operatingIncome.Contains(key);
            var isPretax = concept is { } other && pretaxIncome.Contains(other);
            var isIncome = isOperating || isPretax;
            var fold = FoldOf(open, value, step, isTotal, isIncome);
            if (fold is { } folded)
            {
                open.RemoveRange(open.Count - folded.Count, folded.Count);
                residual += folded.Residual;
            }
            open.Add(value);

            if (isIncome && fold == null)
                return (operating, null);
            if (isPretax)
                return (operating, residual);
            if (isOperating)
                operating = residual;
        }
        return (operating, null);
    }

    private static (int Count, decimal Residual)? FoldOf(
        List<decimal> open,
        decimal value,
        decimal step,
        bool isTotal,
        bool isIncome
    )
    {
        // Printed figures are rounded, so a sum can be off by half a step per figure.
        for (var count = open.Count; count >= 2; count--)
        {
            var first = open[^count];
            var others = open.TakeLast(count - 1).Sum();
            var residual = Math.Min(
                Math.Abs(first + others - value),
                Math.Abs(first - others - value)
            );
            if (residual <= step * (count + 1) / 2m)
                return (count, residual);
            if (isIncome)
                return null;
        }
        // A total over one row repeats it.
        var repeats = open.Count > 0 && open[^1] == value;
        return repeats && (isIncome ? open.Count == 1 : isTotal) ? (1, 0m) : null;
    }

    private static HashSet<(FactTaxonomy Taxonomy, string Tag)> ConceptsOf(string alias) =>
        FinancialConceptAliases.TryResolve(alias, out var concepts)
            ? concepts.Select(concept => (concept.Taxonomy, concept.Tag)).ToHashSet()
            : [];

    private static (FactTaxonomy Taxonomy, string Tag)? KeyOf(
        FinancialConceptAliases.ConceptRef concept
    ) => concept == null ? null : (concept.Taxonomy, concept.Tag);

    private static int? DaysOf(ReportedStatementColumn column)
    {
        var match = DurationPattern().Match(column.Duration ?? string.Empty);
        if (
            !match.Success
            || !int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var count)
        )
            return null;
        return match.Groups[2].Value.StartsWith("w", StringComparison.OrdinalIgnoreCase)
            ? count * 7
            : (int)Math.Round(count * DaysPerMonth);
    }

    [GeneratedRegex(@"(\d+)\s+(Month|Week)", RegexOptions.IgnoreCase)]
    private static partial Regex DurationPattern();
}
