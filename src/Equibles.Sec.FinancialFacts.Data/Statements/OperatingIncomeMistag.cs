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
/// all of these hold, again inside the same filing, consolidated, for the fact's exact span and
/// unit, where two sums agree only within the precision their figures declare:
/// </para>
/// <list type="bullet">
/// <item>the figure is positive, and is the revenue less the operating costs the filing states.
/// The costs are one line, or the lines of a statement by nature of expense, net of other income
/// (PharmaNutra FY2025: 131.687M and 2.281M less 99.756M in five lines is the 34.212M it tags,
/// before 3.900M of depreciation);</item>
/// <item>no other column of the filing states those lines and a different figure, as above;</item>
/// <item>the filing states a depreciation and amortization charge;</item>
/// <item>the charge is shown to stand apart from those costs, by the column's facts or by its
/// filed income statement. Another column never stands in for this one.</item>
/// </list>
/// <para>
/// The facts show it when the figure less the charge, less <see cref="BelowFigureCostTags"/> and
/// plus <see cref="BelowFigureGainTags"/>, is the profit before tax. A concept does not say where
/// its line stands, though, so a gain the figure already holds can pass for the charge. The facts
/// prove nothing when the lines of uncertain place, <see cref="UnplacedTags"/> and those gains,
/// together reach the size of the charge: only then could some of them explain the gap without it.
/// </para>
/// <para>
/// The income statement shows it by its rows (<see cref="PresentedCharge"/>). Rogers' FY2025 needs
/// this: its facts miss by a 69M gain under its own tag, which the statement prints.
/// </para>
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

    /// <summary>
    /// The lines the sum above leaves out that a filing may yet state between the figure and its
    /// profit before tax.
    /// </summary>
    public static readonly IReadOnlyList<string> UnplacedTags =
    [
        "FinanceIncomeCost",
        "InterestExpense",
        "OtherFinanceIncomeCost",
        "OtherGainsLosses",
        "OtherExpenseByFunction",
        "GainsLossesOnDisposalsOfPropertyPlantAndEquipment",
        "GainsLossesOnDisposalsOfNoncurrentAssets",
        "ImpairmentLossRecognisedInProfitOrLoss",
        "ImpairmentLossReversalOfImpairmentLossRecognisedInProfitOrLoss",
        "ShareOfProfitLossOfAssociatesAccountedForUsingEquityMethod",
        "ShareOfProfitLossOfAssociatesAndJointVenturesAccountedForUsingEquityMethod",
    ];

    /// <summary>The depreciation and amortization charge.</summary>
    public static readonly IReadOnlyList<string> ChargeTags =
    [
        "DepreciationAndAmortisationExpense",
        "AdjustmentsForDepreciationAndAmortisationExpense",
    ];

    /// <summary>The result both proofs reach.</summary>
    public static readonly IReadOnlyList<string> PretaxTags = ["ProfitLossBeforeTax"];

    private static readonly string[] BridgeTags =
    [
        .. PretaxTags,
        .. BelowFigureCostTags,
        .. BelowFigureGainTags,
        .. UnplacedTags,
    ];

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

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] BridgePairs = IfrsPairs(
        BridgeTags
    );

    private static readonly (FactTaxonomy Taxonomy, string Tag)[] BelowFigureCostPairs = IfrsPairs(
        BelowFigureCostTags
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
            .Concat(BridgePairs)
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
        IQueryable<FinancialConcept> concepts,
        IQueryable<PresentedCharge> presentedCharges = null,
        bool beforeDepreciation = true
    )
    {
        var expenseTotals = ExpenseTotalIds(consolidated, all, concepts);
        if (!beforeDepreciation)
            return expenseTotals;
        return expenseTotals.Concat(
            BeforeDepreciationIds(
                consolidated,
                // As in the expense-total fallback: a first probe of `all` by opaque concept
                // subqueries can scan the whole table.
                consolidated,
                all,
                presentedCharges,
                IfrsConceptIds(concepts, [IfrsOperatingIncomeTag]),
                ConceptIds(concepts, [RevenueAlias]),
                IfrsConceptIds(concepts, OperatingCostTags.Concat(NatureAnchorTags)),
                IfrsConceptIds(concepts, NatureAnchorTags),
                IfrsConceptIds(concepts, NatureCostTags.Concat(NatureIncomeTags)),
                IfrsConceptIds(concepts, NatureIncomeTags),
                IfrsConceptIds(concepts, ChargeTags),
                IfrsConceptIds(concepts, BridgeTags),
                IfrsConceptIds(concepts, PretaxTags),
                IfrsConceptIds(concepts, BelowFigureCostTags),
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
        OperatingIncomeMistagConceptIds conceptIds,
        IQueryable<PresentedCharge> presentedCharges = null,
        bool beforeDepreciation = true
    )
    {
        var expenseTotals = ExpenseTotalIds(consolidated, all, conceptIds);
        if (!beforeDepreciation)
            return expenseTotals;
        return expenseTotals.Concat(
            BeforeDepreciationIds(
                consolidated,
                all,
                all,
                presentedCharges,
                conceptIds.IfrsIncomeIds ?? [],
                conceptIds.RevenueIds ?? [],
                conceptIds.OperatingCostIds ?? [],
                conceptIds.NatureAnchorIds ?? [],
                conceptIds.NatureIds ?? [],
                conceptIds.NatureIncomeIds ?? [],
                conceptIds.ChargeIds ?? [],
                conceptIds.BridgeIds ?? [],
                conceptIds.PretaxIds ?? [],
                conceptIds.BelowFigureCostIds ?? [],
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
        IQueryable<PresentedCharge> presentedCharges,
        IEnumerable<Guid> incomeIds,
        IEnumerable<Guid> revenueIds,
        IEnumerable<Guid> costIds,
        IEnumerable<Guid> natureAnchorIds,
        IEnumerable<Guid> natureIds,
        IEnumerable<Guid> natureIncomeIds,
        IEnumerable<Guid> chargeIds,
        IEnumerable<Guid> bridgeIds,
        IEnumerable<Guid> pretaxIds,
        IEnumerable<Guid> belowCostIds,
        IEnumerable<Guid> belowGainIds
    )
    {
        var facts = Stated(all);
        var costs = CostsOf(
            firstProbe.Where(k => k.DimensionsKey == "" && costIds.Contains(k.FinancialConceptId))
        );
        // Matched on one cost line's own concept: naming the set again made Postgres expect next to
        // no rows, and read every filer's for the date (9 ms a column on prod).
        var otherCosts = CostsOf(all.Where(k => k.DimensionsKey == ""));
        var presented =
            presentedCharges
            ?? all.Where(f => false)
                .Select(f => new PresentedCharge
                {
                    StatementId = f.Id,
                    EquityIssuerId = f.EquityIssuerId,
                    AccessionNumber = f.AccessionNumber,
                    PeriodStart = f.PeriodStart,
                    PeriodEnd = f.PeriodEnd,
                    Currency = f.Unit,
                    Revenue = f.Value,
                    Costs = f.Value,
                    Charge = f.Value,
                });
        return Stated(consolidated)
            .Where(c => c.Fact.Value > 0 && incomeIds.Contains(c.Fact.FinancialConceptId))
            .Where(c =>
                costs.Any(cost =>
                    cost.Line.EquityIssuerId == c.Fact.EquityIssuerId
                    && cost.Line.AccessionNumber == c.Fact.AccessionNumber
                    && cost.Line.PeriodStart == c.Fact.PeriodStart
                    && cost.Line.PeriodEnd == c.Fact.PeriodEnd
                    && cost.Line.Unit == c.Fact.Unit
                    && facts.Any(r =>
                        r.Fact.EquityIssuerId == c.Fact.EquityIssuerId
                        && r.Fact.AccessionNumber == c.Fact.AccessionNumber
                        && r.Fact.PeriodStart == c.Fact.PeriodStart
                        && r.Fact.PeriodEnd == c.Fact.PeriodEnd
                        && r.Fact.Unit == c.Fact.Unit
                        && r.Fact.DimensionsKey == ""
                        && revenueIds.Contains(r.Fact.FinancialConceptId)
                        && Math.Abs(r.Fact.Value - cost.Amount - c.Fact.Value)
                            <= r.HalfUnit + cost.HalfUnit + c.HalfUnit
                        // No column of the filing states the three lines and disagrees.
                        && !facts.Any(o =>
                            o.Fact.EquityIssuerId == c.Fact.EquityIssuerId
                            && o.Fact.AccessionNumber == c.Fact.AccessionNumber
                            && o.Fact.DimensionsKey == ""
                            && o.Fact.FinancialConceptId == c.Fact.FinancialConceptId
                            && otherCosts.Any(otherCost =>
                                otherCost.Line.EquityIssuerId == o.Fact.EquityIssuerId
                                && otherCost.Line.AccessionNumber == o.Fact.AccessionNumber
                                && otherCost.Line.PeriodStart == o.Fact.PeriodStart
                                && otherCost.Line.PeriodEnd == o.Fact.PeriodEnd
                                && otherCost.Line.Unit == o.Fact.Unit
                                && otherCost.Line.FinancialConceptId == cost.Line.FinancialConceptId
                                && facts.Any(otherRevenue =>
                                    otherRevenue.Fact.EquityIssuerId == o.Fact.EquityIssuerId
                                    && otherRevenue.Fact.AccessionNumber == o.Fact.AccessionNumber
                                    && otherRevenue.Fact.PeriodStart == o.Fact.PeriodStart
                                    && otherRevenue.Fact.PeriodEnd == o.Fact.PeriodEnd
                                    && otherRevenue.Fact.Unit == o.Fact.Unit
                                    && otherRevenue.Fact.DimensionsKey == ""
                                    && otherRevenue.Fact.FinancialConceptId
                                        == r.Fact.FinancialConceptId
                                    && Math.Abs(
                                        otherRevenue.Fact.Value - otherCost.Amount - o.Fact.Value
                                    )
                                        > otherRevenue.HalfUnit + otherCost.HalfUnit + o.HalfUnit
                                )
                            )
                        )
                        && facts.Any(charge =>
                            charge.Fact.EquityIssuerId == c.Fact.EquityIssuerId
                            && charge.Fact.AccessionNumber == c.Fact.AccessionNumber
                            && charge.Fact.PeriodStart == c.Fact.PeriodStart
                            && charge.Fact.PeriodEnd == c.Fact.PeriodEnd
                            && charge.Fact.Unit == c.Fact.Unit
                            && charge.Fact.DimensionsKey == ""
                            && chargeIds.Contains(charge.Fact.FinancialConceptId)
                            // A CASE: Postgres reads the statement only where the facts fall short.
                            && (
                                facts
                                    .Where(l =>
                                        l.Fact.EquityIssuerId == charge.Fact.EquityIssuerId
                                        && l.Fact.AccessionNumber == charge.Fact.AccessionNumber
                                        && l.Fact.PeriodStart == charge.Fact.PeriodStart
                                        && l.Fact.PeriodEnd == charge.Fact.PeriodEnd
                                        && l.Fact.Unit == charge.Fact.Unit
                                        && l.Fact.DimensionsKey == ""
                                        && bridgeIds.Contains(l.Fact.FinancialConceptId)
                                    )
                                    .Select(l => new
                                    {
                                        l.Fact.EquityIssuerId,
                                        IsPretax = pretaxIds.Contains(l.Fact.FinancialConceptId)
                                            ? 1
                                            : 0,
                                        // What the line takes from the figure on the way down.
                                        Deducted = pretaxIds.Contains(l.Fact.FinancialConceptId)
                                            ? l.Fact.Value
                                        : belowCostIds.Contains(l.Fact.FinancialConceptId)
                                            ? Math.Abs(l.Fact.Value)
                                        : belowGainIds.Contains(l.Fact.FinancialConceptId)
                                            ? -l.Fact.Value
                                        : 0m,
                                        HalfUnit = pretaxIds.Contains(l.Fact.FinancialConceptId)
                                            ? l.HalfUnit
                                        : belowCostIds.Contains(l.Fact.FinancialConceptId)
                                            ? l.HalfUnit
                                        : belowGainIds.Contains(l.Fact.FinancialConceptId)
                                            ? l.HalfUnit
                                        : 0m,
                                        Unplaced = pretaxIds.Contains(l.Fact.FinancialConceptId)
                                            ? 0m
                                        : belowCostIds.Contains(l.Fact.FinancialConceptId) ? 0m
                                        : Math.Abs(l.Fact.Value) + l.WidestHalfUnit,
                                    })
                                    .GroupBy(l => l.EquityIssuerId)
                                    .Any(g =>
                                        g.Sum(l => l.IsPretax) == 1
                                        && Math.Abs(
                                            c.Fact.Value
                                                - Math.Abs(charge.Fact.Value)
                                                - g.Sum(l => l.Deducted)
                                        )
                                            <= c.HalfUnit + charge.HalfUnit + g.Sum(l => l.HalfUnit)
                                        // Wide enough to hold the charge, the rounding would let
                                        // the figure reach the result with it and without it.
                                        && Math.Abs(charge.Fact.Value)
                                            > 2
                                                * (
                                                    c.HalfUnit
                                                    + charge.HalfUnit
                                                    + g.Sum(l => l.HalfUnit)
                                                )
                                        && Math.Abs(charge.Fact.Value) - charge.WidestHalfUnit
                                            > g.Sum(l => l.Unplaced)
                                    )
                                    ? 1
                                : presented.Any(p =>
                                    p.EquityIssuerId == charge.Fact.EquityIssuerId
                                    && p.AccessionNumber == charge.Fact.AccessionNumber
                                    && p.PeriodStart == charge.Fact.PeriodStart
                                    && p.PeriodEnd == charge.Fact.PeriodEnd
                                    && p.Currency == charge.Fact.Unit
                                    && p.Revenue == r.Fact.Value
                                    && p.Costs == cost.Line.Value
                                    && p.Charge == charge.Fact.Value
                                )
                                    ? 1
                                : 0
                            ) == 1
                        )
                    )
                )
            )
            .Select(c => c.Fact.Id);

        // Each cost line with the operating costs it stands for.
        IQueryable<OperatingCostLine> CostsOf(IQueryable<FinancialFact> source) =>
            Stated(source)
                .Select(k => new OperatingCostLine
                {
                    Line = k.Fact,
                    Amount = natureAnchorIds.Contains(k.Fact.FinancialConceptId)
                        ? facts
                            .Where(l =>
                                l.Fact.EquityIssuerId == k.Fact.EquityIssuerId
                                && l.Fact.AccessionNumber == k.Fact.AccessionNumber
                                && l.Fact.PeriodStart == k.Fact.PeriodStart
                                && l.Fact.PeriodEnd == k.Fact.PeriodEnd
                                && l.Fact.Unit == k.Fact.Unit
                                && l.Fact.DimensionsKey == ""
                                && natureIds.Contains(l.Fact.FinancialConceptId)
                            )
                            .Sum(l =>
                                natureIncomeIds.Contains(l.Fact.FinancialConceptId)
                                    ? -l.Fact.Value
                                    : l.Fact.Value
                            )
                        : Math.Abs(k.Fact.Value),
                    HalfUnit = natureAnchorIds.Contains(k.Fact.FinancialConceptId)
                        ? facts
                            .Where(l =>
                                l.Fact.EquityIssuerId == k.Fact.EquityIssuerId
                                && l.Fact.AccessionNumber == k.Fact.AccessionNumber
                                && l.Fact.PeriodStart == k.Fact.PeriodStart
                                && l.Fact.PeriodEnd == k.Fact.PeriodEnd
                                && l.Fact.Unit == k.Fact.Unit
                                && l.Fact.DimensionsKey == ""
                                && natureIds.Contains(l.Fact.FinancialConceptId)
                            )
                            .Sum(l => l.HalfUnit)
                        : k.HalfUnit,
                });
    }

    /// <summary>
    /// Each fact with half the last place it is stated to, as <see cref="CostSign.HalfUnit"/> reads
    /// its decimals. Where they are unknown, that method infers a unit from the trailing zeros,
    /// which is a guess: here it only widens what may explain a figure away
    /// (<see cref="StatedFact.WidestHalfUnit"/>), and never lets two sums agree.
    /// </summary>
    private static IQueryable<StatedFact> Stated(IQueryable<FinancialFact> facts) =>
        facts.Select(f => new StatedFact
        {
            Fact = f,
            HalfUnit =
                f.Decimals == null ? 0m
                : f.Decimals.Value >= 28 ? 0m
                : f.Decimals.Value < -27 ? 0m
                : 0.5m * (decimal)Math.Pow(10.0, -(double)f.Decimals.Value),
            WidestHalfUnit =
                f.Decimals == null
                    ? (
                        f.Value % 1_000_000m == 0m ? 500_000m
                        : f.Value % 100_000m == 0m ? 50_000m
                        : f.Value % 10_000m == 0m ? 5_000m
                        : f.Value % 1_000m == 0m ? 500m
                        : f.Value % 100m == 0m ? 50m
                        : f.Value % 10m == 0m ? 5m
                        : 0.5m
                    )
                : f.Decimals.Value >= 28 ? 0m
                : f.Decimals.Value < -27 ? 0m
                : 0.5m * (decimal)Math.Pow(10.0, -(double)f.Decimals.Value),
        });

    private sealed class StatedFact
    {
        public FinancialFact Fact { get; init; }

        public decimal HalfUnit { get; init; }

        public decimal WidestHalfUnit { get; init; }
    }

    private sealed class OperatingCostLine
    {
        public FinancialFact Line { get; init; }

        public decimal Amount { get; init; }

        public decimal HalfUnit { get; init; }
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
        var bridgeIds = ResolvePairs(BridgePairs, snapshot, idSelector);
        var pretaxIds = ResolvePairs(PretaxPairs, snapshot, idSelector);
        var belowFigureCostIds = ResolvePairs(BelowFigureCostPairs, snapshot, idSelector);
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
            || bridgeIds.Length != BridgePairs.Length
            || pretaxIds.Length != PretaxPairs.Length
            || belowFigureCostIds.Length != BelowFigureCostPairs.Length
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
            bridgeIds,
            pretaxIds,
            belowFigureCostIds,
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

    /// <summary>
    /// Whether the before-depreciation verdict can refuse a fact of this concept. A read whose lines
    /// it cannot concern leaves it out (<c>beforeDepreciation</c>) and keeps the other.
    /// </summary>
    public static bool CanRefuseBeforeDepreciation(FactTaxonomy taxonomy, string tag) =>
        taxonomy == FactTaxonomy.IfrsFull && tag == IfrsOperatingIncomeTag;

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
