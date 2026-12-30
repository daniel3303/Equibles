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
                fact,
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

        // Only the authoritative filing for a period and concept can keep it stated; a superseding
        // filing that leaves withholds the period instead of reviving an earlier superseded figure,
        // and a withheld period leaves whole so no segment's cost stands in.
        var consolidatedSpans = lineFacts
            .Where(fact => fact.DimensionsKey == "" && OwnersProfitSign.IsSpan(fact))
            .ToList();
        var withheldConcepts = consolidatedSpans
            .GroupBy(fact => (Period(fact), fact.FinancialConceptId))
            .Where(group => CurrentFiling(group).All(Leaves))
            .Select(group => group.Key)
            .ToHashSet();
        var stated = consolidatedSpans
            .GroupBy(Period)
            .Where(group =>
                CurrentFiling(group)
                    .Any(fact =>
                        !Leaves(fact)
                        && !withheldConcepts.Contains((group.Key, fact.FinancialConceptId))
                    )
            )
            .Select(group => group.Key)
            .ToHashSet();
        var withheld = lineFacts
            .Where(Leaves)
            .Select(Period)
            .Where(period => !stated.Contains(period))
            .ToHashSet();
        bool IsWithheldPeriodOrConcept(FinancialFact fact) =>
            withheld.Contains(Period(fact))
            || (
                fact.DimensionsKey == ""
                && withheldConcepts.Contains((Period(fact), fact.FinancialConceptId))
            );
        bool IsWithheld(FinancialFact fact) =>
            Leaves(fact) || (OwnersProfitSign.IsSpan(fact) && IsWithheldPeriodOrConcept(fact));

        var negated = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        var credits = new HashSet<FinancialFact>(ReferenceEqualityComparer.Instance);
        var read = new List<FinancialFact>();
        foreach (var fact in lineFacts.Where(fact => !IsWithheld(fact)))
        {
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
    )
    {
        /// <summary>
        /// True when <paramref name="fact"/> is in <see cref="Negated"/>, re-homed from one by
        /// <see cref="FinancialFact.Restamped"/>, or worked out from one (<see cref="FinancialFact.WorkedOutFrom"/>).
        /// </summary>
        public bool IncludesNegated(FinancialFact fact)
        {
            if (fact == null || Negated.Count == 0)
                return false;
            for (var current = fact; current != null; current = SameFigureOrigin(current))
            {
                if (Negated.Contains(current))
                    return true;
                if (current.WorkedOutFrom is { } inputs && inputs.Any(IncludesNegated))
                    return true;
            }
            return false;
        }

        private static FinancialFact SameFigureOrigin(FinancialFact fact) =>
            fact.RestampedFrom is { } origin && origin.Value == fact.Value ? origin : null;
    }

    private enum Sign
    {
        Unproven,
        AsTagged,
        Opposite,
    }

    // Any revenue figure of the filing can carry the proof, since one filing tags a part beside the
    // whole; two that prove opposite signs prove nothing, including an exact match that inferred
    // rounding would otherwise skip. A figure inside the rounding would satisfy both identities.
    private static Sign ProvenSign(
        FinancialFact cost,
        List<FinancialFact> filing,
        IReadOnlyDictionary<Guid, (FactTaxonomy Taxonomy, string Tag)> evidenceConcepts
    )
    {
        var byLine = filing.ToLookup(fact =>
            GrossProfitPairs.Contains(evidenceConcepts[fact.FinancialConceptId])
        );
        var grossProfits = byLine[true].ToList();
        var grossProfitValues = grossProfits.Select(fact => fact.Value).Distinct().ToList();
        if (grossProfitValues.Count != 1)
            return Sign.Unproven;
        var grossProfit = grossProfitValues[0];
        var costHalf = HalfUnit(cost.Value, cost.Decimals);
        var grossProfitHalf = HalfUnit(grossProfit, grossProfits.Max(fact => fact.Decimals));
        var asTagged = false;
        var opposite = false;
        var exactAsTagged = false;
        var exactOpposite = false;
        foreach (var revenueGroup in byLine[false].GroupBy(fact => fact.Value))
        {
            var revenue = revenueGroup.Key;
            if (revenue != 0m)
            {
                exactAsTagged |= revenue - cost.Value == grossProfit;
                exactOpposite |= revenue + cost.Value == grossProfit;
            }
            // Each figure is rounded by up to half its declared or inferred unit.
            if (
                costHalf is not { } c
                || grossProfitHalf is not { } g
                || HalfUnit(revenue, revenueGroup.Max(fact => fact.Decimals)) is not { } r
            )
                continue;
            var rounding = c + g + r;
            if (Math.Abs(cost.Value) <= rounding || Math.Abs(revenue) <= rounding)
                continue;
            asTagged |= Math.Abs(revenue - cost.Value - grossProfit) <= rounding;
            opposite |= Math.Abs(revenue + cost.Value - grossProfit) <= rounding;
        }
        var conflictsWithExact = (opposite && exactAsTagged) || (asTagged && exactOpposite);
        if (asTagged == opposite || conflictsWithExact)
            return Sign.Unproven;
        return opposite ? Sign.Opposite : Sign.AsTagged;
    }

    /// <summary>Half the last place a figure is stated to, or null where it says none.</summary>
    internal static decimal? HalfUnit(decimal value, int? decimals)
    {
        if (decimals is not { } stated)
            return 0.5m * GrossProfitMistag.RoundingUnit(value);
        if (stated >= 28)
            return 0m;
        if (stated < -27)
            return null;
        var power = 1m;
        for (var i = Math.Abs(stated); i > 0; i--)
            power *= 10m;
        return stated >= 0 ? 0.5m / power : 0.5m * power;
    }

    private static IEnumerable<FinancialFact> CurrentFiling(IEnumerable<FinancialFact> facts)
    {
        var ordered = facts
            .OrderBy(FormRank)
            .ThenByDescending(fact => fact.FiledDate)
            .ThenByDescending(fact => fact.AccessionNumber ?? "", StringComparer.Ordinal)
            .ToList();
        if (ordered.Count == 0)
            return [];
        var lead = ordered[0];
        var leadRank = FormRank(lead);
        return ordered.TakeWhile(fact =>
            FormRank(fact) == leadRank
            && fact.FiledDate == lead.FiledDate
            && string.Equals(
                fact.AccessionNumber ?? "",
                lead.AccessionNumber ?? "",
                StringComparison.Ordinal
            )
        );
    }

    private static int FormRank(FinancialFact fact) =>
        fact.PeriodEnd.DayNumber - fact.PeriodStart.DayNumber >= FiscalPeriodSpanDays.MinAnnual
            ? FinancialFactSourcePriority.StatementRank(fact.Form, SecFiscalPeriod.FullYear)
            : FinancialFactSourcePriority.Rank(fact.Form);

    private static (string, DateOnly, DateOnly, string) PeriodOfAFiling(FinancialFact fact) =>
        (fact.AccessionNumber, fact.PeriodStart, fact.PeriodEnd, fact.Unit);

    private static (DateOnly, DateOnly, string) Period(FinancialFact fact) =>
        (fact.PeriodStart, fact.PeriodEnd, fact.Unit);

    private static IReadOnlyList<FinancialConceptAliases.ConceptRef> Concepts(string alias) =>
        FinancialConceptAliases.TryResolve(alias, out var concepts) ? concepts : [];
}
