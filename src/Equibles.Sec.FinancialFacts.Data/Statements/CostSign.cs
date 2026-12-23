using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The sign of a cost of revenue tagged below zero. A filer that prints a deduction in brackets can
/// tag it that way (Vale tags 10,889M of cost of sales as -10,889M), while another tags a true
/// credit with the same minus (Momentus in 2021: revenue 0.330M, gross profit 0.465M). The same filing's
/// figures for the same exact period tell them apart: gross profit is revenue plus the tagged
/// figure in the first case, and revenue less it in the second. Each figure is proven by its own
/// filing, because one company can file both. A minus nothing proves stays as tagged, except in a
/// unit where another filing of the company proves the print style: it leaves there, so a quarter
/// derived from two cumulatives never mixes the two signs.
/// </summary>
public static class CostSign
{
    /// <summary>What a reading says about costs of revenue it negated.</summary>
    public const string NegatedNote =
        "Cost of revenue is tagged below zero and read as a positive cost: in the same filing, "
        + "revenue less that amount equals gross profit.";

    private const string CostAlias = "cost-of-revenue";

    private static readonly IReadOnlyList<FinancialConceptAliases.ConceptRef> CostConcepts =
        Concepts(CostAlias);

    private static readonly HashSet<(FactTaxonomy Taxonomy, string Tag)> GrossProfitPairs =
        Concepts("gross-profit").Select(concept => (concept.Taxonomy, concept.Tag)).ToHashSet();

    /// <summary>The concepts whose facts a caller loads beside the cost of revenue to judge it.</summary>
    public static IReadOnlyList<(FactTaxonomy Taxonomy, string Tag)> EvidencePairs { get; } =
        Concepts("revenue")
            .Select(concept => (concept.Taxonomy, concept.Tag))
            .Concat(GrossProfitPairs)
            .Distinct()
            .ToList();

    /// <summary>The cost of revenue concepts the reading judges, as (taxonomy, tag).</summary>
    public static IReadOnlyList<(FactTaxonomy Taxonomy, string Tag)> CostPairs { get; } =
        CostConcepts.Select(concept => (concept.Taxonomy, concept.Tag)).ToList();

    /// <summary>True when <paramref name="concepts"/> is the cost of revenue alias (or a synonym).</summary>
    public static bool IsCostOfRevenue(
        IReadOnlyList<FinancialConceptAliases.ConceptRef> concepts
    ) => ReferenceEquals(CostConcepts, concepts);

    /// <summary>
    /// True for a figure the reading can change, so a caller holding none skips loading evidence.
    /// </summary>
    public static bool IsJudged(FinancialFact fact) =>
        fact.Value < 0m && OwnersProfitSign.IsConsolidatedSpanOfAFiling(fact);

    /// <summary>
    /// The cost of revenue line's facts as read. <paramref name="evidence"/> holds the issuer's
    /// facts of <see cref="EvidencePairs"/>, each concept under the pair it resolves to. A caller
    /// reading one period passes the issuer's whole cost of revenue history as
    /// <paramref name="costHistory"/>, so it finds the units another filing proved printed in
    /// brackets.
    /// </summary>
    public static Reading Read(
        IReadOnlyCollection<FinancialFact> lineFacts,
        IReadOnlyCollection<FinancialFact> evidence,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> evidenceConcepts,
        IReadOnlyCollection<FinancialFact> costHistory = null
    )
    {
        if (!lineFacts.Any(IsJudged))
            return Unchanged(lineFacts);
        var filings = evidence
            .Where(fact =>
                OwnersProfitSign.IsConsolidatedSpanOfAFiling(fact)
                && evidenceConcepts.ContainsKey(fact.FinancialConceptId)
            )
            .ToLookup(PeriodOfAFiling);
        var signs = new Dictionary<FinancialFact, Sign>(ReferenceEqualityComparer.Instance);
        foreach (var fact in lineFacts.Concat(costHistory ?? []).Where(IsJudged))
            signs[fact] = ProvenSign(
                fact.Value,
                filings[PeriodOfAFiling(fact)].ToList(),
                evidenceConcepts
            );
        var bracketedUnits = signs
            .Where(pair => pair.Value == Sign.Opposite)
            .Select(pair => pair.Key.Unit)
            .ToHashSet(StringComparer.Ordinal);
        bool Leaves(FinancialFact fact) =>
            signs.TryGetValue(fact, out var sign)
            && sign == Sign.Unproven
            && bracketedUnits.Contains(fact.Unit);

        // A period left without a consolidated figure leaves whole, so no segment's cost stands in.
        var stated = lineFacts
            .Where(fact => fact.DimensionsKey == "" && !Leaves(fact))
            .Select(Period)
            .ToHashSet();
        var withheld = lineFacts
            .Where(Leaves)
            .Select(Period)
            .Where(period => !stated.Contains(period))
            .ToHashSet();
        var negated = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        var credits = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        var read = new List<FinancialFact>();
        foreach (var fact in lineFacts)
        {
            if (Leaves(fact) || (OwnersProfitSign.IsSpan(fact) && withheld.Contains(Period(fact))))
                continue;
            var sign = signs.GetValueOrDefault(fact, Sign.Unproven);
            if (sign == Sign.AsTagged)
                credits.Add(fact);
            read.Add(sign == Sign.Opposite ? OwnersProfitSign.Negated(fact, negated) : fact);
        }
        return new Reading(read, negated, credits);
    }

    /// <summary>A reading that changed nothing.</summary>
    public static Reading Unchanged(IReadOnlyCollection<FinancialFact> facts) =>
        new([.. facts], new HashSet<FinancialFact>(), new HashSet<FinancialFact>());

    /// <summary>
    /// The line's facts as read (<see cref="Read"/>), the negated copies among them and the figures
    /// below zero their filing proves true credits, both by reference.
    /// </summary>
    public sealed record Reading(
        List<FinancialFact> Facts,
        IReadOnlySet<FinancialFact> Negated,
        IReadOnlySet<FinancialFact> Credits
    );

    private enum Sign
    {
        Unproven,
        AsTagged,
        Opposite,
    }

    // Any revenue figure of the filing can carry the proof, since one filing tags a part beside the
    // whole; two that prove opposite signs prove nothing. A figure inside the rounding would satisfy
    // both identities.
    private static Sign ProvenSign(
        decimal cost,
        List<FinancialFact> filing,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> evidenceConcepts
    )
    {
        var byLine = filing.ToLookup(
            fact => GrossProfitPairs.Contains(evidenceConcepts[fact.FinancialConceptId]),
            fact => fact.Value
        );
        var grossProfits = byLine[true].Distinct().ToList();
        if (grossProfits.Count != 1)
            return Sign.Unproven;
        var grossProfit = grossProfits[0];
        var asTagged = false;
        var opposite = false;
        foreach (var revenue in byLine[false].Distinct())
        {
            // Each figure is rounded by up to half its unit.
            var rounding =
                1.5m * new[] { cost, grossProfit, revenue }.Max(GrossProfitMistag.RoundingUnit);
            if (Math.Abs(cost) <= rounding || Math.Abs(revenue) <= rounding)
                continue;
            asTagged |= Math.Abs(revenue - cost - grossProfit) <= rounding;
            opposite |= Math.Abs(revenue + cost - grossProfit) <= rounding;
        }
        if (asTagged == opposite)
            return Sign.Unproven;
        return opposite ? Sign.Opposite : Sign.AsTagged;
    }

    private static (string, DateOnly, DateOnly, string) PeriodOfAFiling(FinancialFact fact) =>
        (fact.AccessionNumber, fact.PeriodStart, fact.PeriodEnd, fact.Unit);

    private static (DateOnly, DateOnly, string) Period(FinancialFact fact) =>
        (fact.PeriodStart, fact.PeriodEnd, fact.Unit);

    private static IReadOnlyList<FinancialConceptAliases.ConceptRef> Concepts(string alias) =>
        FinancialConceptAliases.TryResolve(alias, out var concepts) ? concepts : [];
}
