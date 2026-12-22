using Equibles.CorporateActions.Data;
using Equibles.CorporateActions.Data.Models;

namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Reads an issuer's cover-page share counts at the scale its other filed counts prove. A cover page
/// sometimes multiplies a count that is already whole by the scale of the statements behind it: JBS's
/// 10-Q covers of 2026 state 1,071,859,412,000 shares where its 20-F stated 1,068,508,877.
/// </summary>
/// <remarks>
/// Every comparison is made on one split basis. A factor of 100 is never read as a scale: no statement is
/// presented in hundreds, and a reverse split leaves the same gap.
/// </remarks>
public sealed class CoverPageShareScale
{
    private const int NeighbourWindowDays = 730;

    // How far a neighbouring count may lie from the count at the proven scale: the shares an issuer
    // issues or buys back between two reports.
    private const decimal Tolerance = 0.05m;

    // A weighted average this close to the cover count, in either direction, states it at the same scale.
    private const decimal SameScaleFactor = 5m;

    // How many filings' weighted averages, nearest first, have to agree on the scale.
    private const int WeightedFilings = 2;

    private static readonly decimal[] PresentationFactors = [1_000m, 1_000_000m];

    private readonly IReadOnlyList<FiledShareStatement> _covers;
    private readonly IReadOnlyCollection<StockSplit> _splits;

    /// <summary>
    /// The share counts one issuer's filings state, by which each of its cover pages is judged.
    /// </summary>
    /// <param name="covers">The entity's cover-page count of every filing, one statement a filing.</param>
    /// <param name="weightedAverages">
    /// The weighted averages each filing states for its own latest period. Needed only where
    /// <see cref="IsDoubted"/> holds for a count.
    /// </param>
    /// <param name="splits">The issuer's effective splits.</param>
    public CoverPageShareScale(
        IReadOnlyList<FiledShareStatement> covers,
        IReadOnlyList<FiledShareStatement> weightedAverages,
        IReadOnlyCollection<StockSplit> splits
    )
    {
        _covers = covers;
        WeightedAverages = weightedAverages;
        _splits = splits;
    }

    internal IReadOnlyList<FiledShareStatement> WeightedAverages { get; }

    /// <summary>
    /// Whether the nearest differing cover page before or after states the count a presentation factor
    /// smaller.
    /// </summary>
    public bool IsDoubted(FiledShareStatement cover) => DoubtedFactor(Neighbours(cover)) != null;

    /// <summary>
    /// The count at the scale the issuer's other counts prove: as filed where nothing doubts it or a
    /// weighted average supports it, over the presentation factor where the covers and the weighted
    /// averages all prove that factor, and null where they prove no one scale.
    /// </summary>
    public decimal? Read(FiledShareStatement cover)
    {
        var neighbours = Neighbours(cover);
        if (DoubtedFactor(neighbours) is not { } factor)
            return cover.Shares;

        var count = OnOneBasis(cover.Shares, cover.AsOf);
        var weighted = NearestWeightedAverages(cover);
        if (weighted.Count > 0 && weighted[0].Any(shares => IsSameScale(count, shares)))
            return cover.Shares;

        // A count of this size beyond the smaller one leaves it open which of the two is wrong.
        var proven =
            neighbours.Nearest.TrueForAll(shares => IsNear(count / factor, shares))
            && !neighbours.Beyond.Exists(shares => IsNear(count, shares))
            && weighted.Count > 0
            && weighted.TrueForAll(filing =>
                filing.Exists(shares => IsNear(count / factor, shares))
                && !filing.Exists(shares => IsSameScale(count, shares))
            );
        return proven ? cover.Shares / factor : null;
    }

    private static decimal? DoubtedFactor(CoverNeighbours neighbours) =>
        PresentationFactors
            .Where(factor =>
                neighbours.Nearest.Exists(shares => IsNear(neighbours.Count / factor, shares))
            )
            .Select(factor => (decimal?)factor)
            .FirstOrDefault();

    // The covers around this one. Those next to it that state the same count only repeat it, as JBS's
    // second 10-Q repeated the first, so the nearest neighbour on each side is the first that differs.
    private CoverNeighbours Neighbours(FiledShareStatement cover)
    {
        var count = OnOneBasis(cover.Shares, cover.AsOf);
        var others = _covers
            .Where(other =>
                other.AccessionNumber != cover.AccessionNumber
                && other.Shares > 0
                && Math.Abs(other.FiledDate.DayNumber - cover.FiledDate.DayNumber)
                    <= NeighbourWindowDays
            )
            .ToList();
        var differing = new[] { others.Where(IsEarlier), others.Where(o => !IsEarlier(o)) }
            .Select(side =>
                side.OrderBy(other =>
                        Math.Abs(other.FiledDate.DayNumber - cover.FiledDate.DayNumber)
                    )
                    .ThenBy(other => other.AccessionNumber, StringComparer.Ordinal)
                    .Select(other => OnOneBasis(other.Shares, other.AsOf))
                    .SkipWhile(shares => IsNear(count, shares))
                    .ToList()
            )
            .ToList();
        return new CoverNeighbours(
            count,
            differing.SelectMany(side => side.Take(1)).ToList(),
            differing.SelectMany(side => side.Skip(1)).ToList()
        );

        bool IsEarlier(FiledShareStatement other) =>
            other.FiledDate < cover.FiledDate
            || (
                other.FiledDate == cover.FiledDate
                && string.CompareOrdinal(other.AccessionNumber, cover.AccessionNumber) < 0
            );
    }

    // The filing's own weighted averages first, then those of the nearest periods. Statements restate them
    // for a split, so they are on their filing date's basis, not their period's.
    private List<List<decimal>> NearestWeightedAverages(FiledShareStatement cover) =>
        WeightedAverages
            .Where(average =>
                average.Shares > 0
                && Math.Abs(average.AsOf.DayNumber - cover.AsOf.DayNumber) <= NeighbourWindowDays
            )
            .GroupBy(average => (average.AccessionNumber, average.AsOf, average.FiledDate))
            .OrderByDescending(filing => filing.Key.AccessionNumber == cover.AccessionNumber)
            .ThenBy(filing => Math.Abs(filing.Key.AsOf.DayNumber - cover.AsOf.DayNumber))
            .ThenByDescending(filing => filing.Key.FiledDate)
            .ThenBy(filing => filing.Key.AccessionNumber, StringComparer.Ordinal)
            .Take(WeightedFilings)
            .Select(filing =>
                filing.Select(average => OnOneBasis(average.Shares, average.FiledDate)).ToList()
            )
            .ToList();

    private decimal OnOneBasis(decimal shares, DateOnly basis) =>
        shares * SplitAdjustment.ShareCountFactor(basis, _splits);

    private static bool IsNear(decimal expected, decimal shares) =>
        Math.Abs(expected - shares) <= shares * Tolerance;

    private static bool IsSameScale(decimal count, decimal shares) =>
        count <= shares * SameScaleFactor && shares <= count * SameScaleFactor;

    private sealed record CoverNeighbours(
        decimal Count,
        List<decimal> Nearest,
        List<decimal> Beyond
    );
}
