using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// An operating income a filing tagged with its own operating expense total is a mis-tag, not a
/// figure: VICI's FY2020 10-K tagged OperatingIncomeLoss with its total operating expenses for
/// FY2018 to FY2020 (140.023M, 52.299M, 321.018M), while its earlier 10-Ks stated 757.954M and
/// 842.499M. Such a fact is refused, so an earlier filing's figure for the period stands and a
/// period only the mis-tagging filing states has none. Refused when all of these hold, every one
/// inside the same filing, consolidated, for the fact's exact span and unit:
/// <list type="bullet">
/// <item>the figure is positive and equals an expense total the filing states (operating costs
/// and expenses, costs and expenses, or operating expenses); a negative one equal to a total is
/// the total's mis-tag, since an expense total is never negative (Palatin FY2020);</item>
/// <item>wherever else the filing states that same total beside its operating income, the two
/// agree: a mis-tag is how a line was tagged, so it holds in every column, while an operating
/// income that once equals a total is a coincidence (Andeavor Logistics' recast Q4 2017: 179M
/// beside 179M of operating costs, in a 10-K whose other quarters differ);</item>
/// <item>the filing states revenue;</item>
/// <item>no revenue or gross profit the filing states, less any expense total it states, gives the
/// figure: Hallador FY2022 tagged its operating income of 30.43M as OperatingExpenses too, and its
/// costs and expenses of 331.561M against revenue of 361.991M prove the income right.</item>
/// </list>
/// <para>
/// An IFRS operating income that the filing itself shows to be a result before depreciation and
/// amortization is refused the same way: Rogers' 40-Fs tag their adjusted EBITDA
/// ProfitLossFromOperatingActivities (FY2024: 9,617M, which is revenue of 20,604M less operating
/// costs of 10,987M, with 4,616M of depreciation and amortization stated below it). Refused when
/// all of these hold, again inside the same filing, consolidated, for one span and unit at a time:
/// </para>
/// <list type="bullet">
/// <item>the figure is positive, and is the revenue less the operating costs the filing states, in
/// every column that states them: agreement in one column only is a coincidence. The costs are one
/// line, or the lines of a statement by nature of expense, net of other income (PharmaNutra FY2025:
/// 131.687M and 2.281M less 99.756M in five lines is the 34.212M it tags, before 3.900M of
/// depreciation);</item>
/// <item>the filing states a depreciation and amortization charge for the fact's span;</item>
/// <item>in a column of the filing, the figure less the charge, less every cost the filing states
/// below it (<see cref="BelowFigureCostTags"/>) and plus every gain
/// (<see cref="BelowFigureGainTags"/>), is its profit before tax. One column proves the tag for the
/// others, as above: Rogers' FY2025 also holds a 69M gain under its own tag, which no stored line
/// states, beside a FY2024 that reconciles to the unit;</item>
/// <item>in no column does the figure reach the profit before tax without the charge. That is an
/// operating profit whose costs already hold the depreciation, the usual IFRS case.</item>
/// </list>
/// Every reader takes this one verdict from the fact repository's consolidated reads, never its own
/// test.
/// </summary>
public static class OperatingIncomeMistag
{
    public const string OperatingIncomeAlias = "operating-income";

    /// <summary>The expense totals a mis-tag copies, as the aliases name them.</summary>
    public static readonly IReadOnlyList<string> ExpenseTotalAliases =
    [
        "operating-costs-and-expenses",
        "total-costs-and-expenses",
        "operating-expenses",
    ];

    /// <summary>The top lines an expense total is taken from to prove an operating income.</summary>
    public static readonly IReadOnlyList<string> TopLineAliases = ["revenue", "gross-profit"];

    public const string RevenueAlias = "revenue";

    /// <summary>The one IFRS line the before-depreciation verdict can refuse.</summary>
    public const string IfrsOperatingIncomeTag = "ProfitLossFromOperatingActivities";

    /// <summary>The cost totals a result before depreciation is revenue less one of.</summary>
    public static readonly IReadOnlyList<string> OperatingCostTags =
    [
        "CostOfSales",
        "OperatingExpense",
        "ExpenseByNature",
    ];

    /// <summary>
    /// The line a statement by nature of expense is recognised by. Its operating costs are then
    /// every line of <see cref="NatureCostTags"/> net of <see cref="NatureIncomeTags"/>. None of
    /// them is depreciation, so a figure they reconcile is before it.
    /// </summary>
    public static readonly IReadOnlyList<string> NatureAnchorTags = ["EmployeeBenefitsExpense"];

    /// <summary>The operating costs such a statement states, signed as filed.</summary>
    public static readonly IReadOnlyList<string> NatureCostTags =
    [
        "RawMaterialsAndConsumablesUsed",
        "ChangesInInventoriesOfFinishedGoodsAndWorkInProgress",
        "ServicesExpense",
        "EmployeeBenefitsExpense",
        "OtherExpenseByNature",
    ];

    /// <summary>The operating income beside revenue in such a statement.</summary>
    public static readonly IReadOnlyList<string> NatureIncomeTags = ["OtherIncome"];

    /// <summary>The costs a filing may state between the figure and its profit before tax.</summary>
    public static readonly IReadOnlyList<string> BelowFigureCostTags =
    [
        "FinanceCosts",
        "ExpenseOfRestructuringActivities",
    ];

    /// <summary>The gains, net of losses, a filing may state there.</summary>
    public static readonly IReadOnlyList<string> BelowFigureGainTags =
    [
        "FinanceIncome",
        "OtherOperatingIncomeExpense",
        "GainsOnDisposalsOfPropertyPlantAndEquipment",
    ];

    private static readonly string[] ChargeTags =
    [
        "DepreciationAndAmortisationExpense",
        "AdjustmentsForDepreciationAndAmortisationExpense",
    ];

    private static readonly string[] PretaxTags = ["ProfitLossBeforeTax"];

    // Each stated figure is rounded to the filing's unit, so a sum of them misses by a few units:
    // half a thousandth of the figure is five units on Rogers' 9,820M.
    private const decimal Rounding = 0.0005m;

    // Below a hundredth of the figure, a charge is too close to that rounding to prove anything.
    private const decimal LeastCharge = 0.01m;

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] OperatingIncomePairs = Pairs([
        OperatingIncomeAlias,
    ]);

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] ExpenseTotalPairs = Pairs(
        ExpenseTotalAliases
    );

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] RevenuePairs = Pairs([
        RevenueAlias,
    ]);

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] TopLinePairs = Pairs(
        TopLineAliases
    );

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] IfrsIncomePairs = IfrsPairs([
        IfrsOperatingIncomeTag,
    ]);

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] OperatingCostPairs = IfrsPairs(
        OperatingCostTags.Concat(NatureAnchorTags)
    );

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] NatureAnchorPairs = IfrsPairs(
        NatureAnchorTags
    );

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] NaturePairs = IfrsPairs(
        NatureCostTags.Concat(NatureIncomeTags)
    );

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] NatureIncomePairs = IfrsPairs(
        NatureIncomeTags
    );

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] ChargePairs = IfrsPairs(
        ChargeTags
    );

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] PretaxPairs = IfrsPairs(
        PretaxTags
    );

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] BelowFigurePairs = IfrsPairs(
        BelowFigureCostTags.Concat(BelowFigureGainTags)
    );

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] BelowFigureGainPairs = IfrsPairs(
        BelowFigureGainTags
    );

    /// <summary>
    /// Every standard <c>(Taxonomy, Tag)</c> pair checked by <see cref="OperatingIncomeMistag"/>,
    /// both verdicts' sets together.
    /// </summary>
    public static IReadOnlyList<(FactTaxonomy Taxonomy, string Tag)> StandardConceptPairs { get; } =
        OperatingIncomePairs
            .Concat(ExpenseTotalPairs)
            .Concat(RevenuePairs)
            .Concat(TopLinePairs)
            .Concat(IfrsIncomePairs)
            .Concat(OperatingCostPairs)
            .Concat(NaturePairs)
            .Concat(ChargePairs)
            .Concat(PretaxPairs)
            .Concat(BelowFigurePairs)
            .Distinct()
            .ToArray();

    private static readonly bool AllStandardAliases = StandardConceptPairs.All(pair =>
        pair.Taxonomy != FactTaxonomy.Custom
    );

    /// <summary>
    /// The ids of the mis-tagged operating-income facts among <paramref name="consolidated"/>.
    /// <paramref name="all"/> is every stored fact the reader may see (the same filing's other
    /// lines are read from it, correlated on the filing only), and <paramref name="concepts"/> the
    /// concept table the aliases resolve against. One query, so a consolidated read can drop the
    /// ids in SQL.
    /// </summary>
    public static IQueryable<Guid> Ids(
        IQueryable<FinancialFact> consolidated,
        IQueryable<FinancialFact> all,
        IQueryable<FinancialConcept> concepts
    )
    {
        return ExpenseTotalIds(consolidated, all, concepts)
            .Concat(
                BeforeDepreciationIds(
                    consolidated,
                    // As in the expense-total fallback: a first probe of `all` by opaque concept
                    // subqueries can scan the whole table.
                    consolidated,
                    all,
                    IfrsConceptIds(concepts, [IfrsOperatingIncomeTag]),
                    ConceptIds(concepts, [RevenueAlias]),
                    IfrsConceptIds(concepts, OperatingCostTags.Concat(NatureAnchorTags)),
                    IfrsConceptIds(concepts, NatureAnchorTags),
                    IfrsConceptIds(concepts, NatureCostTags.Concat(NatureIncomeTags)),
                    IfrsConceptIds(concepts, NatureIncomeTags),
                    IfrsConceptIds(concepts, ChargeTags),
                    IfrsConceptIds(concepts, PretaxTags),
                    IfrsConceptIds(concepts, BelowFigureCostTags.Concat(BelowFigureGainTags)),
                    IfrsConceptIds(concepts, BelowFigureGainTags)
                )
            );
    }

    private static IQueryable<Guid> ExpenseTotalIds(
        IQueryable<FinancialFact> consolidated,
        IQueryable<FinancialFact> all,
        IQueryable<FinancialConcept> concepts
    )
    {
        var incomeIds = ConceptIds(concepts, [OperatingIncomeAlias]);
        var totalIds = ConceptIds(concepts, ExpenseTotalAliases);
        var revenueIds = ConceptIds(concepts, [RevenueAlias]);
        var topLineIds = ConceptIds(concepts, TopLineAliases);
        // Nested lambdas only: Npgsql cannot translate a C# helper inside the tree. Every check
        // after the first sits inside it, so Postgres runs them only for an operating income equal
        // to a total of its own filing, a handful of rows: as sibling conditions the planner led
        // with the reconciliation, joining each operating income to every revenue fact (AAPL: 30 ms
        // a read, against under 7 ms nested for every filer measured).
        // The cold subquery fallback reads the expense total from consolidated (scoped to the
        // read's own issuers): with opaque concept subqueries, reading from all let Postgres hash
        // the whole fact table with a sequential scan.
        return consolidated
            .Where(c => c.Value > 0 && incomeIds.Contains(c.FinancialConceptId))
            .Where(c =>
                consolidated.Any(t =>
                    t.EquityIssuerId == c.EquityIssuerId
                    && t.AccessionNumber == c.AccessionNumber
                    && t.PeriodStart == c.PeriodStart
                    && t.PeriodEnd == c.PeriodEnd
                    && t.Unit == c.Unit
                    && t.DimensionsKey == ""
                    && totalIds.Contains(t.FinancialConceptId)
                    && t.Value == c.Value
                    // Every column of the filing that states both agrees.
                    && !all.Any(o =>
                        o.EquityIssuerId == c.EquityIssuerId
                        && o.AccessionNumber == c.AccessionNumber
                        && o.DimensionsKey == ""
                        && incomeIds.Contains(o.FinancialConceptId)
                        && all.Any(other =>
                            other.EquityIssuerId == o.EquityIssuerId
                            && other.AccessionNumber == o.AccessionNumber
                            && other.PeriodStart == o.PeriodStart
                            && other.PeriodEnd == o.PeriodEnd
                            && other.Unit == o.Unit
                            && other.DimensionsKey == ""
                            && other.FinancialConceptId == t.FinancialConceptId
                            && other.Value != o.Value
                        )
                    )
                    // The filing states revenue.
                    && all.Any(r =>
                        r.EquityIssuerId == c.EquityIssuerId
                        && r.AccessionNumber == c.AccessionNumber
                        && r.PeriodStart == c.PeriodStart
                        && r.PeriodEnd == c.PeriodEnd
                        && r.Unit == c.Unit
                        && r.DimensionsKey == ""
                        && revenueIds.Contains(r.FinancialConceptId)
                    )
                    // No top line less any of its totals gives the figure.
                    && !all.Any(top =>
                        top.EquityIssuerId == c.EquityIssuerId
                        && top.AccessionNumber == c.AccessionNumber
                        && top.PeriodStart == c.PeriodStart
                        && top.PeriodEnd == c.PeriodEnd
                        && top.Unit == c.Unit
                        && top.DimensionsKey == ""
                        && topLineIds.Contains(top.FinancialConceptId)
                        && all.Any(total =>
                            total.EquityIssuerId == c.EquityIssuerId
                            && total.AccessionNumber == c.AccessionNumber
                            && total.PeriodStart == c.PeriodStart
                            && total.PeriodEnd == c.PeriodEnd
                            && total.Unit == c.Unit
                            && total.DimensionsKey == ""
                            && totalIds.Contains(total.FinancialConceptId)
                            && top.Value - Math.Abs(total.Value) == c.Value
                        )
                    )
                )
            )
            .Select(c => c.Id);
    }

    /// <summary>
    /// Pre-resolved counterpart of
    /// <see cref="Ids(IQueryable{FinancialFact}, IQueryable{FinancialFact}, IQueryable{FinancialConcept})"/>
    /// for callers with a warm standard-concept snapshot. Binding concrete <c>uuid[]</c> arrays
    /// lets the expense-total probe read <paramref name="all"/> on the issuer-concept-period index
    /// without repeating <paramref name="consolidated"/>'s issuer array filter, which otherwise
    /// leads Postgres into a quadratic <c>Nested Loop Semi Join</c> / <c>Materialize</c> on batch
    /// reads.
    /// </summary>
    public static IQueryable<Guid> Ids(
        IQueryable<FinancialFact> consolidated,
        IQueryable<FinancialFact> all,
        OperatingIncomeMistagConceptIds conceptIds
    )
    {
        return ExpenseTotalIds(consolidated, all, conceptIds)
            .Concat(
                BeforeDepreciationIds(
                    consolidated,
                    all,
                    all,
                    conceptIds.IfrsIncomeIds ?? [],
                    conceptIds.RevenueIds ?? [],
                    conceptIds.OperatingCostIds ?? [],
                    conceptIds.NatureAnchorIds ?? [],
                    conceptIds.NatureIds ?? [],
                    conceptIds.NatureIncomeIds ?? [],
                    conceptIds.ChargeIds ?? [],
                    conceptIds.PretaxIds ?? [],
                    conceptIds.BelowFigureIds ?? [],
                    conceptIds.BelowFigureGainIds ?? []
                )
            );
    }

    private static IQueryable<Guid> ExpenseTotalIds(
        IQueryable<FinancialFact> consolidated,
        IQueryable<FinancialFact> all,
        OperatingIncomeMistagConceptIds conceptIds
    )
    {
        var incomeIds = conceptIds.IncomeIds ?? [];
        var totalIds = conceptIds.TotalIds ?? [];
        var revenueIds = conceptIds.RevenueIds ?? [];
        var topLineIds = conceptIds.TopLineIds ?? [];
        // Probes read `all` correlated on `c.EquityIssuerId` with concrete `= ANY(@...Ids)`
        // parameters so every probe uses IX_FinancialFact_IssuerConceptPeriod directly.
        return consolidated
            .Where(c => c.Value > 0 && incomeIds.Contains(c.FinancialConceptId))
            .Where(c =>
                all.Any(t =>
                    t.EquityIssuerId == c.EquityIssuerId
                    && t.AccessionNumber == c.AccessionNumber
                    && t.PeriodStart == c.PeriodStart
                    && t.PeriodEnd == c.PeriodEnd
                    && t.Unit == c.Unit
                    && t.DimensionsKey == ""
                    && totalIds.Contains(t.FinancialConceptId)
                    && t.Value == c.Value
                    // Every column of the filing that states both agrees.
                    && !all.Any(o =>
                        o.EquityIssuerId == c.EquityIssuerId
                        && o.AccessionNumber == c.AccessionNumber
                        && o.DimensionsKey == ""
                        && incomeIds.Contains(o.FinancialConceptId)
                        && all.Any(other =>
                            other.EquityIssuerId == o.EquityIssuerId
                            && other.AccessionNumber == o.AccessionNumber
                            && other.PeriodStart == o.PeriodStart
                            && other.PeriodEnd == o.PeriodEnd
                            && other.Unit == o.Unit
                            && other.DimensionsKey == ""
                            && other.FinancialConceptId == t.FinancialConceptId
                            && other.Value != o.Value
                        )
                    )
                    // The filing states revenue.
                    && all.Any(r =>
                        r.EquityIssuerId == c.EquityIssuerId
                        && r.AccessionNumber == c.AccessionNumber
                        && r.PeriodStart == c.PeriodStart
                        && r.PeriodEnd == c.PeriodEnd
                        && r.Unit == c.Unit
                        && r.DimensionsKey == ""
                        && revenueIds.Contains(r.FinancialConceptId)
                    )
                    // No top line less any of its totals gives the figure.
                    && !all.Any(top =>
                        top.EquityIssuerId == c.EquityIssuerId
                        && top.AccessionNumber == c.AccessionNumber
                        && top.PeriodStart == c.PeriodStart
                        && top.PeriodEnd == c.PeriodEnd
                        && top.Unit == c.Unit
                        && top.DimensionsKey == ""
                        && topLineIds.Contains(top.FinancialConceptId)
                        && all.Any(total =>
                            total.EquityIssuerId == c.EquityIssuerId
                            && total.AccessionNumber == c.AccessionNumber
                            && total.PeriodStart == c.PeriodStart
                            && total.PeriodEnd == c.PeriodEnd
                            && total.Unit == c.Unit
                            && total.DimensionsKey == ""
                            && totalIds.Contains(total.FinancialConceptId)
                            && top.Value - Math.Abs(total.Value) == c.Value
                        )
                    )
                )
            )
            .Select(c => c.Id);
    }

    // The before-depreciation verdict, one body for both paths: the ids are uuid[] parameters on the
    // warm one and concept subqueries on the fallback. Every check sits inside the first, the
    // revenue less costs, which few operating incomes pass, as in the expense-total verdict.
    private static IQueryable<Guid> BeforeDepreciationIds(
        IQueryable<FinancialFact> consolidated,
        IQueryable<FinancialFact> firstProbe,
        IQueryable<FinancialFact> all,
        IEnumerable<Guid> incomeIds,
        IEnumerable<Guid> revenueIds,
        IEnumerable<Guid> costIds,
        IEnumerable<Guid> natureAnchorIds,
        IEnumerable<Guid> natureIds,
        IEnumerable<Guid> natureIncomeIds,
        IEnumerable<Guid> chargeIds,
        IEnumerable<Guid> pretaxIds,
        IEnumerable<Guid> belowIds,
        IEnumerable<Guid> belowGainIds
    )
    {
        // Each cost line with the operating costs it stands for.
        var costs = CostsOf(
            firstProbe.Where(k => k.DimensionsKey == "" && costIds.Contains(k.FinancialConceptId))
        );
        // Matched on one cost line's own concept: naming the set again made Postgres expect next to
        // no rows, and read every filer's for the date (9 ms a column on prod).
        var otherCosts = CostsOf(all.Where(k => k.DimensionsKey == ""));
        // What each column's figure holds beyond its profit before tax once every other line the
        // filing states between them is counted: the charge for a result before depreciation, and
        // nothing for one after it.
        var columns = all.Where(o =>
                o.DimensionsKey == "" && incomeIds.Contains(o.FinancialConceptId)
            )
            .SelectMany(
                o =>
                    all.Where(p =>
                        p.EquityIssuerId == o.EquityIssuerId
                        && p.AccessionNumber == o.AccessionNumber
                        && p.PeriodStart == o.PeriodStart
                        && p.PeriodEnd == o.PeriodEnd
                        && p.Unit == o.Unit
                        && p.DimensionsKey == ""
                        && pretaxIds.Contains(p.FinancialConceptId)
                    ),
                (o, p) =>
                    new
                    {
                        Income = o,
                        Unexplained = o.Value
                            - p.Value
                            + all.Where(l =>
                                    l.EquityIssuerId == o.EquityIssuerId
                                    && l.AccessionNumber == o.AccessionNumber
                                    && l.PeriodStart == o.PeriodStart
                                    && l.PeriodEnd == o.PeriodEnd
                                    && l.Unit == o.Unit
                                    && l.DimensionsKey == ""
                                    && belowIds.Contains(l.FinancialConceptId)
                                )
                                .Sum(l =>
                                    belowGainIds.Contains(l.FinancialConceptId)
                                        ? l.Value
                                        : -Math.Abs(l.Value)
                                ),
                    }
            );
        return consolidated
            .Where(c => c.Value > 0 && incomeIds.Contains(c.FinancialConceptId))
            .Where(c =>
                costs.Any(cost =>
                    cost.Line.EquityIssuerId == c.EquityIssuerId
                    && cost.Line.AccessionNumber == c.AccessionNumber
                    && cost.Line.PeriodStart == c.PeriodStart
                    && cost.Line.PeriodEnd == c.PeriodEnd
                    && cost.Line.Unit == c.Unit
                    && all.Any(r =>
                        r.EquityIssuerId == c.EquityIssuerId
                        && r.AccessionNumber == c.AccessionNumber
                        && r.PeriodStart == c.PeriodStart
                        && r.PeriodEnd == c.PeriodEnd
                        && r.Unit == c.Unit
                        && r.DimensionsKey == ""
                        && revenueIds.Contains(r.FinancialConceptId)
                        && Math.Abs(r.Value - cost.Amount - c.Value) <= c.Value * Rounding
                        // In one column the charge alone parts the figure from the profit before
                        // tax (1), and in none does the figure reach it without the charge (2).
                        // Correlated on the revenue, so it runs only after the difference holds:
                        // on the figure, Postgres ran it for every operating income.
                        && columns
                            .Where(x =>
                                x.Income.EquityIssuerId == r.EquityIssuerId
                                && x.Income.AccessionNumber == r.AccessionNumber
                                && x.Income.Unit == r.Unit
                            )
                            .Max(x =>
                                (int?)(
                                    Math.Abs(x.Unexplained) <= Math.Abs(x.Income.Value) * Rounding
                                        ? 2
                                    : all.Any(charge =>
                                        charge.EquityIssuerId == x.Income.EquityIssuerId
                                        && charge.AccessionNumber == x.Income.AccessionNumber
                                        && charge.PeriodStart == x.Income.PeriodStart
                                        && charge.PeriodEnd == x.Income.PeriodEnd
                                        && charge.Unit == x.Income.Unit
                                        && charge.DimensionsKey == ""
                                        && chargeIds.Contains(charge.FinancialConceptId)
                                        && Math.Abs(charge.Value)
                                            > Math.Abs(x.Income.Value) * LeastCharge
                                        && Math.Abs(x.Unexplained - Math.Abs(charge.Value))
                                            <= Math.Abs(x.Income.Value) * Rounding
                                    )
                                        ? 1
                                    : 0
                                )
                            ) == 1
                        // Every column of the filing that states the three lines agrees.
                        && !all.Any(o =>
                            o.EquityIssuerId == c.EquityIssuerId
                            && o.AccessionNumber == c.AccessionNumber
                            && o.DimensionsKey == ""
                            && o.FinancialConceptId == c.FinancialConceptId
                            && otherCosts.Any(otherCost =>
                                otherCost.Line.EquityIssuerId == o.EquityIssuerId
                                && otherCost.Line.AccessionNumber == o.AccessionNumber
                                && otherCost.Line.PeriodStart == o.PeriodStart
                                && otherCost.Line.PeriodEnd == o.PeriodEnd
                                && otherCost.Line.Unit == o.Unit
                                && otherCost.Line.FinancialConceptId == cost.Line.FinancialConceptId
                                && all.Any(otherRevenue =>
                                    otherRevenue.EquityIssuerId == o.EquityIssuerId
                                    && otherRevenue.AccessionNumber == o.AccessionNumber
                                    && otherRevenue.PeriodStart == o.PeriodStart
                                    && otherRevenue.PeriodEnd == o.PeriodEnd
                                    && otherRevenue.Unit == o.Unit
                                    && otherRevenue.DimensionsKey == ""
                                    && otherRevenue.FinancialConceptId == r.FinancialConceptId
                                    && Math.Abs(otherRevenue.Value - otherCost.Amount - o.Value)
                                        > Math.Abs(o.Value) * Rounding
                                )
                            )
                        )
                    )
                    // The filing states the charge for this span.
                    && all.Any(charge =>
                        charge.EquityIssuerId == c.EquityIssuerId
                        && charge.AccessionNumber == c.AccessionNumber
                        && charge.PeriodStart == c.PeriodStart
                        && charge.PeriodEnd == c.PeriodEnd
                        && charge.Unit == c.Unit
                        && charge.DimensionsKey == ""
                        && chargeIds.Contains(charge.FinancialConceptId)
                        && Math.Abs(charge.Value) > c.Value * LeastCharge
                    )
                )
            )
            .Select(c => c.Id);

        IQueryable<OperatingCostLine> CostsOf(IQueryable<FinancialFact> source) =>
            source.Select(k => new OperatingCostLine
            {
                Line = k,
                Amount = natureAnchorIds.Contains(k.FinancialConceptId)
                    ? all.Where(l =>
                            l.EquityIssuerId == k.EquityIssuerId
                            && l.AccessionNumber == k.AccessionNumber
                            && l.PeriodStart == k.PeriodStart
                            && l.PeriodEnd == k.PeriodEnd
                            && l.Unit == k.Unit
                            && l.DimensionsKey == ""
                            && natureIds.Contains(l.FinancialConceptId)
                        )
                        .Sum(l =>
                            natureIncomeIds.Contains(l.FinancialConceptId) ? -l.Value : l.Value
                        )
                    : Math.Abs(k.Value),
            });
    }

    private sealed class OperatingCostLine
    {
        public FinancialFact Line { get; init; }

        public decimal Amount { get; init; }
    }

    /// <summary>
    /// Resolves the concept id arrays from an in-memory standard-taxonomy snapshot. Returns
    /// <see langword="false"/> unless every pair across all the sets is present in the
    /// snapshot, so callers fall back to SQL concept subqueries on a partially populated database
    /// where missing tags could be committed later without invalidating the snapshot.
    /// </summary>
    public static bool TryResolveConceptIds<TEntry>(
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), TEntry> snapshot,
        Func<TEntry, Guid> idSelector,
        out OperatingIncomeMistagConceptIds conceptIds
    )
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(idSelector);
        if (!AllStandardAliases)
        {
            conceptIds = default;
            return false;
        }

        var incomeIds = ResolvePairs(OperatingIncomePairs, snapshot, idSelector);
        var totalIds = ResolvePairs(ExpenseTotalPairs, snapshot, idSelector);
        var revenueIds = ResolvePairs(RevenuePairs, snapshot, idSelector);
        var topLineIds = ResolvePairs(TopLinePairs, snapshot, idSelector);
        var ifrsIncomeIds = ResolvePairs(IfrsIncomePairs, snapshot, idSelector);
        var operatingCostIds = ResolvePairs(OperatingCostPairs, snapshot, idSelector);
        var natureAnchorIds = ResolvePairs(NatureAnchorPairs, snapshot, idSelector);
        var natureIds = ResolvePairs(NaturePairs, snapshot, idSelector);
        var natureIncomeIds = ResolvePairs(NatureIncomePairs, snapshot, idSelector);
        var chargeIds = ResolvePairs(ChargePairs, snapshot, idSelector);
        var pretaxIds = ResolvePairs(PretaxPairs, snapshot, idSelector);
        var belowFigureIds = ResolvePairs(BelowFigurePairs, snapshot, idSelector);
        var belowFigureGainIds = ResolvePairs(BelowFigureGainPairs, snapshot, idSelector);
        if (
            incomeIds.Length != OperatingIncomePairs.Length
            || totalIds.Length != ExpenseTotalPairs.Length
            || revenueIds.Length != RevenuePairs.Length
            || topLineIds.Length != TopLinePairs.Length
            || ifrsIncomeIds.Length != IfrsIncomePairs.Length
            || operatingCostIds.Length != OperatingCostPairs.Length
            || natureAnchorIds.Length != NatureAnchorPairs.Length
            || natureIds.Length != NaturePairs.Length
            || natureIncomeIds.Length != NatureIncomePairs.Length
            || chargeIds.Length != ChargePairs.Length
            || pretaxIds.Length != PretaxPairs.Length
            || belowFigureIds.Length != BelowFigurePairs.Length
            || belowFigureGainIds.Length != BelowFigureGainPairs.Length
        )
        {
            conceptIds = default;
            return false;
        }

        conceptIds = new OperatingIncomeMistagConceptIds(
            incomeIds,
            totalIds,
            revenueIds,
            topLineIds,
            ifrsIncomeIds,
            operatingCostIds,
            natureAnchorIds,
            natureIds,
            natureIncomeIds,
            chargeIds,
            pretaxIds,
            belowFigureIds,
            belowFigureGainIds
        );
        return true;
    }

    /// <summary>
    /// The operating-income concepts as one id query: a read asks the verdict only of a fact whose
    /// concept is one of these, so a batch that reads no operating income never builds its set.
    /// </summary>
    public static IQueryable<Guid> IncomeConceptIds(IQueryable<FinancialConcept> concepts) =>
        ConceptIds(concepts, [OperatingIncomeAlias]);

    /// <summary>
    /// Whether the verdict can refuse a fact of this concept: the pairs <see cref="IncomeConceptIds"/> reads, so a read
    /// of other lines need not ask it.
    /// </summary>
    public static bool CanRefuse(FactTaxonomy taxonomy, string tag) =>
        Refs([OperatingIncomeAlias]).Any(r => r.Taxonomy == taxonomy && r.Tag == tag);

    // The aliases' concepts as one id query. The aliases name only US GAAP and IFRS concepts, each
    // taxonomy its own branch of a UNION ALL: an OR across taxonomies is what the consolidated
    // read's translation test forbids.
    private static IQueryable<Guid> ConceptIds(
        IQueryable<FinancialConcept> concepts,
        IEnumerable<string> aliases
    )
    {
        var refs = Refs(aliases);
        var usGaap = refs.Where(r => r.Taxonomy == FactTaxonomy.UsGaap).Select(r => r.Tag).ToList();
        var ifrs = refs.Where(r => r.Taxonomy == FactTaxonomy.IfrsFull).Select(r => r.Tag).ToList();
        var usGaapIds = concepts
            .Where(c => c.Taxonomy == FactTaxonomy.UsGaap && usGaap.Contains(c.Tag))
            .Select(c => c.Id);
        if (ifrs.Count == 0)
            return usGaapIds;
        return usGaapIds.Concat(
            concepts
                .Where(c => c.Taxonomy == FactTaxonomy.IfrsFull && ifrs.Contains(c.Tag))
                .Select(c => c.Id)
        );
    }

    private static IQueryable<Guid> IfrsConceptIds(
        IQueryable<FinancialConcept> concepts,
        IEnumerable<string> tags
    )
    {
        var list = tags.ToList();
        return concepts
            .Where(c => c.Taxonomy == FactTaxonomy.IfrsFull && list.Contains(c.Tag))
            .Select(c => c.Id);
    }

    private static Guid[] ResolvePairs<TEntry>(
        (FactTaxonomy Taxonomy, string Tag)[] pairs,
        IReadOnlyDictionary<(FactTaxonomy Taxonomy, string Tag), TEntry> snapshot,
        Func<TEntry, Guid> idSelector
    )
    {
        var ids = new List<Guid>(pairs.Length);
        foreach (var pair in pairs)
        {
            if (snapshot.TryGetValue(pair, out var entry))
            {
                var id = idSelector(entry);
                if (!ids.Contains(id))
                    ids.Add(id);
            }
        }
        return [.. ids];
    }

    private static (FactTaxonomy Taxonomy, string Tag)[] IfrsPairs(IEnumerable<string> tags) =>
        tags.Select(tag => (FactTaxonomy.IfrsFull, tag)).ToArray();

    private static (FactTaxonomy Taxonomy, string Tag)[] Pairs(IEnumerable<string> aliases) =>
        Refs(aliases).Select(r => (r.Taxonomy, r.Tag)).Distinct().ToArray();

    private static List<FinancialConceptAliases.ConceptRef> Refs(IEnumerable<string> aliases) =>
        aliases
            .SelectMany(alias =>
                FinancialConceptAliases.TryResolve(alias, out var resolved) ? resolved : []
            )
            .ToList();
}
