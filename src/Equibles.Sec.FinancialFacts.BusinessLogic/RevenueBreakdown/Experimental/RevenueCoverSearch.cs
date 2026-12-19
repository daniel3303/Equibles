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

    internal static (IReadOnlyList<uint> Masks, RevenueResolutionReason? Reason) Find(
        IReadOnlyList<RevenueFactEvidence> members,
        RevenueFactEvidence parent
    )
    {
        if (members.Count > MaxMembers)
            return ([], RevenueResolutionReason.MemberLimitExceeded);

        var scale = GetScale(members, parent);
        var target = ScaleValue(parent.Value, scale);
        var tolerance =
            target
            * ScaleValue(RevenueBreakdownCore.ReconciliationTolerance, DecimalScale)
            / DecimalDenominator;
        var lower = target - tolerance;
        var upper = target + tolerance;
        var parentBound = RoundingBound(parent.Decimals!.Value, scale);
        var values = members.Select(m => ScaleValue(m.Value, scale)).ToArray();
        var bounds = members.Select(m => RoundingBound(m.Decimals!.Value, scale)).ToArray();
        var suffixSums = new BigInteger[members.Count + 1];
        for (var i = members.Count - 1; i >= 0; i--)
            suffixSums[i] = suffixSums[i + 1] + values[i];

        var subsets = new List<uint>();
        var subsetBudget = MaxSubsetVisits;
        if (!Enumerate(0, 0, BigInteger.Zero, parentBound))
            return ([], RevenueResolutionReason.SubsetSearchExhausted);

        return FindUniqueCover(members.Count, subsets);

        bool Enumerate(int start, uint mask, BigInteger sum, BigInteger bound)
        {
            if (subsetBudget-- == 0)
                return false;

            if (sum > upper || sum + suffixSums[start] < lower)
                return true;

            if (mask != 0 && sum >= lower && BigInteger.Abs(sum - target) <= bound)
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
        IReadOnlyList<RevenueFactEvidence> members,
        RevenueFactEvidence parent
    )
    {
        // With at most 32 bounds, the omitted tail below two vacant powers is smaller
        // than one step of the retained rounding lattice. Values are multiples of that step.
        var precisions = members.Select(m => m.Decimals!.Value).ToHashSet();
        precisions.Add(parent.Decimals!.Value);
        var last = DecimalScale;
        while (precisions.Contains(last + 1) || precisions.Contains(last + 2))
            last += 2;

        return last + 1;
    }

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
            ((BigInteger)(uint)bits[2] << 64)
            | ((BigInteger)(uint)bits[1] << 32)
            | (uint)bits[0];
        return mantissa * BigInteger.Pow(10, scale - ((bits[3] >> 16) & 0xff));
    }
}
