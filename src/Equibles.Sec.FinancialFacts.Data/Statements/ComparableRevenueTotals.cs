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
    public static new readonly ComparableRevenueTotals None = new(
        [],
        new HashSet<RevenueFigure>(),
        new HashSet<RevenueFigure>()
    );

    private readonly IReadOnlySet<RevenueFigure> _standing;
    private readonly IReadOnlySet<RevenueFigure> _restated;

    /// <summary>A verdict over the proven totals and the figures that stand on their own.</summary>
    /// <param name="claims">The proven totals to read.</param>
    /// <param name="standing">The figures under a part's tag that are a total in their own filing.</param>
    /// <param name="restated">The figures under a part's tag that only another filing shows to be a total.</param>
    public ComparableRevenueTotals(
        IEnumerable<RevenueTotalClaim> claims,
        IReadOnlySet<RevenueFigure> standing,
        IReadOnlySet<RevenueFigure> restated
    )
        : base(claims)
    {
        _standing = standing;
        _restated = restated;
    }

    /// <summary>
    /// The same verdict for the as-originally-reported reading, where what another filing states is no
    /// evidence. A reading cut off at a day needs no such step: load the verdict from the filings known
    /// by then.
    /// </summary>
    public ComparableRevenueTotals AsOriginallyReported() =>
        new(Claims, _standing, new HashSet<RevenueFigure>());

    /// <summary>
    /// Whether the revenue figures of one result may be set against each other or added up. False where
    /// one figure is a proven total whose own filing states another tag as a part of it, and another
    /// figure is read under that very tag with nothing to show it is the total there. Tags that merely
    /// differ are never refused. The figures themselves stay shown; only the arithmetic goes.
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
        var parts = read.Where(figure => !_standing.Contains(figure) && !_restated.Contains(figure))
            .ToList();
        return !read.Any(figure =>
            ClaimOf(figure.Filing) is { } claim
            && claim.TotalConceptId == figure.ConceptId
            && parts.Any(part =>
                part.Filing.IssuerId == figure.Filing.IssuerId
                && part.Filing.Unit == figure.Filing.Unit
                && claim.PartConceptIds.Contains(part.ConceptId)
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
