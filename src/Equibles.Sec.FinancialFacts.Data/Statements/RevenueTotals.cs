using Equibles.Sec.FinancialFacts.Data.Enums;
using Equibles.Sec.FinancialFacts.Data.Models;

namespace Equibles.Sec.FinancialFacts.Data.Statements;

/// <summary>
/// The verdict of <see cref="RevenueTotalProof"/>: the filings that state a part of revenue under the
/// alias's first-ranked tag beside the total, each with the total for that exact period. A reader still
/// chooses the filing of a period its own way, and the total stands in the part's place inside that
/// filing. Where that filing proves nothing, or a later one proves another total for the same period, its
/// figure gives way to the latest proven total. What may be set against a total takes more evidence, which only a reader
/// that compares figures loads (<see cref="ComparableRevenueTotals"/>).
/// </summary>
public class RevenueTotals
{
    public static readonly RevenueTotals None = new([]);

    private readonly Dictionary<RevenueFiling, RevenueTotalClaim> _claims;
    private readonly IReadOnlyDictionary<
        RevenueFigure,
        (Guid Place, FinancialFact Total)
    > _replaced;
    private readonly IReadOnlySet<RevenueFigure> _withheld;

    /// <summary>A verdict over the proven totals.</summary>
    /// <param name="claims">The proven totals to read.</param>
    /// <param name="replaced">The figures that give way to the total another filing proves for their period, with the tag whose place it takes.</param>
    /// <param name="withheld">The figures to leave out (<see cref="RevenueTotalProof.Weigh"/>).</param>
    public RevenueTotals(
        IEnumerable<RevenueTotalClaim> claims,
        IReadOnlyDictionary<RevenueFigure, (Guid Place, FinancialFact Total)> replaced = null,
        IReadOnlySet<RevenueFigure> withheld = null
    )
    {
        _claims = claims.ToDictionary(claim => claim.Filing);
        _replaced = replaced ?? new Dictionary<RevenueFigure, (Guid, FinancialFact)>();
        _withheld = withheld ?? new HashSet<RevenueFigure>();
    }

    public IReadOnlyCollection<RevenueTotalClaim> Claims => _claims.Values;

    /// <summary>
    /// The same verdict for the as-originally-reported reading, where each filing speaks for itself: what
    /// another one proves neither replaces nor withholds its figure. A reading cut off at a day needs no
    /// such step: load the verdict from the filings known by then.
    /// </summary>
    public RevenueTotals AsOriginallyReported() => new(Claims);

    /// <summary>The proven total of one filing and period, null when none is.</summary>
    protected RevenueTotalClaim ClaimOf(RevenueFiling filing) => _claims.GetValueOrDefault(filing);

    /// <summary>The total to read where <paramref name="filing"/> is read under this tag, null when it keeps its own figure.</summary>
    public decimal? TotalFor(RevenueFiling filing, Guid conceptId) =>
        ReplacementFor(filing, conceptId) is { } proven ? proven.Value
        : _claims.TryGetValue(filing, out var claim) && claim.PartConceptIds.Contains(conceptId)
            ? claim.Total
        : null;

    /// <summary>
    /// The other filing's fact <see cref="TotalFor"/> reads, for a caller that names the source; null where
    /// the figure comes from <paramref name="filing"/> itself.
    /// </summary>
    public FinancialFact ReplacementFor(RevenueFiling filing, Guid conceptId) =>
        _replaced.TryGetValue(new(filing, conceptId), out var proven) ? proven.Total : null;

    /// <summary>
    /// The rows of <paramref name="revenue"/> that <see cref="Read"/> leaves out: evidence that a period
    /// was restated, never figures to show or subtract. A slice (<see cref="RevenueSlices"/>) is no
    /// version of a period, so none is among them.
    /// </summary>
    public List<FinancialFact> RemovedFrom(IReadOnlyCollection<FinancialFact> revenue)
    {
        if (_claims.Count == 0)
            return [];
        var read = new HashSet<FinancialFact>(Read(revenue), ReferenceEqualityComparer.Instance);
        return RevenueSlices.Without(revenue).Where(fact => !read.Contains(fact)).ToList();
    }

    /// <summary>
    /// <paramref name="facts"/> with each proven total in its part's place: the part leaves, and a copy
    /// of the total ranks where the part did. Every other fact passes through, the total's own row
    /// included. The list is new: a reader that takes one tag's history as evidence keeps the list from
    /// before, since a part is gone from this one.
    /// <para>
    /// A caller can hold a slice of the history the verdict was made on. A part its own filing corrects
    /// leaves only where <paramref name="facts"/> also hold the total under the same fiscal stamp, and
    /// one another filing corrects gets that total under its own stamp, so every slice shows the figure
    /// the whole history shows. Only a withheld figure leaves without another in its place.
    /// </para>
    /// </summary>
    public List<FinancialFact> Read(IReadOnlyCollection<FinancialFact> facts)
    {
        if (_claims.Count == 0)
            return [.. facts];

        var parts = Stamps((claim, fact) => claim.PartConceptIds.Contains(fact.FinancialConceptId));
        var totals = Stamps(IsTotal);
        var read = new List<FinancialFact>(facts.Count);
        var placed = new HashSet<(Guid, Guid, int, SecFiscalPeriod)>();
        foreach (var fact in facts)
        {
            if (IsWithheld(fact))
                continue;
            if (ReplacementOf(fact) is var (place, total))
            {
                Place(total, place, fact);
                continue;
            }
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
                Place(fact, claim.PlaceConceptId, fact);
        }
        return read;

        // Several filings can give way to one total.
        void Place(FinancialFact total, Guid place, FinancialFact part)
        {
            if (placed.Add((total.Id, place, part.FiscalYear, part.FiscalPeriod)))
                read.Add(total.InPlaceOf(place, part.FiscalYear, part.FiscalPeriod));
        }

        HashSet<(string, string, DateOnly, DateOnly, Guid, int, SecFiscalPeriod)> Stamps(
            Func<RevenueTotalClaim, FinancialFact, bool> isOne
        ) =>
            facts
                .Where(fact => ClaimOn(fact) is { } claim && isOne(claim, fact))
                .Select(StampOf)
                .ToHashSet();
    }

    private bool IsWithheld(FinancialFact fact) =>
        fact.AliasPlaceConceptId == null
        && RevenueFiling.TryOf(fact, out var filing)
        && _withheld.Contains(new(filing, fact.FinancialConceptId));

    private (Guid Place, FinancialFact Total)? ReplacementOf(FinancialFact fact) =>
        fact.AliasPlaceConceptId == null
        && RevenueFiling.TryOf(fact, out var filing)
        && _replaced.TryGetValue(new(filing, fact.FinancialConceptId), out var proven)
            ? proven
            : null;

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
