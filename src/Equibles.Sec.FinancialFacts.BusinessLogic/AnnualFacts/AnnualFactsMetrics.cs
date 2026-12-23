using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.AnnualFacts;

/// <summary>The alias each <see cref="AnnualFactsMetric"/> answers, and the metric an alias or its synonym reads.</summary>
internal static class AnnualFactsMetrics
{
    private static readonly (AnnualFactsMetric Metric, string Alias)[] Aliases =
    [
        (AnnualFactsMetric.Revenue, "revenue"),
        (AnnualFactsMetric.NetIncome, "net-income"),
        (AnnualFactsMetric.DilutedEps, "eps-diluted"),
    ];

    /// <summary>The canonical alias of <paramref name="metric"/>.</summary>
    public static string AliasOf(AnnualFactsMetric metric) =>
        Aliases.First(entry => entry.Metric == metric).Alias;

    /// <summary>The metric an alias or one of its synonyms names; null for every other alias.</summary>
    public static AnnualFactsMetric? OfAlias(string alias)
    {
        var canonical = alias == null ? null : FinancialConceptAliases.Canonical(alias);
        return Aliases
            .Where(entry => entry.Alias == canonical)
            .Select(entry => (AnnualFactsMetric?)entry.Metric)
            .FirstOrDefault();
    }

    /// <summary>
    /// The metric whose alias resolved to <paramref name="concepts"/>; null for every other alias. Synonyms resolve
    /// to their alias's own list, so one reference check covers them.
    /// </summary>
    public static AnnualFactsMetric? Of(
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts
    ) =>
        Aliases
            .Where(entry =>
                FinancialConceptAliases.TryResolve(entry.Alias, out var resolved)
                && ReferenceEquals(resolved, concepts)
            )
            .Select(entry => (AnnualFactsMetric?)entry.Metric)
            .FirstOrDefault();
}
