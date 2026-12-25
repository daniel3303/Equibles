using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// <see cref="RevenueTotals"/> with what the filings show about the figures that stay under a part's tag,
/// the evidence a comparison needs (<see cref="RevenueTotalProof.Weigh"/>). A type of its own, so no
/// reader compares on a verdict that was never weighed.
/// </summary>
public sealed class ComparableRevenueTotals : RevenueTotals
{
    /// <summary>No proven total: every comparison is allowed.</summary>
    public static new readonly ComparableRevenueTotals None = new([], new HashSet<RevenueFigure>());

    private readonly IReadOnlySet<RevenueFigure> _standing;
    private readonly IReadOnlySet<RevenueFigure> _contradicted;

    /// <summary>A verdict over the proven totals and the figures that stand on their own.</summary>
    /// <param name="claims">The proven totals to read.</param>
    /// <param name="standing">The figures their own filing proves to be a total.</param>
    /// <param name="replaced">As <see cref="RevenueTotals"/> takes it.</param>
    /// <param name="withheld">As <see cref="RevenueTotals"/> takes it.</param>
    /// <param name="contradicted">The figures, under any tag, whose own filing adds up to another one.</param>
    public ComparableRevenueTotals(
        IEnumerable<RevenueTotalClaim> claims,
        IReadOnlySet<RevenueFigure> standing,
        IReadOnlyDictionary<RevenueFigure, (Guid Place, FinancialFact Total)> replaced = null,
        IReadOnlySet<RevenueFigure> withheld = null,
        IReadOnlySet<RevenueFigure> contradicted = null
    )
        : base(claims, replaced, withheld)
    {
        _standing = standing;
        _contradicted = contradicted ?? new HashSet<RevenueFigure>();
    }

    /// <inheritdoc cref="RevenueTotals.AsOriginallyReported"/>
    public new ComparableRevenueTotals AsOriginallyReported() =>
        new(Claims, _standing, contradicted: _contradicted);

    /// <summary>
    /// Whether the revenue figures of one result may be set against each other or added up. False where
    /// one figure is a proven total and another is either read under a tag that total's own filing states
    /// as a part of it, with nothing to show it is the total there, or stated by a filing whose own sums
    /// come to a different figure, under any tag. Tags that merely differ are never refused, nor is a
    /// figure its filing says nothing about. The figures themselves stay shown; only the arithmetic goes.
    /// <para>
    /// Ask once per result, with the figures that one result is made of and no others: the two ends of
    /// one growth rate, the four quarters of one trailing window, the longer figures one quarter is
    /// worked out from. A whole history passed at once is refused as soon as any two of its figures are,
    /// which would blank every comparison in it. All figures belong to one issuer.
    /// </para>
    /// </summary>
    /// <param name="figures">Every figure of the one result, as shown; a worked-out quarter is judged by the figures it comes from.</param>
    public bool Comparable(params IEnumerable<FinancialFact> figures) =>
        Claims.Count == 0 || Comparable(figures.SelectMany(Stated));

    /// <summary>The same question about one result, for a reader that holds each figure's filing and tag, not its fact.</summary>
    public bool Comparable(params IEnumerable<RevenueFigure> figures)
    {
        if (Claims.Count == 0)
            return true;

        var read = figures.ToList();
        var parts = read.Where(figure => !_standing.Contains(figure)).ToList();
        return !read.Any(figure =>
            ClaimOf(figure.Filing) is { } claim
            && claim.TotalConceptId == figure.ConceptId
            && parts.Any(part =>
                part.Filing.IssuerId == figure.Filing.IssuerId
                && part.Filing.Unit == figure.Filing.Unit
                && (claim.PartConceptIds.Contains(part.ConceptId) || _contradicted.Contains(part))
            )
        );
    }

    private static IEnumerable<RevenueFigure> Stated(FinancialFact fact)
    {
        if (fact.WorkedOutFrom is { } sources)
            return sources.SelectMany(Stated);
        return RevenueFiling.TryOf(fact, out var filing)
            ? [new RevenueFigure(filing, fact.FinancialConceptId)]
            : [];
    }
}
