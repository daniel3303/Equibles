using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// One summation a report's calculation linkbase states: within one role, the parent concept's value is the weighted
/// sum of its children (Schneider FY2025: cash flows before changes in working capital, 6,748M, over eleven lines).
/// A report's rounding and its own mistakes mean the arcs prove a total only when the figures tie out, so
/// <see cref="Tie"/> checks them against the report's values for one period.
/// </summary>
public sealed record CalculationBlock(
    Guid DocumentId,
    string Role,
    Guid ParentConceptId,
    IReadOnlyList<CalculationBlock.Child> Children
)
{
    /// <summary>One arc of the block: a child concept and the weight it adds with.</summary>
    public readonly record struct Child(Guid ConceptId, decimal Weight);

    /// <summary>One child that states a value, with the weight and the value it adds.</summary>
    public readonly record struct Term(Guid ConceptId, decimal Weight, decimal Value);

    // Statements round to thousands or millions, so a child rounded one way and the parent the other differ by up to
    // one step per child.
    private const int LargestStepExponent = 6;
    private const int SmallestStepExponent = -6;

    public static List<CalculationBlock> From(IEnumerable<FinancialConceptCalculation> arcs) =>
        arcs.GroupBy(arc => (arc.DocumentId, arc.Role, arc.ParentConceptId))
            .Select(block => new CalculationBlock(
                block.Key.DocumentId,
                block.Key.Role,
                block.Key.ParentConceptId,
                [.. block.Select(arc => new Child(arc.ChildConceptId, arc.Weight))]
            ))
            .ToList();

    /// <summary>
    /// The terms the block adds for one report and period when it ties out, else null. <paramref name="valuesOf"/>
    /// gives the distinct values the report states for a concept in that period, consolidated. The block ties when
    /// the parent has one value, no child has two, at least two children state one, and the parent is within the
    /// rounding of the weighted sum: the largest power of ten, at most a million, that divides every value, times half
    /// the number of figures involved.
    /// </summary>
    public List<Term> Tie(Func<Guid, IReadOnlyCollection<decimal>> valuesOf)
    {
        var parent = valuesOf(ParentConceptId).Distinct().ToList();
        if (parent.Count != 1)
            return null;

        var terms = new List<Term>();
        foreach (var child in Children)
        {
            var values = valuesOf(child.ConceptId).Distinct().ToList();
            if (values.Count > 1)
                return null;
            if (values.Count == 1)
                terms.Add(new Term(child.ConceptId, child.Weight, values[0]));
        }
        if (terms.Count < 2)
            return null;

        var step = StepOf([parent[0], .. terms.Select(term => term.Value)]);
        var tolerance = step * (terms.Count + 1) / 2m;
        var sum = terms.Sum(term => term.Weight * term.Value);
        return Math.Abs(parent[0] - sum) <= tolerance ? terms : null;
    }

    /// <summary>The unit figures are rounded to: the largest power of ten, at most a million, that divides them all.</summary>
    internal static decimal StepOf(IReadOnlyCollection<decimal> values)
    {
        decimal step = 1;
        for (var exponent = LargestStepExponent; exponent >= SmallestStepExponent; exponent--)
        {
            step = exponent >= 0 ? Pow10(exponent) : 1m / Pow10(-exponent);
            if (values.All(value => value % step == 0m))
                return step;
        }
        return step;
    }

    private static decimal Pow10(int exponent)
    {
        decimal power = 1;
        for (var i = 0; i < exponent; i++)
            power *= 10m;
        return power;
    }
}
