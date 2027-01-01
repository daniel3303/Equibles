using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// The amounts a filing's own figures speak against, for a comparative of a year whose own report does not state it
/// (<see cref="HeldComparatives"/>): nothing else can judge those.
/// <para>
/// Revenue, where the gross profit, the operating income and the costs beside it add up to more than it can be: a dash
/// tagged as zero, an amount in thousands tagged in units or a segment's sales. Revenue as well where the filing states
/// a larger one under a tag readers rank lower, unless the year's nine months or those lines tell which is the top line.
/// And every amount of a column most of whose amounts are a hundred times off the filing's own period.
/// </para>
/// </summary>
internal sealed class FilingContradictions
{
    // As RevenueSlices: a figure below this share of another measure of the year is a part of it.
    private const decimal WholeShare = 0.75m;

    private const decimal AnotherScale = 100m;

    // Fewer lines can move that far together in a company's own history.
    private const int LinesThatShowAScale = 5;

    private static readonly Dictionary<(FactTaxonomy, string), int> RevenueRanks = RevenueTotalProof
        .RevenueConcepts.Select((concept, rank) => (concept, rank))
        .ToDictionary(entry => (entry.concept.Taxonomy, entry.concept.Tag), entry => entry.rank);

    private static readonly (FactTaxonomy, string)[] Interest = TagsOf("net-interest-income");
    private static readonly (FactTaxonomy, string)[] Noninterest = TagsOf("noninterest-income");
    private static readonly (FactTaxonomy, string)[] Cost = TagsOf("cost-of-revenue");
    private static readonly (FactTaxonomy, string)[] GrossProfit = TagsOf("gross-profit");
    private static readonly (FactTaxonomy, string)[] OperatingIncome = TagsOf("operating-income");
    private static readonly (FactTaxonomy, string)[] AllCosts = TagsOf("total-costs-and-expenses");
    private static readonly (FactTaxonomy, string)[] OperatingCosts = TagsOf("operating-expenses");

    private readonly ILookup<(string Accession, DateOnly Start, DateOnly End), FiledFigure> columns;
    private readonly ILookup<string, FiledFigure> ownPeriods;
    private readonly ILookup<(FactTaxonomy, string, string, DateOnly), decimal> nineMonths;
    private readonly Dictionary<(string, DateOnly, DateOnly), bool> misscaled = [];
    private readonly Dictionary<
        (string, DateOnly, DateOnly, string),
        HashSet<FiledFigure>
    > revenue = [];

    public FilingContradictions(IReadOnlyCollection<FiledFigure> figures)
    {
        columns = figures.ToLookup(figure => (figure.Accession, figure.Start, figure.End));
        ownPeriods = figures
            .Where(figure => figure.End <= figure.Filed && (IsYear(figure) || IsBalance(figure)))
            .GroupBy(figure => figure.Accession)
            .SelectMany(filing =>
            {
                var end = filing.MaxBy(figure => (IsYear(figure), figure.End)).End;
                return filing.Where(figure => figure.End == end);
            })
            .ToLookup(figure => figure.Accession);
        nineMonths = figures
            .Where(figure =>
                figure.Value > 0m
                && IsRevenue(figure)
                && Days(figure)
                    is > 2 * FiscalPeriodSpanDays.MaxQuarter
                        and < FiscalPeriodSpanDays.MinAnnual
            )
            .ToLookup(
                figure => (figure.Taxonomy, figure.Tag, figure.Unit, figure.Start),
                figure => figure.Value
            );
    }

    /// <summary>Whether the filing that states this full year or balance contradicts it.</summary>
    public bool Contains(FiledFigure figure) =>
        CurrencyUnits.IsCurrency(figure.Unit)
        && (
            IsYear(figure) && IsRevenue(figure) && Unproven(figure).Contains(figure)
            || (IsYear(figure) || IsBalance(figure)) && IsInAMisscaledColumn(figure)
        );

    private HashSet<FiledFigure> Unproven(FiledFigure figure)
    {
        var key = (figure.Accession, figure.Start, figure.End, figure.Unit);
        if (!revenue.TryGetValue(key, out var found))
            revenue[key] = found = UnprovenRevenue([
                .. columns[(figure.Accession, figure.Start, figure.End)]
                    .Where(other => other.Unit == figure.Unit),
            ]);
        return found;
    }

    private HashSet<FiledFigure> UnprovenRevenue(List<FiledFigure> column)
    {
        // A line stated at two amounts says nothing.
        decimal? One((FactTaxonomy, string)[] tags) =>
            column
                .Where(figure => tags.Contains((figure.Taxonomy, figure.Tag)))
                .Select(figure => figure.Value)
                .Distinct()
                .Take(2)
                .ToList()
                is [var value]
                ? value
                : null;

        // A bank's revenue is read from these two lines (BankTopLine).
        if (One(Interest) != null && One(Noninterest) != null)
            return [];

        var (gross, income) = (One(GrossProfit), One(OperatingIncome));
        decimal?[] sums = [gross + One(Cost), income + One(AllCosts), income + One(OperatingCosts)];
        // No revenue is below its gross profit, whatever the cost beside it.
        var least = sums.Append(gross).Max();
        var stated = column
            .Where(IsRevenue)
            .OrderBy(figure => RevenueRanks[(figure.Taxonomy, figure.Tag)])
            .ToList();
        var unproven = stated
            .Where(figure => least > 0m && figure.Value < WholeShare * least)
            .ToHashSet();
        stated.RemoveAll(unproven.Contains);
        // What is left agrees with the lines that add up to the whole.
        if (sums.Max() > 0m)
            return unproven;

        while (
            stated is [{ Value: >= 0m } top, .. var others]
            && others.Where(figure => top.Value < WholeShare * figure.Value).ToList()
                is { Count: > 0 } larger
            && !StatesNineMonths(top)
        )
        {
            if (top.Value > 0m && !larger.Exists(StatesNineMonths))
            {
                unproven.UnionWith(stated);
                break;
            }
            unproven.Add(top);
            stated.RemoveAt(0);
        }
        return unproven;
    }

    private bool StatesNineMonths(FiledFigure year) =>
        nineMonths[(year.Taxonomy, year.Tag, year.Unit, year.Start)]
            .Any(value => value <= year.Value);

    private bool IsInAMisscaledColumn(FiledFigure figure)
    {
        var key = (figure.Accession, figure.Start, figure.End);
        if (!misscaled.TryGetValue(key, out var found))
            misscaled[key] = found = IsMisscaled(figure);
        return found;
    }

    // Whether most amounts of the column are that much smaller, or that much larger, than the same lines of the period
    // the filing reports on.
    private bool IsMisscaled(FiledFigure figure)
    {
        var own = ownPeriods[figure.Accession]
            .Where(other =>
                IsAmount(other) && other.End != figure.End && IsBalance(other) == IsBalance(figure)
            )
            .ToLookup(other => (other.Taxonomy, other.Tag, other.Unit), other => other.Value);
        var pairs = columns[(figure.Accession, figure.Start, figure.End)]
            .Where(other =>
                IsAmount(other) && own.Contains((other.Taxonomy, other.Tag, other.Unit))
            )
            .Select(other =>
                (
                    Comparative: Math.Abs(other.Value),
                    Own: Math.Abs(own[(other.Taxonomy, other.Tag, other.Unit)].First())
                )
            )
            .ToList();
        return pairs.Count >= LinesThatShowAScale
            && (
                2 * pairs.Count(pair => pair.Own / AnotherScale >= pair.Comparative) > pairs.Count
                || 2 * pairs.Count(pair => pair.Comparative / AnotherScale >= pair.Own)
                    > pairs.Count
            );
    }

    private static bool IsAmount(FiledFigure figure) =>
        figure.Value != 0m && CurrencyUnits.IsCurrency(figure.Unit);

    private static bool IsRevenue(FiledFigure figure) =>
        RevenueRanks.ContainsKey((figure.Taxonomy, figure.Tag));

    private static bool IsBalance(FiledFigure figure) => figure.Start == figure.End;

    private static bool IsYear(FiledFigure figure) =>
        Days(figure) is >= FiscalPeriodSpanDays.MinAnnual and <= FiscalPeriodSpanDays.MaxAnnual;

    private static int Days(FiledFigure figure) => figure.End.DayNumber - figure.Start.DayNumber;

    private static (FactTaxonomy, string)[] TagsOf(string alias) =>
        FinancialConceptAliases.TryResolve(alias, out var concepts)
            ? [.. concepts.Select(concept => (concept.Taxonomy, concept.Tag))]
            : [];
}
