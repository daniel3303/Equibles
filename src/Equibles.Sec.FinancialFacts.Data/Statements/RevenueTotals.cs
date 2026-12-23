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
    public static readonly RevenueTotals None = new([]);

    private readonly Dictionary<RevenueFiling, RevenueTotalClaim> _claims;

    public RevenueTotals(IEnumerable<RevenueTotalClaim> claims)
    {
        _claims = claims.ToDictionary(claim => claim.Filing);
    }

    public IReadOnlyCollection<RevenueTotalClaim> Claims => _claims.Values;

    /// <summary>The total to read where <paramref name="filing"/> is read under the part's tag, null when none is proven.</summary>
    public decimal? TotalFor(RevenueFiling filing, Guid conceptId) =>
        _claims.TryGetValue(filing, out var claim) && claim.PartConceptIds.Contains(conceptId)
            ? claim.Total
            : null;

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
}
