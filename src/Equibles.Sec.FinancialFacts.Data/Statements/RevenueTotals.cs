using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The verdict of <see cref="RevenueTotalProof"/>: the filings that state a part of revenue under the
/// alias's first-ranked tag beside the total, each with the total for that exact period. A reader still
/// chooses the filing of a period its own way (the latest, or the first for an as-originally-reported
/// reading); the total then stands in the part's place inside that filing, so a verdict never changes
/// which filing is read.
/// </summary>
public sealed class RevenueTotals
{
    public static readonly RevenueTotals None = new([], new HashSet<RevenueFigure>());

    private readonly Dictionary<RevenueFiling, RevenueTotalClaim> _claims;
    private readonly IReadOnlySet<RevenueFigure> _standing;

    /// <summary>A verdict over the proven totals and the figures that stand on their own.</summary>
    /// <param name="claims">The proven totals to read.</param>
    /// <param name="standing">The figures under a part's tag that are a total in their own filing.</param>
    public RevenueTotals(
        IEnumerable<RevenueTotalClaim> claims,
        IReadOnlySet<RevenueFigure> standing
    )
    {
        _claims = claims.ToDictionary(claim => claim.Filing);
        _standing = standing;
    }

    public IReadOnlyCollection<RevenueTotalClaim> Claims => _claims.Values;

    /// <summary>The total to read where <paramref name="filing"/> is read under the part's tag, null when none is proven.</summary>
    public decimal? TotalFor(RevenueFiling filing, Guid conceptId) =>
        _claims.TryGetValue(filing, out var claim) && claim.PartConceptIds.Contains(conceptId)
            ? claim.Total
            : null;

    /// <summary>
    /// Whether revenue figures of one issuer may be compared or added up: growth against the year-ago
    /// period, a trailing window, a quarter worked out from longer figures. False where one figure is a
    /// proven total whose own filing states another tag as a part of it, and another figure is read under
    /// that very tag with nothing in its own filing to show it is the total there. Tags that merely
    /// differ are never refused. The figures themselves stay shown; only the arithmetic goes.
    /// </summary>
    /// <param name="figures">Every figure the result is made of, as shown; a worked-out quarter is judged by the figures it comes from.</param>
    public bool Comparable(params IEnumerable<FinancialFact> figures) =>
        _claims.Count == 0 || Comparable(figures.SelectMany(Stated));

    /// <summary>The same question for a reader that holds each figure's filing and tag, not its fact.</summary>
    public bool Comparable(params IEnumerable<RevenueFigure> figures)
    {
        if (_claims.Count == 0)
            return true;

        var read = figures.ToList();
        var parts = read.Where(figure => !_standing.Contains(figure)).ToList();
        return !read.Any(figure =>
            _claims.TryGetValue(figure.Filing, out var claim)
            && claim.TotalConceptId == figure.ConceptId
            && parts.Any(part =>
                part.Filing.IssuerId == figure.Filing.IssuerId
                && part.Filing.Unit == figure.Filing.Unit
                && claim.PartConceptIds.Contains(part.ConceptId)
            )
        );
    }

    /// <summary>
    /// <paramref name="facts"/> with each proven total in its part's place: the part leaves, and a copy
    /// of the total ranks where the part did. Every other fact passes through, the total's own row
    /// included, so evidence that reads one tag's history keeps it.
    /// </summary>
    public List<FinancialFact> Read(IReadOnlyCollection<FinancialFact> facts)
    {
        if (_claims.Count == 0)
            return [.. facts];

        var read = new List<FinancialFact>(facts.Count);
        foreach (var fact in facts)
        {
            // A copy that already stands in a part's place is read once.
            if (
                fact.AliasPlaceConceptId != null
                || !RevenueFiling.TryOf(fact, out var filing)
                || !_claims.TryGetValue(filing, out var claim)
            )
            {
                read.Add(fact);
                continue;
            }
            if (claim.PartConceptIds.Contains(fact.FinancialConceptId))
                continue;
            read.Add(fact);
            if (fact.FinancialConceptId == claim.TotalConceptId)
                read.Add(fact.InPlaceOf(claim.PlaceConceptId));
        }
        return read;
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
