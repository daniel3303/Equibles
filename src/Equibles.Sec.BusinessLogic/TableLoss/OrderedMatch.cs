namespace Equibles.Sec.BusinessLogic.TableLoss;

/// <summary>Pairs two ordered lists so that no pair crosses another and the pairs' total score is highest.</summary>
internal static class OrderedMatch
{
    private const byte SkipLeft = 0;
    private const byte SkipRight = 1;
    private const byte Paired = 2;

    /// <summary>For each item on the left, the index of its partner on the right, or -1.</summary>
    /// <param name="score">How alike two items are; zero or less never pairs them.</param>
    public static int[] Pair(int leftCount, int rightCount, Func<int, int, double> score)
    {
        // Only the step taken is kept for every pair of items, one byte each; totals need two rows.
        var steps = new byte[leftCount, rightCount];
        var below = new double[rightCount + 1];
        var best = new double[rightCount + 1];
        for (var left = leftCount - 1; left >= 0; left--)
        {
            for (var right = rightCount - 1; right >= 0; right--)
            {
                (best[right], steps[left, right]) =
                    below[right] >= best[right + 1]
                        ? (below[right], SkipLeft)
                        : (best[right + 1], SkipRight);
                var pair = score(left, right);
                if (pair > 0 && pair + below[right + 1] >= best[right])
                    (best[right], steps[left, right]) = (pair + below[right + 1], Paired);
            }
            (below, best) = (best, below);
        }

        var partners = new int[leftCount];
        Array.Fill(partners, -1);
        for (int left = 0, right = 0; left < leftCount && right < rightCount; )
        {
            switch (steps[left, right])
            {
                case Paired:
                    partners[left++] = right++;
                    break;
                case SkipLeft:
                    left++;
                    break;
                default:
                    right++;
                    break;
            }
        }
        return partners;
    }
}
