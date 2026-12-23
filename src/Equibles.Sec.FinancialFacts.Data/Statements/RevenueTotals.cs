using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The verdict of <see cref="RevenueTotalProof"/>: the filings that state a part of revenue under the
/// alias's first-ranked tag beside the total, each with the total for that exact period. A reader still
/// chooses the filing of a period its own way (the latest, or the first for an as-originally-reported
/// reading); the total then stands in the part's place inside that filing, so a verdict never changes
/// which filing is read. What may be set against a total takes more evidence, which only a reader that
/// compares figures loads (<see cref="ComparableRevenueTotals"/>).
/// </summary>
public class RevenueTotals
{
    public static readonly RevenueTotals None = new([]);

    private readonly Dictionary<RevenueFiling, RevenueTotalClaim> _claims;

    /// <summary>A verdict over the proven totals.</summary>
    /// <param name="claims">The proven totals to read.</param>
    public RevenueTotals(IEnumerable<RevenueTotalClaim> claims) =>
        _claims = claims.ToDictionary(claim => claim.Filing);

    public IReadOnlyCollection<RevenueTotalClaim> Claims => _claims.Values;

    /// <summary>The proven total of one filing and period, null when none is.</summary>
    protected RevenueTotalClaim ClaimOf(RevenueFiling filing) => _claims.GetValueOrDefault(filing);

    /// <summary>The total to read where <paramref name="filing"/> is read under the part's tag, null when none is proven.</summary>
    public decimal? TotalFor(RevenueFiling filing, Guid conceptId) =>
        _claims.TryGetValue(filing, out var claim) && claim.PartConceptIds.Contains(conceptId)
            ? claim.Total
            : null;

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
}
