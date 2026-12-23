using Equibles.Sec.FinancialFacts.Data.Enums;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The row an income statement itself presents as the company's revenue. A tag alone does not say it:
/// one filer's contract revenue is its top line and another's is one product of several. The layout
/// says it in three shapes: a revenue tag on a total line, a revenue tag on the line the ones above
/// add up to, or a revenue tag alone above the first cost. Any other layout says nothing, and nothing
/// below the statement's first result is its top line.
/// </summary>
public static class HeadlineRevenue
{
    // Words the name of a result carries: what follows the first one is another section (a business
    // held for sale, a parent's own accounts), whose revenue is not the company's.
    private static readonly string[] ResultWords =
    [
        "GrossProfit",
        "GrossMargin",
        "IncomeLoss",
        "ProfitLoss",
        "NetIncome",
        "NetLoss",
        "OperatingIncome",
        "OperatingLoss",
        "OperatingProfit",
        "IncomeFromOperations",
        "LossFromOperations",
        "BeforeIncomeTax",
        "BeforeTax",
        "EarningsPerShare",
    ];

    // Words the name of a cost or income concept carries. A line whose name carries none is taken for
    // revenue, so an unknown line beside the revenue tag makes the statement say nothing.
    private static readonly string[] CostOrIncomeWords =
    [
        "Cost",
        "Expense",
        "GrossProfit",
        "IncomeLoss",
        "ProfitLoss",
        "NetIncome",
        "Depreciation",
        "Amortization",
        "Salaries",
        "Labor",
        "Purchase",
        "Fuel",
        "Provision",
        "Benefits",
        "Taxes",
        "Impairment",
        "Research",
        "EarningsPerShare",
        "Inventor",
        "Materials",
    ];

    private static readonly HashSet<(FactTaxonomy Taxonomy, string Tag)> RevenueTags =
        FinancialConceptAliases.TryResolve(BankTopLine.RevenueAlias, out var concepts)
            ? concepts.Select(concept => (concept.Taxonomy, concept.Tag)).ToHashSet()
            : [];

    /// <summary>
    /// The headline row, or null when the layout does not establish one. Only rows on the statement's
    /// primary basis count; one qualified by a member (a product, a related party) is a part.
    /// </summary>
    public static ReportedStatementRow Find(ReportedStatementPayload statement)
    {
        var rows = (statement?.Rows ?? [])
            .Where(row =>
                !row.IsAbstract
                && row.PresentationContext == null
                && row.Values.Exists(value => value != null)
            )
            .ToList();
        var firstCost = rows.FindIndex(IsCostOrIncome);
        var top = firstCost < 0 ? rows : rows[..firstCost];
        var firstResult = rows.FindIndex(Math.Max(firstCost, 0), IsResult);
        var face = firstResult < 0 ? rows : rows[..firstResult];

        var step = CalculationBlock.StepOf([
            .. top.SelectMany(row => row.Values).Select(value => value ?? 0m),
        ]);
        var totals = face.Where(row => row.IsTotal)
            .Concat(top.Where((_, index) => AddsUp(top, index, step)))
            .ToHashSet();
        var headline =
            face.LastOrDefault(row => IsRevenue(row) && totals.Contains(row))
            ?? (top.Count == 1 && IsOnlyRevenue(rows, top[0]) ? top[0] : null);
        // Larger revenue under the filer's own tag, in any year and marked a total or not, is the top
        // line, and this row a part of it.
        return headline != null && face.Exists(row => IsOwnRevenue(row) && IsLarger(row, headline))
            ? null
            : headline;
    }

    private static bool IsRevenue(ReportedStatementRow row) =>
        FilerStatementLines.ConceptOf(row) is { } concept
        && RevenueTags.Contains((concept.Taxonomy, concept.Tag));

    // A statement can print its face a second time (a restatement's two bases): the same line again is
    // no second revenue.
    private static bool IsOnlyRevenue(List<ReportedStatementRow> rows, ReportedStatementRow row) =>
        IsRevenue(row)
        && rows.Where(IsRevenue)
            .All(other =>
                other.Taxonomy == row.Taxonomy
                && other.Concept == row.Concept
                && other.Values.SequenceEqual(row.Values)
            );

    private static bool IsOwnRevenue(ReportedStatementRow row) =>
        !IsRevenue(row) && (IsNamedRevenue(row) || (Names(row, "Sales") && !IsCostOrIncome(row)));

    // A line named as revenue is revenue whatever else its name carries (a research grant), unless
    // the name says the cost of it.
    private static bool IsNamedRevenue(ReportedStatementRow row) =>
        IsRevenue(row) || (Names(row, "Revenue") && !Names(row, "Cost"));

    private static bool IsCostOrIncome(ReportedStatementRow row) =>
        !IsNamedRevenue(row) && Array.Exists(CostOrIncomeWords, word => Names(row, word));

    // Other income and a share of an associate's income are lines of their own, often above the total,
    // not what the statement comes to.
    private static bool IsResult(ReportedStatementRow row) =>
        !IsNamedRevenue(row)
        && !Names(row, "EquityMethod")
        && !Names(row, "Other")
        && Array.Exists(ResultWords, word => Names(row, word));

    private static bool Names(ReportedStatementRow row, string word) =>
        row.Concept?.Contains(word, StringComparison.Ordinal) == true;

    // Whether two or more lines directly above the row add up to it in every column it states, a
    // stated zero included, but for printed rounding: half a step a figure. A blank cell proves
    // nothing, and no figure is read from it.
    private static bool AddsUp(List<ReportedStatementRow> rows, int index, decimal step)
    {
        var columns = Enumerable
            .Range(0, rows[index].Values.Count)
            .Where(column => rows[index].Values[column] != null)
            .ToList();
        if (columns.TrueForAll(column => rows[index].Values[column] == 0m))
            return false;
        for (var start = index - 2; start >= 0; start--)
        {
            var parts = rows[start..index];
            var tolerance = step * (parts.Count + 1) / 2m;
            if (
                columns.TrueForAll(column =>
                    Math.Abs(parts.Sum(row => At(row, column)) - At(rows[index], column))
                    <= tolerance
                )
            )
                return true;
        }
        return false;
    }

    private static decimal At(ReportedStatementRow row, int column) =>
        column < row.Values.Count ? row.Values[column] ?? 0m : 0m;

    private static bool IsLarger(ReportedStatementRow row, ReportedStatementRow than) =>
        Enumerable
            .Range(0, row.Values.Count)
            .Any(column => row.Values[column] is { } value && value > At(than, column));
}
