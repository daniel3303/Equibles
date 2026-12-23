using Equibles.Sec.FinancialFacts.Data.Enums;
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
    public static readonly RevenueTotals None = new(
        [],
        new HashSet<RevenueFigure>(),
        new HashSet<RevenueFigure>()
    );

    private readonly Dictionary<RevenueFiling, RevenueTotalClaim> _claims;
    private readonly IReadOnlySet<RevenueFigure> _standing;
    private readonly IReadOnlySet<RevenueFigure> _restated;

    /// <summary>A verdict over the proven totals and the figures that stand on their own.</summary>
    /// <param name="claims">The proven totals to read.</param>
    /// <param name="standing">The figures under a part's tag that are a total in their own filing.</param>
    /// <param name="restated">The figures under a part's tag that only another filing shows to be a total.</param>
    public RevenueTotals(
        IEnumerable<RevenueTotalClaim> claims,
        IReadOnlySet<RevenueFigure> standing,
        IReadOnlySet<RevenueFigure> restated
    )
    {
        _claims = claims.ToDictionary(claim => claim.Filing);
        _standing = standing;
        _restated = restated;
    }

    public IReadOnlyCollection<RevenueTotalClaim> Claims => _claims.Values;

    /// <summary>
    /// The same verdict for the as-originally-reported reading, where what another filing states is no
    /// evidence. A reading cut off at a day needs no such step: load the verdict from the filings known
    /// by then.
    /// </summary>
    public RevenueTotals AsOriginallyReported() =>
        new(Claims, _standing, new HashSet<RevenueFigure>());

    /// <summary>The total to read where <paramref name="filing"/> is read under the part's tag, null when none is proven.</summary>
    public decimal? TotalFor(RevenueFiling filing, Guid conceptId) =>
        _claims.TryGetValue(filing, out var claim) && claim.PartConceptIds.Contains(conceptId)
            ? claim.Total
            : null;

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
        _claims.Count == 0 || Comparable(figures.SelectMany(Stated));

    /// <summary>The same question about one result, for a reader that holds each figure's filing and tag, not its fact.</summary>
    public bool Comparable(params IEnumerable<RevenueFigure> figures)
    {
        if (_claims.Count == 0)
            return true;

        var read = figures.ToList();
        var parts = read.Where(figure => !_standing.Contains(figure) && !_restated.Contains(figure))
            .ToList();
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
    /// included. The list is new: a reader that takes one tag's history as evidence keeps the list from
    /// before, since a part is gone from this one.
    /// <para>
    /// A caller can hold a slice of the history the verdict was made on. A part leaves only where
    /// <paramref name="facts"/> also hold its total under the same fiscal stamp, so no slice loses a
    /// figure and every slice shows the figure the whole history shows.
    /// </para>
    /// </summary>
    public List<FinancialFact> Read(IReadOnlyCollection<FinancialFact> facts)
    {
        if (_claims.Count == 0)
            return [.. facts];

        var parts = Stamps((claim, fact) => claim.PartConceptIds.Contains(fact.FinancialConceptId));
        var totals = Stamps(IsTotal);
        var read = new List<FinancialFact>(facts.Count);
        foreach (var fact in facts)
        {
            if (
                ClaimOn(fact) is not { } claim
                || StampOf(fact) is var stamp && !(parts.Contains(stamp) && totals.Contains(stamp))
            )
            {
                read.Add(fact);
                continue;
            }
            if (claim.PartConceptIds.Contains(fact.FinancialConceptId))
                continue;
            read.Add(fact);
            if (IsTotal(claim, fact))
                read.Add(fact.InPlaceOf(claim.PlaceConceptId));
        }
        return read;

        HashSet<(string, string, DateOnly, DateOnly, Guid, int, SecFiscalPeriod)> Stamps(
            Func<RevenueTotalClaim, FinancialFact, bool> isOne
        ) =>
            facts
                .Where(fact => ClaimOn(fact) is { } claim && isOne(claim, fact))
                .Select(StampOf)
                .ToHashSet();
    }

    private RevenueTotalClaim ClaimOn(FinancialFact fact) =>
        // A copy already stands in a part's place.
        fact.AliasPlaceConceptId == null
        && RevenueFiling.TryOf(fact, out var filing)
            ? _claims.GetValueOrDefault(filing)
            : null;

    private static bool IsTotal(RevenueTotalClaim claim, FinancialFact fact) =>
        fact.FinancialConceptId == claim.TotalConceptId && fact.Value == claim.Total;

    private static (string, string, DateOnly, DateOnly, Guid, int, SecFiscalPeriod) StampOf(
        FinancialFact fact
    ) =>
        (
            fact.AccessionNumber,
            fact.Unit,
            fact.PeriodStart,
            fact.PeriodEnd,
            fact.EquityIssuerId,
            fact.FiscalYear,
            fact.FiscalPeriod
        );

    private static IEnumerable<RevenueFigure> Stated(FinancialFact fact)
    {
        if (fact.WorkedOutFrom is { } sources)
            return sources.SelectMany(Stated);
        return RevenueFiling.TryOf(fact, out var filing)
            ? [new RevenueFigure(filing, fact.FinancialConceptId)]
            : [];
    }
}
