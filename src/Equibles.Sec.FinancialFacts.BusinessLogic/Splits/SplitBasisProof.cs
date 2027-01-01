using System.Numerics;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.Splits;

/// <summary>
/// A single underlying EPS, weighted count and signed numerator must be possible in both
/// printings simultaneously. Pairwise tolerances alone can accept an impossible numerator.
/// </summary>
internal sealed class SplitBasisProof
{
    // One extra decimal holds half of the smallest decimal place. Cross-products stay exact
    // even for a recurring ratio (1:15) and for INF, which really is a point.
    private static readonly BigInteger Scale = BigInteger.Pow(10, 29);

    private static BigInteger Units(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        var magnitude =
            ((BigInteger)(uint)bits[2] << 64) + ((BigInteger)(uint)bits[1] << 32) + (uint)bits[0];
        return magnitude * BigInteger.Pow(10, 29 - value.Scale);
    }

    private readonly record struct Range(BigInteger Low, BigInteger High)
    {
        public bool Valid => Low > 0 && Low <= High;

        public Range Intersect(Range other) =>
            new(BigInteger.Max(Low, other.Low), BigInteger.Min(High, other.High));

        public Range Times(BigInteger factor) => new(Low * factor, High * factor);

        public static Range Printed(decimal value, int? decimals)
        {
            if (decimals is not (>= -28 and <= 28 or int.MaxValue))
                return default;
            var half =
                decimals == int.MaxValue
                    ? BigInteger.Zero
                    : BigInteger.Pow(10, 29 - decimals.Value) / 2;
            var magnitude = Units(value);
            return new(magnitude - half, magnitude + half);
        }
    }

    internal readonly record struct Ratio(BigInteger NewShares, BigInteger OldShares)
    {
        public static Ratio One => new(1, 1);

        public Ratio Include(SplitBasisRow row)
        {
            var n = NewShares * Units(row.Numerator);
            var d = OldShares * Units(row.Denominator);
            var divisor = BigInteger.GreatestCommonDivisor(n, d);
            return new(n / divisor, d / divisor);
        }
    }

    private sealed record Printing(
        Range Eps,
        Range FiledEps,
        Range Shares,
        Range Income,
        Dictionary<Guid, Range> Counts,
        HashSet<Guid> Numerators
    )
    {
        public static Printing Read(
            SplitBasisFact eps,
            IEnumerable<SplitBasisFact> filing,
            out bool conflict
        )
        {
            var missing = false;
            Range? income = null,
                shares = null;
            var counts = new Dictionary<Guid, Range>();
            var numerators = new HashSet<Guid>();

            bool incompatible = false;
            void Combine(ref Range? previous, decimal value, int? decimals, int expectedSign)
            {
                if (expectedSign != 0 && value != 0 && Math.Sign(value) != expectedSign)
                    incompatible = true;
                var range = Range.Printed(value, decimals);
                if (!range.Valid)
                {
                    missing = true;
                    return;
                }
                previous = previous?.Intersect(range) ?? range;
                if (!previous.Value.Valid)
                    incompatible = true;
            }

            var sign = Math.Sign(eps.Value);
            if (eps.Statement is { } statement)
            {
                if (statement.Currency != eps.Unit[..3])
                    incompatible = true;
                Combine(ref income, statement.Value, statement.Decimals, sign);
            }
            Range? statedEps = null;
            foreach (var fact in filing)
            {
                if (fact.SharesMeasureWith(eps))
                    Combine(ref statedEps, fact.Value, fact.Decimals, sign);
                if (!fact.AppliesTo(eps))
                    continue;
                if (fact.IsCount)
                {
                    if (fact.Value <= 0)
                        incompatible = true;
                    Combine(ref shares, fact.Value, fact.Decimals, 1);
                    counts[fact.ConceptId] = Range.Printed(fact.Value, fact.Decimals);
                }
                else
                {
                    Combine(ref income, fact.Value, fact.Decimals, sign);
                    numerators.Add(fact.ConceptId);
                }
            }
            conflict = incompatible;
            if (missing || incompatible || shares == null || income == null || statedEps == null)
                return null;
            return new(
                statedEps.Value,
                Range.Printed(eps.Value, eps.Decimals),
                shares.Value,
                income.Value,
                counts,
                numerators
            );
        }
    }

    private readonly Printing _before;
    private readonly Printing _after;
    private readonly Range _income;

    private SplitBasisProof(Printing before, Printing after)
    {
        _before = before;
        _after = after;
        _income = before.Income.Intersect(after.Income);
    }

    public static SplitBasisProof Compare(
        SplitBasisFact earlier,
        SplitBasisFact later,
        IReadOnlyCollection<SplitBasisFact> before,
        IReadOnlyCollection<SplitBasisFact> after,
        out bool conflict
    )
    {
        var a = Printing.Read(earlier, before, out var firstConflict);
        var b = Printing.Read(later, after, out var secondConflict);
        conflict =
            firstConflict || secondConflict || Math.Sign(earlier.Value) != Math.Sign(later.Value);
        if (a == null || b == null || conflict)
            return null;
        conflict = !a.Income.Intersect(b.Income).Valid;
        if (
            conflict
            || !a.Counts.Keys.Any(b.Counts.ContainsKey)
            || a.Numerators.Count != 0
                && b.Numerators.Count != 0
                && !a.Numerators.Overlaps(b.Numerators)
        )
            return null;
        return new(a, b);
    }

    // This compatibility check can only preserve the filing-date rule. Without reported
    // precision an identity of the published numbers supplies no interval and proves no event.
    public static bool Consistent(SplitBasisFact before, SplitBasisFact after, Ratio ratio)
    {
        if (Math.Sign(before.Value) != Math.Sign(after.Value))
            return false;
        var (n, d) = ratio;
        if (before.IsCount)
            (n, d) = (d, n);
        else if (!before.IsEps)
            (n, d) = (BigInteger.One, BigInteger.One);
        if (Units(before.Value) * d == Units(after.Value) * n)
            return true;
        var earlier = Range.Printed(before.Value, before.Decimals);
        var later = Range.Printed(after.Value, after.Decimals);
        return earlier.Valid && later.Valid && earlier.Times(d).Intersect(later.Times(n)).Valid;
    }

    public bool Moved =>
        !_before.FiledEps.Intersect(_after.FiledEps).Valid
        && _before.Counts.All(pair =>
            !_after.Counts.TryGetValue(pair.Key, out var later)
            || !pair.Value.Intersect(later).Valid
        );

    public bool Fits(Ratio ratio)
    {
        var (n, d) = ratio;
        var eps = _before.Eps.Times(d).Intersect(_after.Eps.Times(n));
        var shares = _before.Shares.Times(n).Intersect(_after.Shares.Times(d));
        if (!eps.Valid || !shares.Valid)
            return false;
        var product = new Range(eps.Low * shares.Low, eps.High * shares.High);
        return product.Intersect(_income.Times(Scale * n * d)).Valid;
    }
}
