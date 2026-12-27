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
        // The expense total is read from the consolidated read's own issuers: read from every
        // stored fact, Postgres could hash it from a scan of the whole table.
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

    private static List<FinancialConceptAliases.ConceptRef> Refs(IEnumerable<string> aliases) =>
        aliases
            .SelectMany(alias =>
                FinancialConceptAliases.TryResolve(alias, out var resolved) ? resolved : []
            )
            .ToList();
}
