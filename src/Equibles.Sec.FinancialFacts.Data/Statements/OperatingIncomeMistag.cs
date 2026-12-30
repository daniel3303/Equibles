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

    /// <summary>
    /// Every standard <c>(Taxonomy, Tag)</c> pair checked by <see cref="OperatingIncomeMistag"/>
    /// across its four alias sets.
    /// </summary>
    public static IReadOnlyList<(FactTaxonomy Taxonomy, string Tag)> StandardConceptPairs { get; } =
        OperatingIncomePairs
            .Concat(ExpenseTotalPairs)
            .Concat(RevenuePairs)
            .Concat(TopLinePairs)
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

    /// <summary>
    /// Resolves the four concept id arrays from an in-memory standard-taxonomy snapshot. Returns
    /// <see langword="false"/> unless every pair across all four alias sets is present in the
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
        if (
            incomeIds.Length != OperatingIncomePairs.Length
            || totalIds.Length != ExpenseTotalPairs.Length
            || revenueIds.Length != RevenuePairs.Length
            || topLineIds.Length != TopLinePairs.Length
        )
        {
            conceptIds = default;
            return false;
        }

        conceptIds = new OperatingIncomeMistagConceptIds(
            incomeIds,
            totalIds,
            revenueIds,
            topLineIds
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

    private static (FactTaxonomy Taxonomy, string Tag)[] Pairs(IEnumerable<string> aliases) =>
        Refs(aliases).Select(r => (r.Taxonomy, r.Tag)).Distinct().ToArray();

    private static List<FinancialConceptAliases.ConceptRef> Refs(IEnumerable<string> aliases) =>
        aliases
            .SelectMany(alias =>
                FinancialConceptAliases.TryResolve(alias, out var resolved) ? resolved : []
            )
            .ToList();
}
