#nullable enable

using System.Numerics;

namespace Equibles.Sec.FinancialFacts.BusinessLogic.RevenueBreakdown.Experimental;

internal static class RevenueCoverSearch
{
    private const int MaxMembers = 31;
    private const int MaxSubsetVisits = 200_000;
    private const int MaxSubsets = 4_096;
    private const int MaxCoverVisits = 200_000;
    private const int DecimalScale = 28;
    private static readonly BigInteger DecimalDenominator = BigInteger.Pow(10, DecimalScale);
    private static readonly BigInteger MaxMantissa = (BigInteger.One << 96) - 1;

    internal static (IReadOnlyList<uint> Masks, RevenueResolutionReason? Reason) Find(
        IReadOnlyList<RevenueFactEvidence> members,
        RevenueFactEvidence parent
    ) => Find(members.Select(fact => new[] { fact }).ToArray(), parent);

    internal static (IReadOnlyList<uint> Masks, RevenueResolutionReason? Reason) Find(
        IReadOnlyList<RevenueFactEvidence[]> members,
        RevenueFactEvidence parent
    )
    {
        if (members.Count > MaxMembers)
            return ([], RevenueResolutionReason.MemberLimitExceeded);

        var scale = GetScale(members, parent);
        var target = ScaleValue(parent.Value, scale);
        var tolerance =
            BigInteger.Abs(target)
            * ScaleValue(RevenueBreakdownCore.ReconciliationTolerance, DecimalScale)
            / DecimalDenominator;
        var lower = target - tolerance;
        var upper = target + tolerance;
        var parentBound = RoundingBound(parent.Decimals!.Value, scale);
        var values = members
            .Select(sources => Sum(sources, fact => ScaleValue(fact.Value, scale)))
            .ToArray();
        var bounds = members
            .Select(sources => Sum(sources, fact => RoundingBound(fact.Decimals!.Value, scale)))
            .ToArray();
        var remainingMin = new BigInteger[members.Count + 1];
        var remainingMax = new BigInteger[members.Count + 1];
        for (var i = members.Count - 1; i >= 0; i--)
        {
            remainingMin[i] = remainingMin[i + 1] + BigInteger.Min(values[i], BigInteger.Zero);
            remainingMax[i] = remainingMax[i + 1] + BigInteger.Max(values[i], BigInteger.Zero);
        }

        var subsets = new List<uint>();
        var subsetBudget = MaxSubsetVisits;
        if (!Enumerate(0, 0, BigInteger.Zero, parentBound))
            return ([], RevenueResolutionReason.SubsetSearchExhausted);

        return FindUniqueCover(members.Count, subsets);

        bool Enumerate(int start, uint mask, BigInteger sum, BigInteger bound)
        {
            if (subsetBudget-- == 0)
                return false;

            if (sum + remainingMin[start] > upper || sum + remainingMax[start] < lower)
                return true;

            if (mask != 0 && sum >= lower && sum <= upper && BigInteger.Abs(sum - target) <= bound)
            {
                if (subsets.Count == MaxSubsets)
                    return false;

                subsets.Add(mask);
            }

            for (var i = start; i < members.Count; i++)
            {
                if (!Enumerate(i + 1, mask | (1u << i), sum + values[i], bound + bounds[i]))
                    return false;
            }

            return true;
        }
    }

    private static (IReadOnlyList<uint> Masks, RevenueResolutionReason? Reason) FindUniqueCover(
        int memberCount,
        List<uint> subsets
    )
    {
        var byMember = Enumerable.Range(0, memberCount).Select(_ => new List<uint>()).ToArray();
        foreach (var mask in subsets)
        {
            for (var bits = mask; bits != 0; bits &= bits - 1)
                byMember[BitOperations.TrailingZeroCount(bits)].Add(mask);
        }

        List<uint>? cover = null;
        var chosen = new List<uint>();
        var ambiguous = false;
        var budget = MaxCoverVisits;
        if (!Search((1u << memberCount) - 1))
            return ([], RevenueResolutionReason.CoverSearchExhausted);

        if (ambiguous)
            return ([], RevenueResolutionReason.AmbiguousCover);

        return cover is null ? ([], RevenueResolutionReason.NoCompleteCover) : (cover, null);

        bool Search(uint remaining)
        {
            if (remaining == 0)
            {
                ambiguous = cover is not null;
                cover ??= [.. chosen];
                return true;
            }

            // The first uncovered member anchors each step, visiting each unordered cover once.
            foreach (var mask in byMember[BitOperations.TrailingZeroCount(remaining)])
            {
                if (budget-- == 0)
                    return false;

                if ((mask & remaining) != mask)
                    continue;

                chosen.Add(mask);
                var complete = Search(remaining ^ mask);
                chosen.RemoveAt(chosen.Count - 1);
                if (!complete || ambiguous)
                    return complete;
            }

            return true;
        }
    }

    private static int GetScale(
        IReadOnlyList<RevenueFactEvidence[]> members,
        RevenueFactEvidence parent
    )
    {
        // After a gap of d decimal places, even 10^d omitted bounds sum to less than one
        // step of the retained lattice. Reported values are exact multiples of that step.
        var count = 1L + members.Sum(sources => (long)sources.Length);
        var gap = 1;
        for (; count >= 10; count /= 10)
            gap++;

        var precisions = members
            .SelectMany(sources => sources)
            .Append(parent)
            .Select(fact => fact.Decimals!.Value)
            .Where(precision => precision > DecimalScale)
            .Distinct()
            .Order();
        var last = DecimalScale;
        foreach (var precision in precisions)
        {
            if (precision - last > gap)
                break;

            last = precision;
        }

        return last + 1;
    }

    internal static bool TrySumValue(RevenueFactEvidence[] sources, out decimal value) =>
        TryToDecimal(Sum(sources, fact => ScaleValue(fact.Value, DecimalScale)), out value);

    internal static bool TryDifference(decimal left, decimal right, out decimal value) =>
        TryToDecimal(ScaleValue(left, DecimalScale) - ScaleValue(right, DecimalScale), out value);

    private static bool TryToDecimal(BigInteger scaled, out decimal value)
    {
        var mantissa = BigInteger.Abs(scaled);
        var scale = DecimalScale;
        // Decimal arithmetic can round a result even when it fits within the value range.
        while (scale > 0)
        {
            var quotient = BigInteger.DivRem(mantissa, 10, out var remainder);
            if (!remainder.IsZero)
                break;

            mantissa = quotient;
            scale--;
        }

        value = default;
        if (mantissa > MaxMantissa)
            return false;

        value = new(
            (int)(uint)(mantissa & uint.MaxValue),
            (int)(uint)((mantissa >> 32) & uint.MaxValue),
            (int)(uint)(mantissa >> 64),
            scaled.Sign < 0,
            (byte)scale
        );
        return true;
    }

    private static BigInteger Sum(
        RevenueFactEvidence[] sources,
        Func<RevenueFactEvidence, BigInteger> getValue
    ) => sources.Aggregate(BigInteger.Zero, (sum, fact) => sum + getValue(fact));

    private static BigInteger RoundingBound(int decimals, int scale)
    {
        if (decimals >= scale)
            return BigInteger.Zero;

        // Coarser bounds already exceed 0.5% of the largest representable parent.
        return 5 * BigInteger.Pow(10, scale - 1 - Math.Max(decimals, -DecimalScale));
    }

    private static BigInteger ScaleValue(decimal value, int scale)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        var mantissa =
            ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        if (bits[3] < 0)
            mantissa = -mantissa;

        return mantissa * BigInteger.Pow(10, scale - ((bits[3] >> 16) & 0xff));
    }
}
