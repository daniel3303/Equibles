using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The standard IFRS lines a company states a balance in by type when it states no total, such as current bonds and
/// current bank loans for short-term debt (Wolters Kluwer, 31 December 2025: 500M of bonds and 221M of other
/// borrowings, 721M). <see cref="AnchoredStandIn.Parts"/> sums them; see <see cref="Sums"/> for when a sum stands.
/// </summary>
/// <param name="IfrsTags">The IFRS lines that each state one type of the balance.</param>
/// <param name="Nested">Pairs of lines where the second is a kind of the first, so the two never both count.</param>
/// <param name="CeilingIfrsTag">The IFRS total the sum can never exceed, or null.</param>
public sealed record ReportedParts(
    IReadOnlyList<string> IfrsTags,
    IReadOnlyList<(string Whole, string Part)> Nested,
    string CeilingIfrsTag
)
{
    /// <summary>
    /// One sum per balance date and unit, from the newest report that gives one. A report's lines are a complete
    /// breakdown only when it states at least two of them (a zero line shows the company weighed that type), at least
    /// one states a balance, none is negative, no line is a kind of another it also states, it anchors none of its own
    /// lines to a part or to the alias's IFRS lines (<paramref name="anchoredDocuments"/>: a company line of the same
    /// balance the sum would miss), and the sum fits within the ceiling the report states. <paramref name="tagById"/>
    /// names the IFRS line of each fact in <paramref name="facts"/>; a fact of no part and no ceiling is ignored, and
    /// each sum carries <paramref name="conceptId"/>.
    /// </summary>
    public List<FinancialFact> Sums(
        IReadOnlyCollection<FinancialFact> facts,
        IReadOnlyDictionary<Guid, string> tagById,
        IReadOnlySet<Guid> anchoredDocuments,
        Guid conceptId
    )
    {
        string TagOf(FinancialFact fact) => tagById.GetValueOrDefault(fact.FinancialConceptId);
        var ceilings = facts
            .Where(f => CeilingIfrsTag != null && TagOf(f) == CeilingIfrsTag && IsConsolidated(f))
            .ToLookup(Key, f => f.Value);
        return facts
            .Where(f =>
                f.DocumentId is { } documentId
                && !anchoredDocuments.Contains(documentId)
                && IsConsolidated(f)
                && IfrsTags.Contains(TagOf(f))
            )
            .GroupBy(Key)
            .Select(balance =>
                Sum(balance.ToList(), tagById, ceilings[balance.Key].ToList(), conceptId)
            )
            .OfType<FinancialFact>()
            .GroupBy(f => (f.EquityIssuerId, f.PeriodEnd, f.Unit))
            .Select(g =>
                g.OrderByDescending(f => f.FiledDate)
                    .ThenByDescending(f => f.AccessionNumber, StringComparer.Ordinal)
                    .First()
            )
            .ToList();
    }

    private FinancialFact Sum(
        List<FinancialFact> facts,
        IReadOnlyDictionary<Guid, string> tagById,
        List<decimal> ceilings,
        Guid conceptId
    )
    {
        var byTag = facts.GroupBy(f => tagById[f.FinancialConceptId]).ToList();
        // A line stated twice with different figures in one report leaves the balance unknown.
        if (byTag.Any(g => g.Select(f => f.Value).Distinct().Count() > 1))
            return null;
        var values = byTag.ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);
        if (
            values.Count < 2
            || values.Values.All(v => v == 0m)
            || values.Values.Any(v => v < 0m)
            || Nested.Any(pair => values.ContainsKey(pair.Whole) && values.ContainsKey(pair.Part))
        )
            return null;
        var total = values.Values.Sum();
        if (ceilings.Any(ceiling => total > ceiling))
            return null;

        var stating = facts.OrderByDescending(f => f.FiledDate).First();
        var sum = stating.Restamped(stating.FiscalYear, stating.FiscalPeriod);
        sum.FinancialConceptId = conceptId;
        sum.Value = total;
        return sum;
    }

    private static (Guid? DocumentId, DateOnly End, string Unit) Key(FinancialFact fact) =>
        (fact.DocumentId, fact.PeriodEnd, fact.Unit);

    private static bool IsConsolidated(FinancialFact fact) =>
        fact.PeriodType == FactPeriodType.Instant && fact.DimensionsKey == "";
}
